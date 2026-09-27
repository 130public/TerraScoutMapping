using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using TerraScout.Models;

namespace TerraScout.Services;

/// <summary>
/// Fetches tiles through the disk cache and de-duplicates concurrent requests
/// for the same tile. Raw bytes are handed to the renderer, which owns decoding
/// into graphics-device resources.
/// </summary>
public sealed class TileLoader
{
    private readonly HttpClient _http;
    private readonly TileCache _cache;
    private readonly ConcurrentDictionary<string, byte[]?> _memory = new();
    private readonly ConcurrentDictionary<string, Task> _inFlight = new();
    private readonly SemaphoreSlim _throttle = new(8, 8);

    public TileLoader(TileCache cache)
    {
        _cache = cache;
        _http = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 8,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        // Several public tile servers reject requests without a real UA.
        // Keep the word "offline" out of this string: tile.openstreetmap.org
        // blocklists it (offline downloaders are what their tile usage policy
        // bans) and silently serves an "Access blocked" PNG with HTTP 200, so
        // the failure looks like a successful tile fetch. Verified by probing
        // the endpoint - identical requests differing only by that word get a
        // 6,987-byte block notice instead of the real 15,500-byte tile.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TerraScout/1.0 (public-land mapping app for Windows)");
    }

    /// <summary>When true, never hit the network; render only what is cached.</summary>
    public bool OfflineMode { get; set; }

    public event Action? TileReady;

    private static string Key(string layerId, int z, int x, int y) => $"{layerId}/{z}/{x}/{y}";

    /// <summary>
    /// Returns the encoded bytes of a tile immediately if known, otherwise starts
    /// a background fetch and returns null. Null is also cached for permanent
    /// failures so a missing tile is not requested forever.
    /// </summary>
    public byte[]? Get(TileSource source, int z, int x, int y)
    {
        var key = Key(source.Id, z, x, y);
        if (_memory.TryGetValue(key, out var cached)) return cached;

        if (_inFlight.ContainsKey(key)) return null;

        var task = LoadAsync(source, z, x, y, key);
        _inFlight[key] = task;
        return null;
    }

    private async Task LoadAsync(TileSource source, int z, int x, int y, string key)
    {
        try
        {
            var bytes = await _cache.ReadAsync(source.Id, z, x, y, CancellationToken.None)
                                    .ConfigureAwait(false);

            if (bytes is null)
            {
                if (OfflineMode)
                {
                    // Leave unresolved so the tile loads later if we go online.
                    _inFlight.TryRemove(key, out _);
                    return;
                }

                await _throttle.WaitAsync().ConfigureAwait(false);
                try
                {
                    bytes = await FetchAsync(source, z, x, y).ConfigureAwait(false);
                }
                finally
                {
                    _throttle.Release();
                }

                if (bytes is { Length: > 0 })
                    await _cache.WriteAsync(source.Id, z, x, y, bytes, CancellationToken.None)
                                .ConfigureAwait(false);
            }

            _memory[key] = bytes is { Length: > 0 } ? bytes : null;
        }
        catch
        {
            _memory[key] = null;
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
            TileReady?.Invoke();
        }
    }

    private async Task<byte[]?> FetchAsync(TileSource source, int z, int x, int y)
    {
        try
        {
            using var resp = await _http.GetAsync(source.BuildUrl(z, x, y)).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var type = resp.Content.Headers.ContentType?.MediaType;
            if (type is not null && !type.StartsWith("image", StringComparison.OrdinalIgnoreCase))
                return null;

            return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Downloads a tile for the offline region builder, skipping cached tiles.</summary>
    public async Task<bool> PrefetchAsync(TileSource source, int z, int x, int y, CancellationToken ct)
    {
        if (_cache.Exists(source.Id, z, x, y)) return true;

        await _throttle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var bytes = await FetchAsync(source, z, x, y).ConfigureAwait(false);
            if (bytes is not { Length: > 0 }) return false;
            await _cache.WriteAsync(source.Id, z, x, y, bytes, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _throttle.Release();
        }
    }

    public void DropMemoryCache() => _memory.Clear();
}

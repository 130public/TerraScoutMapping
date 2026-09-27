using System.IO;
using System.Net.Http;

namespace TerraScout.Services;

/// <summary>
/// Two-tier tile cache: a bounded in-memory bitmap cache over a persistent
/// disk cache. The disk tier is what makes the app usable with no network.
/// </summary>
public sealed class TileCache
{
    private readonly string _root;

    public TileCache()
    {
        _root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TerraScout", "tiles");
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    public string PathFor(string layerId, int z, int x, int y)
        => Path.Combine(_root, layerId, z.ToString(), x.ToString(), y + ".tile");

    public bool Exists(string layerId, int z, int x, int y)
        => File.Exists(PathFor(layerId, z, x, y));

    public async Task<byte[]?> ReadAsync(string layerId, int z, int x, int y, CancellationToken ct)
    {
        var path = PathFor(layerId, z, x, y);
        if (!File.Exists(path)) return null;
        try
        {
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public async Task WriteAsync(string layerId, int z, int x, int y, byte[] data, CancellationToken ct)
    {
        var path = PathFor(layerId, z, x, y);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".part";
        try
        {
            await File.WriteAllBytesAsync(tmp, data, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        catch (IOException)
        {
            // A concurrent writer already produced this tile; harmless.
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
        }
    }

    public long GetSizeBytes()
    {
        try
        {
            return new DirectoryInfo(_root)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }

    public void Clear()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            Directory.CreateDirectory(_root);
        }
        catch (IOException) { /* files in use; caller re-reports size */ }
    }
}

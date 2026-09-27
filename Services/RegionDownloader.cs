using TerraScout.Models;

namespace TerraScout.Services;

public sealed record DownloadProgress(int Done, int Total, int Failed, string Current);

/// <summary>
/// Bulk-downloads every tile covering a geographic region across a zoom range,
/// for each selected layer. This is what converts an online session into a
/// permanently offline map.
/// </summary>
public sealed class RegionDownloader
{
    private readonly TileLoader _loader;

    public RegionDownloader(TileLoader loader) => _loader = loader;

    /// <summary>
    /// Drops sources whose provider forbids prefetching. Applied to both the
    /// estimate and the download so the two can never disagree.
    /// </summary>
    public static IEnumerable<TileSource> Downloadable(IEnumerable<TileSource> sources) =>
        sources.Where(s => s.AllowBulkDownload);

    public static (int X, int Y) GeoToTile(double lat, double lon, int z)
    {
        var n = 1 << z;
        var x = (int)Math.Floor(Mercator.LonToNormX(lon) * n);
        var y = (int)Math.Floor(Mercator.LatToNormY(lat) * n);
        return (Math.Clamp(x, 0, n - 1), Math.Clamp(y, 0, n - 1));
    }

    /// <summary>Counts tiles up front so the UI can warn before a large download.</summary>
    public static long EstimateTiles(
        double north, double south, double east, double west,
        int minZoom, int maxZoom, IEnumerable<TileSource> sources)
    {
        long total = 0;
        foreach (var src in Downloadable(sources))
        {
            for (var z = minZoom; z <= maxZoom; z++)
            {
                if (z < src.MinZoom || z > src.MaxZoom) continue;
                var (x1, y1) = GeoToTile(north, west, z);
                var (x2, y2) = GeoToTile(south, east, z);
                total += (long)(Math.Abs(x2 - x1) + 1) * (Math.Abs(y2 - y1) + 1);
            }
        }
        return total;
    }

    public async Task RunAsync(
        double north, double south, double east, double west,
        int minZoom, int maxZoom,
        IReadOnlyList<TileSource> sources,
        IProgress<DownloadProgress> progress,
        CancellationToken ct)
    {
        var total = (int)Math.Min(
            EstimateTiles(north, south, east, west, minZoom, maxZoom, sources),
            int.MaxValue);

        var done = 0;
        var failed = 0;

        foreach (var src in Downloadable(sources))
        {
            for (var z = minZoom; z <= maxZoom; z++)
            {
                if (z < src.MinZoom || z > src.MaxZoom) continue;
                ct.ThrowIfCancellationRequested();

                var (x1, y1) = GeoToTile(north, west, z);
                var (x2, y2) = GeoToTile(south, east, z);

                var xs = Math.Min(x1, x2);
                var xe = Math.Max(x1, x2);
                var ys = Math.Min(y1, y2);
                var ye = Math.Max(y1, y2);

                for (var x = xs; x <= xe; x++)
                {
                    // One row at a time keeps memory flat and the server load polite.
                    var batch = new List<Task<bool>>();
                    for (var y = ys; y <= ye; y++)
                        batch.Add(_loader.PrefetchAsync(src, z, x, y, ct));

                    var results = await Task.WhenAll(batch).ConfigureAwait(false);

                    done += results.Length;
                    failed += results.Count(r => !r);

                    progress.Report(new DownloadProgress(
                        done, total, failed, $"{src.Name} — zoom {z}"));

                    ct.ThrowIfCancellationRequested();
                }
            }
        }

        progress.Report(new DownloadProgress(done, total, failed, "Complete"));
    }
}

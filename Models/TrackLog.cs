using System.IO;
using System.Text.Json;

namespace TerraScout.Models;

/// <summary>
/// Owns every recorded <see cref="TrackDataset"/> and appends incoming fixes to
/// the active one.
///
/// Raw reports arrive once per second, which would add thousands of stacked
/// points while parked. Fixes are therefore only appended once they clear a
/// distance or time threshold, which keeps the file small and the drawn line
/// clean without losing detail on a moving vehicle.
/// </summary>
public sealed class TrackLog
{
    /// <summary>Below this the movement is GPS noise, not travel.</summary>
    private const double MinDistanceMeters = 6.0;

    /// <summary>Forces an occasional point when stationary so stops stay visible.</summary>
    private static readonly TimeSpan MaxInterval = TimeSpan.FromSeconds(30);

    /// <summary>Wild outliers from a degraded fix would spike the distance total.</summary>
    private const double MaxAccuracyMeters = 100.0;

    private readonly List<TrackDataset> _datasets = new();
    private readonly string _path;
    private readonly string _legacyPath;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public TrackLog()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TerraScout");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "tracks.json");
        _legacyPath = Path.Combine(dir, "track.json");
    }

    public IReadOnlyList<TrackDataset> Datasets => _datasets;

    /// <summary>The dataset new fixes are appended to, or null before the first one.</summary>
    public TrackDataset? Active { get; private set; }

    public bool IsRecording { get; set; }

    /// <summary>
    /// Opens a dataset for the outing that is about to start. An untouched
    /// active dataset is reused so toggling follow off and on does not leave a
    /// trail of empty entries behind.
    /// </summary>
    public TrackDataset StartNew()
    {
        if (Active is { Points.Count: 0 })
        {
            Active.StartedUtc = DateTimeOffset.UtcNow;
            return Active;
        }

        var dataset = new TrackDataset();
        _datasets.Add(dataset);
        Active = dataset;
        return dataset;
    }

    /// <summary>Appends a fix to the active dataset when recording and the thresholds are met.</summary>
    /// <returns>True when the track actually grew, so the map only repaints then.</returns>
    public bool Add(GpsFix fix)
    {
        if (!IsRecording) return false;
        if (fix.AccuracyM is { } acc && acc > MaxAccuracyMeters) return false;

        var target = Active ?? StartNew();

        if (target.Points.Count > 0)
        {
            var last = target.Points[^1];
            var moved = Mercator.HaversineMeters(last.Lat, last.Lon, fix.Lat, fix.Lon);
            var elapsed = fix.TimestampUtc - last.TimestampUtc;

            if (moved < MinDistanceMeters && elapsed < MaxInterval) return false;

            target.DistanceMeters += moved;
        }

        target.Points.Add(fix);
        return true;
    }

    public void Remove(TrackDataset dataset)
    {
        if (!_datasets.Remove(dataset)) return;
        if (ReferenceEquals(Active, dataset)) Active = null;
        Save();
    }

    // ---------- Persistence ----------

    /// <summary>
    /// Mirrors every dataset to disk so a crash or a dead battery mid-trip does
    /// not lose the day's routes.
    /// </summary>
    public void Save()
    {
        try { File.WriteAllText(_path, JsonSerializer.Serialize(_datasets, Options)); }
        catch (IOException) { /* non-fatal */ }
        catch (UnauthorizedAccessException) { /* non-fatal */ }
    }

    public void Load()
    {
        _datasets.Clear();
        Active = null;

        try
        {
            if (File.Exists(_path))
            {
                var restored = JsonSerializer.Deserialize<List<TrackDataset>>(File.ReadAllText(_path));
                if (restored is { Count: > 0 }) _datasets.AddRange(restored);
            }
            else if (File.Exists(_legacyPath))
            {
                MigrateLegacyTrack();
            }

            foreach (var dataset in _datasets)
                dataset.RecalculateDistance();
        }
        catch
        {
            _datasets.Clear();
        }
    }

    /// <summary>
    /// Folds the single pre-dataset track file into the first dataset so an
    /// upgrade does not silently drop the last recorded trip.
    /// </summary>
    private void MigrateLegacyTrack()
    {
        var points = JsonSerializer.Deserialize<List<GpsFix>>(File.ReadAllText(_legacyPath));
        if (points is not { Count: > 0 }) return;

        _datasets.Add(new TrackDataset
        {
            Name = "Imported track",
            StartedUtc = points[0].TimestampUtc,
            Points = points
        });

        Save();
        TryDelete(_legacyPath);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* non-fatal */ }
        catch (UnauthorizedAccessException) { /* non-fatal */ }
    }
}

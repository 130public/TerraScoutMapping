using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TerraScout.Models;

/// <summary>
/// Records a breadcrumb trail from GPS fixes and writes it out as a GPX track.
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

    private readonly List<GpsFix> _points = new();
    private readonly string _path;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public TrackLog()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TerraScout");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "track.json");
    }

    public IReadOnlyList<GpsFix> Points => _points;
    public bool IsRecording { get; set; }
    public double DistanceMeters { get; private set; }

    public TimeSpan Duration => _points.Count < 2
        ? TimeSpan.Zero
        : _points[^1].TimestampUtc - _points[0].TimestampUtc;

    /// <summary>Appends a fix when recording and the thresholds are met.</summary>
    /// <returns>True when the track actually grew, so the map only repaints then.</returns>
    public bool Add(GpsFix fix)
    {
        if (!IsRecording) return false;
        if (fix.AccuracyM is { } acc && acc > MaxAccuracyMeters) return false;

        if (_points.Count > 0)
        {
            var last = _points[^1];
            var moved = Mercator.HaversineMeters(last.Lat, last.Lon, fix.Lat, fix.Lon);
            var elapsed = fix.TimestampUtc - last.TimestampUtc;

            if (moved < MinDistanceMeters && elapsed < MaxInterval) return false;

            DistanceMeters += moved;
        }

        _points.Add(fix);
        return true;
    }

    public void Clear()
    {
        _points.Clear();
        DistanceMeters = 0;
        TryDelete();
    }

    public string Summary()
    {
        if (_points.Count == 0) return "No track points recorded.";

        var miles = DistanceMeters / 1609.344;
        var duration = Duration;
        var moving = duration.TotalHours > 0.01 ? miles / duration.TotalHours : 0;

        return $"{_points.Count:N0} points  ·  {miles:0.00} mi  ·  " +
               $"{duration:hh\\:mm\\:ss}" + (moving > 0 ? $"  ·  {moving:0.0} mph avg" : "");
    }

    // ---------- Persistence ----------

    /// <summary>
    /// Mirrors the track to disk so a crash or a dead battery mid-trip does not
    /// lose the day's route.
    /// </summary>
    public void Save()
    {
        try { File.WriteAllText(_path, JsonSerializer.Serialize(_points, Options)); }
        catch (IOException) { /* non-fatal */ }
        catch (UnauthorizedAccessException) { /* non-fatal */ }
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;

            var restored = JsonSerializer.Deserialize<List<GpsFix>>(File.ReadAllText(_path));
            if (restored is not { Count: > 0 }) return;

            _points.Clear();
            _points.AddRange(restored);

            DistanceMeters = 0;
            for (var i = 1; i < _points.Count; i++)
                DistanceMeters += Mercator.HaversineMeters(
                    _points[i - 1].Lat, _points[i - 1].Lon, _points[i].Lat, _points[i].Lon);
        }
        catch
        {
            _points.Clear();
            DistanceMeters = 0;
        }
    }

    private void TryDelete()
    {
        try { if (File.Exists(_path)) File.Delete(_path); }
        catch (IOException) { /* non-fatal */ }
        catch (UnauthorizedAccessException) { /* non-fatal */ }
    }

    // ---------- Export ----------

    /// <summary>
    /// Writes a GPX 1.1 track. Elevation and timestamps are included so the file
    /// imports cleanly into Garmin BaseCamp, Gaia and onX.
    /// </summary>
    public void ExportGpx(string path, string name = "TerraScout track")
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();

        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.AppendLine("""<gpx version="1.1" creator="TerraScout" xmlns="http://www.topografix.com/GPX/1/1">""");
        sb.AppendLine("  <trk>");
        sb.AppendLine($"    <name>{Escape(name)}</name>");
        sb.AppendLine("    <trkseg>");

        foreach (var p in _points)
        {
            sb.AppendLine(string.Format(inv, """      <trkpt lat="{0}" lon="{1}">""", p.Lat, p.Lon));
            if (p.AltitudeM is { } ele)
                sb.AppendLine(string.Format(inv, "        <ele>{0:F1}</ele>", ele));
            sb.AppendLine($"        <time>{p.TimestampUtc.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}</time>");
            if (p.Satellites > 0)
                sb.AppendLine($"        <sat>{p.Satellites}</sat>");
            sb.AppendLine("      </trkpt>");
        }

        sb.AppendLine("    </trkseg>");
        sb.AppendLine("  </trk>");
        sb.AppendLine("</gpx>");

        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}

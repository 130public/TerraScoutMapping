using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Serialization;

namespace TerraScout.Models;

/// <summary>
/// One recorded breadcrumb trail. A fresh dataset is started each time the user
/// begins following their position, so a day made of several outings stays
/// separable instead of collapsing into one continuous line.
/// </summary>
public sealed class TrackDataset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "";

    public DateTimeOffset StartedUtc { get; set; } = DateTimeOffset.UtcNow;

    public List<GpsFix> Points { get; set; } = new();

    /// <summary>Whether the trail is drawn on the map. Older outings can be hidden
    /// so they stop cluttering the view without being deleted.</summary>
    public bool Visible { get; set; } = true;

    /// <summary>Accumulated as points arrive; recomputed after a load.</summary>
    [JsonIgnore]
    public double DistanceMeters { get; set; }

    [JsonIgnore]
    public TimeSpan Duration => Points.Count < 2
        ? TimeSpan.Zero
        : Points[^1].TimestampUtc - Points[0].TimestampUtc;

    /// <summary>Default name for a dataset the user has not renamed.</summary>
    public static string DefaultName(DateTimeOffset startedUtc) =>
        $"Track {startedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DefaultName(StartedUtc) : Name;

    /// <summary>Recomputes the running total after points are restored from disk.</summary>
    public void RecalculateDistance()
    {
        DistanceMeters = 0;
        for (var i = 1; i < Points.Count; i++)
            DistanceMeters += Mercator.HaversineMeters(
                Points[i - 1].Lat, Points[i - 1].Lon, Points[i].Lat, Points[i].Lon);
    }

    public string Summary()
    {
        if (Points.Count == 0) return "No points recorded.";

        var miles = DistanceMeters / 1609.344;
        var duration = Duration;
        var moving = duration.TotalHours > 0.01 ? miles / duration.TotalHours : 0;

        return $"{Points.Count:N0} points  ·  {miles:0.00} mi  ·  " +
               $"{duration:hh\\:mm\\:ss}" + (moving > 0 ? $"  ·  {moving:0.0} mph avg" : "");
    }

    /// <summary>
    /// Writes a GPX 1.1 track. Elevation and timestamps are included so the file
    /// imports cleanly into Garmin BaseCamp, Gaia and onX.
    /// </summary>
    public void ExportGpx(string path)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();

        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.AppendLine("""<gpx version="1.1" creator="TerraScout" xmlns="http://www.topografix.com/GPX/1/1">""");
        sb.AppendLine("  <trk>");
        sb.AppendLine($"    <name>{Escape(DisplayName)}</name>");
        sb.AppendLine("    <trkseg>");

        foreach (var p in Points)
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

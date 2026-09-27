using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScout.Models;

public sealed class Waypoint
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Camp";
    public double Lat { get; set; }
    public double Lon { get; set; }
    public string Notes { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string Display => $"{Name}  ({Lat:F5}, {Lon:F5})";
}

/// <summary>Persists camp waypoints as JSON and exports them as GPX for GPS units.</summary>
public sealed class WaypointStore
{
    private readonly string _path;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public WaypointStore()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TerraScout");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "waypoints.json");
    }

    public List<Waypoint> Load()
    {
        try
        {
            if (!File.Exists(_path)) return new List<Waypoint>();
            return JsonSerializer.Deserialize<List<Waypoint>>(File.ReadAllText(_path))
                   ?? new List<Waypoint>();
        }
        catch
        {
            return new List<Waypoint>();
        }
    }

    public void Save(IEnumerable<Waypoint> points)
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(points, Options));
        }
        catch (IOException) { /* non-fatal */ }
    }

    public static void ExportGpx(IEnumerable<Waypoint> points, string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.AppendLine("""<gpx version="1.1" creator="TerraScout" xmlns="http://www.topografix.com/GPX/1/1">""");

        foreach (var p in points)
        {
            sb.AppendLine(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                """  <wpt lat="{0}" lon="{1}">""", p.Lat, p.Lon));
            sb.AppendLine($"    <name>{Escape(p.Name)}</name>");
            if (!string.IsNullOrWhiteSpace(p.Notes))
                sb.AppendLine($"    <desc>{Escape(p.Notes)}</desc>");
            sb.AppendLine("  </wpt>");
        }

        sb.AppendLine("</gpx>");
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}

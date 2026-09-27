namespace TerraScout.Models;

/// <summary>
/// Spherical Web Mercator (EPSG:3857) conversions plus the normalized 0..1
/// world-coordinate space the map view pans and zooms in.
/// </summary>
public static class Mercator
{
    public const int TileSize = 256;
    public const double EarthRadius = 6378137.0;
    public const double HalfWorldMeters = Math.PI * EarthRadius; // 20037508.342789244

    public static double LonToNormX(double lon) => (lon + 180.0) / 360.0;

    public static double LatToNormY(double lat)
    {
        lat = Math.Clamp(lat, -85.05112878, 85.05112878);
        var rad = lat * Math.PI / 180.0;
        return (1.0 - Math.Log(Math.Tan(rad) + 1.0 / Math.Cos(rad)) / Math.PI) / 2.0;
    }

    public static double NormXToLon(double nx) => nx * 360.0 - 180.0;

    public static double NormYToLat(double ny)
    {
        var n = Math.PI - 2.0 * Math.PI * ny;
        return 180.0 / Math.PI * Math.Atan(0.5 * (Math.Exp(n) - Math.Exp(-n)));
    }

    /// <summary>Tile bounds in EPSG:3857 meters, used for dynamic export services.</summary>
    public static (double MinX, double MinY, double MaxX, double MaxY) TileBounds3857(int z, int x, int y)
    {
        var span = HalfWorldMeters * 2.0 / Math.Pow(2, z);
        var minX = -HalfWorldMeters + x * span;
        var maxY = HalfWorldMeters - y * span;
        return (minX, maxY - span, minX + span, maxY);
    }

    /// <summary>
    /// Great-circle distance in meters. Used for track logging and trip
    /// distance, where Mercator's pixel space would badly overstate the length
    /// of anything away from the equator.
    /// </summary>
    public static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double ToRad = Math.PI / 180.0;

        var dLat = (lat2 - lat1) * ToRad;
        var dLon = (lon2 - lon1) * ToRad;

        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * ToRad) * Math.Cos(lat2 * ToRad) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        return 2 * EarthRadius * Math.Asin(Math.Min(1.0, Math.Sqrt(a)));
    }

    /// <summary>Ground resolution in meters per pixel at a given latitude and zoom.</summary>
    public static double MetersPerPixel(double lat, double zoom)
    {
        var rad = Math.Clamp(lat, -85.0, 85.0) * Math.PI / 180.0;
        return Math.Cos(rad) * 2.0 * HalfWorldMeters / (TileSize * Math.Pow(2, zoom));
    }
}

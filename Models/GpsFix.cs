namespace TerraScout.Models;

/// <summary>Quality of the current solution, normalized across both GPS sources.</summary>
public enum FixQuality
{
    None = 0,
    Fix2D = 1,
    Fix3D = 2,
    Differential = 3,
}

/// <summary>
/// A single position report. Deliberately source-agnostic: the Windows location
/// service and an NMEA serial receiver both normalize into this shape so the map
/// and the track log never need to know where a fix came from.
/// </summary>
public readonly record struct GpsFix
{
    public double Lat { get; init; }
    public double Lon { get; init; }

    /// <summary>Altitude above mean sea level in meters, when reported.</summary>
    public double? AltitudeM { get; init; }

    /// <summary>Ground speed in meters per second, when reported.</summary>
    public double? SpeedMps { get; init; }

    /// <summary>True course over ground in degrees, when moving fast enough to be meaningful.</summary>
    public double? HeadingDeg { get; init; }

    /// <summary>Estimated horizontal error radius in meters.</summary>
    public double? AccuracyM { get; init; }

    public int Satellites { get; init; }
    public FixQuality Quality { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }

    public string SpeedMph => SpeedMps is { } s && double.IsFinite(s) ? $"{s * 2.236936:0.0} mph" : "—";
    public string AltitudeFt => AltitudeM is { } a && double.IsFinite(a) ? $"{a * 3.28084:N0} ft" : "—";

    /// <summary>Horizontal accuracy for display, or "—" when the source did not report one.</summary>
    public string Accuracy =>
        AccuracyM is { } acc && double.IsFinite(acc) && acc > 0 ? $"±{acc:N0} m" : "—";

    public string Coordinates => $"{Lat:F6}, {Lon:F6}";
}

using System.Globalization;
using TerraScout.Models;

namespace TerraScout.Services;

/// <summary>
/// Incremental NMEA 0183 parser for consumer GPS receivers.
///
/// A fix is assembled from several sentences that arrive as a burst once per
/// second: GGA carries altitude and satellite count, RMC carries the date,
/// speed and course, GSA carries the 2D/3D mode and HDOP. State is therefore
/// retained between sentences and a fix is emitted when a position-bearing
/// sentence completes the picture.
/// </summary>
public sealed class NmeaParser
{
    // Rule-of-thumb user equivalent range error for consumer receivers. HDOP is
    // unitless, so multiplying by this is what turns it into a meters estimate.
    private const double UereMeters = 4.0;

    private double? _lat;
    private double? _lon;
    private double? _altM;
    private double? _speedMps;
    private double? _headingDeg;
    private double? _hdop;
    private int _satellites;
    private int _satsInView;
    private FixQuality _quality;
    private DateOnly? _date;
    private TimeSpan? _time;

    /// <summary>Satellites tracked from the most recent GSV burst, for signal display.</summary>
    public int SatellitesInView => _satsInView;

    /// <summary>
    /// Validates the NMEA checksum: an XOR of every character between '$' and
    /// '*'. Serial lines pick up garbage on connect and at the wrong baud rate,
    /// and this is what makes auto-detection reliable.
    /// </summary>
    public static bool IsValidSentence(string line)
    {
        if (line.Length < 9 || (line[0] != '$' && line[0] != '!')) return false;

        var star = line.LastIndexOf('*');
        if (star < 1 || star + 2 >= line.Length + 1 || line.Length < star + 3) return false;

        if (!byte.TryParse(line.AsSpan(star + 1, 2), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out var expected))
            return false;

        byte actual = 0;
        for (var i = 1; i < star; i++) actual ^= (byte)line[i];
        return actual == expected;
    }

    /// <summary>
    /// Feeds one line. Returns a fix when this sentence completed a usable
    /// position, otherwise null.
    /// </summary>
    public GpsFix? Parse(string line)
    {
        line = line.Trim();
        if (!IsValidSentence(line)) return null;

        var star = line.LastIndexOf('*');
        var fields = line[1..star].Split(',');
        if (fields.Length == 0) return null;

        // Field 0 is the address: a two-letter talker id (GP, GN, GL, GA, BD…)
        // followed by the three-letter sentence type. Multi-constellation
        // receivers switch talkers mid-stream, so only the type is matched.
        var address = fields[0];
        if (address.Length < 5) return null;
        var type = address[^3..].ToUpperInvariant();

        return type switch
        {
            "GGA" => ParseGga(fields),
            "RMC" => ParseRmc(fields),
            "GSA" => ParseGsa(fields),
            "GSV" => ParseGsv(fields),
            "VTG" => ParseVtg(fields),
            _ => null,
        };
    }

    private GpsFix? ParseGga(string[] f)
    {
        if (f.Length < 10) return null;

        _time = ParseTime(f[1]) ?? _time;

        var quality = ParseInt(f[6]);
        if (quality <= 0)
        {
            // Receiver is powered but has no solution yet.
            _quality = FixQuality.None;
            return null;
        }

        var lat = ParseDegrees(f[2], f[3]);
        var lon = ParseDegrees(f[4], f[5]);
        if (lat is null || lon is null) return null;

        _lat = lat;
        _lon = lon;
        _satellites = ParseInt(f[7]);
        _hdop = ParseDouble(f[8]) ?? _hdop;
        _altM = ParseDouble(f[9]) ?? _altM;

        // Quality 2 is DGPS/SBAS, 4/5 are RTK. Anything above a plain fix is
        // meaningfully better, so it is not flattened into Fix3D.
        if (quality >= 2) _quality = FixQuality.Differential;
        else if (_quality < FixQuality.Fix2D) _quality = FixQuality.Fix2D;

        return BuildFix();
    }

    private GpsFix? ParseRmc(string[] f)
    {
        if (f.Length < 10) return null;

        _time = ParseTime(f[1]) ?? _time;
        _date = ParseDate(f[9]) ?? _date;

        if (!f[2].StartsWith('A'))
        {
            _quality = FixQuality.None;
            return null;
        }

        var lat = ParseDegrees(f[3], f[4]);
        var lon = ParseDegrees(f[5], f[6]);
        if (lat is null || lon is null) return null;

        _lat = lat;
        _lon = lon;

        if (ParseDouble(f[7]) is { } knots) _speedMps = knots * 0.514444;
        // Course over ground is derived from motion, so a stationary receiver
        // reports noise. Below walking pace it is dropped rather than spun.
        _headingDeg = ParseDouble(f[8]) is { } course && _speedMps > 0.5 ? course : null;

        if (_quality < FixQuality.Fix2D) _quality = FixQuality.Fix2D;
        return BuildFix();
    }

    private GpsFix? ParseGsa(string[] f)
    {
        if (f.Length < 18) return null;

        _quality = ParseInt(f[2]) switch
        {
            3 => _quality == FixQuality.Differential ? FixQuality.Differential : FixQuality.Fix3D,
            2 => _quality == FixQuality.Differential ? FixQuality.Differential : FixQuality.Fix2D,
            _ => FixQuality.None,
        };

        _hdop = ParseDouble(f[16]) ?? _hdop;
        return null;
    }

    private GpsFix? ParseGsv(string[] f)
    {
        if (f.Length >= 4) _satsInView = ParseInt(f[3]);
        return null;
    }

    private GpsFix? ParseVtg(string[] f)
    {
        // Field 7 is ground speed in km/h; some receivers only emit VTG.
        if (f.Length >= 8 && ParseDouble(f[7]) is { } kmh) _speedMps = kmh / 3.6;
        return null;
    }

    private GpsFix? BuildFix()
    {
        if (_lat is not { } lat || _lon is not { } lon) return null;

        return new GpsFix
        {
            Lat = lat,
            Lon = lon,
            AltitudeM = _altM,
            SpeedMps = _speedMps,
            HeadingDeg = _headingDeg,
            AccuracyM = _hdop is { } h and > 0 ? h * UereMeters : null,
            Satellites = _satellites,
            Quality = _quality == FixQuality.None ? FixQuality.Fix2D : _quality,
            TimestampUtc = Timestamp(),
        };
    }

    /// <summary>
    /// Prefers the receiver's own UTC clock. GGA has time but no date, so the
    /// system date fills the gap until an RMC arrives.
    /// </summary>
    private DateTimeOffset Timestamp()
    {
        if (_time is not { } t) return DateTimeOffset.UtcNow;
        var d = _date ?? DateOnly.FromDateTime(DateTime.UtcNow);
        return new DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, TimeSpan.Zero).Add(t);
    }

    // ---------- Field primitives ----------

    /// <summary>Converts NMEA ddmm.mmmm / dddmm.mmmm plus a hemisphere into signed degrees.</summary>
    private static double? ParseDegrees(string value, string hemisphere)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(hemisphere)) return null;
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var raw))
            return null;

        var degrees = Math.Floor(raw / 100.0);
        var minutes = raw - degrees * 100.0;
        var result = degrees + minutes / 60.0;

        if (hemisphere is "S" or "s" or "W" or "w") result = -result;
        return double.IsFinite(result) ? result : null;
    }

    private static TimeSpan? ParseTime(string value)
    {
        if (value.Length < 6) return null;
        if (!int.TryParse(value.AsSpan(0, 2), out var h)) return null;
        if (!int.TryParse(value.AsSpan(2, 2), out var m)) return null;
        if (!double.TryParse(value.AsSpan(4), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var s)) return null;

        return new TimeSpan(0, h, m, 0) + TimeSpan.FromSeconds(s);
    }

    private static DateOnly? ParseDate(string value)
    {
        if (value.Length != 6) return null;
        if (!int.TryParse(value.AsSpan(0, 2), out var d)) return null;
        if (!int.TryParse(value.AsSpan(2, 2), out var m)) return null;
        if (!int.TryParse(value.AsSpan(4, 2), out var y)) return null;
        if (m is < 1 or > 12 || d is < 1 or > 31) return null;

        // NMEA carries a two-digit year with no century. The standard pivot puts
        // 80-99 in the 1900s, which matters because receivers report a 1990s date
        // during a cold start before the almanac downloads.
        var year = y >= 80 ? 1900 + y : 2000 + y;

        try { return new DateOnly(year, m, d); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static double? ParseDouble(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;

    private static int ParseInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
}

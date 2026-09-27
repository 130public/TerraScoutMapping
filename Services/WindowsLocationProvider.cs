using TerraScout.Models;
using Windows.Devices.Geolocation;

namespace TerraScout.Services;

/// <summary>
/// Wraps the Windows location service, which covers built-in GNSS modules on
/// tablets and laptops as well as the Wi-Fi/cellular fallback. Unpackaged
/// desktop apps additionally need "Let desktop apps access your location" in
/// Settings, so access failures are surfaced as actionable text rather than
/// thrown away.
/// </summary>
public sealed class WindowsLocationProvider : ILocationProvider
{
    private Geolocator? _geolocator;

    public string Description => "Windows location service";

    public event Action<GpsFix>? FixReceived;
    public event Action<string>? StatusChanged;

    public async Task RunAsync(CancellationToken ct)
    {
        GeolocationAccessStatus access;
        try
        {
            access = await Geolocator.RequestAccessAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Windows location is unavailable: {ex.Message}", ex);
        }

        if (access != GeolocationAccessStatus.Allowed)
            throw new InvalidOperationException(
                "Location access is denied. Enable Settings › Privacy & security › " +
                "Location, including \"Let desktop apps access your location\".");

        _geolocator = new Geolocator
        {
            DesiredAccuracy = PositionAccuracy.High,
            DesiredAccuracyInMeters = 5,
            // One report per second matches a typical GNSS receiver and keeps the
            // track log from filling with near-duplicate points.
            ReportInterval = 1000,
            MovementThreshold = 0,
        };

        _geolocator.PositionChanged += OnPositionChanged;
        _geolocator.StatusChanged += OnStatusChanged;

        StatusChanged?.Invoke("Windows location started. Waiting for a position…");

        // The provider is event-driven, so the task simply parks until the
        // service is stopped; GpsService owns the lifetime.
        var idle = new TaskCompletionSource();
        using (ct.Register(() => idle.TrySetResult()))
        {
            await idle.Task;
        }

        _geolocator.PositionChanged -= OnPositionChanged;
        _geolocator.StatusChanged -= OnStatusChanged;
        _geolocator = null;
    }

    private void OnPositionChanged(Geolocator sender, PositionChangedEventArgs args)
    {
        var c = args.Position.Coordinate;
        var p = c.Point.Position;

        FixReceived?.Invoke(new GpsFix
        {
            Lat = p.Latitude,
            Lon = p.Longitude,
            // A Wi-Fi or IP position reports altitude 0 against an unspecified
            // reference, which would otherwise be displayed as sea level.
            AltitudeM = c.Point.AltitudeReferenceSystem == AltitudeReferenceSystem.Unspecified
                ? null
                : Finite(p.Altitude),
            SpeedMps = Finite(c.Speed),
            // Heading from this API is only meaningful while actually moving.
            HeadingDeg = Finite(c.Speed) > 0.5 ? Finite(c.Heading) : null,
            AccuracyM = Finite(c.Accuracy),
            Satellites = 0,
            Quality = QualityFor(c),
            TimestampUtc = c.Timestamp,
        });
    }

    /// <summary>
    /// The location API reports an unknown speed or heading as NaN rather than
    /// null, which would otherwise surface in the UI as "NaN mph".
    /// </summary>
    private static double? Finite(double? value) =>
        value is { } v && double.IsFinite(v) ? v : null;

    /// <summary>
    /// A Wi-Fi or IP-derived position is not a satellite fix and should not be
    /// presented as one; the map draws its accuracy circle from this.
    /// </summary>
    private static FixQuality QualityFor(Geocoordinate c) => c.PositionSource switch
    {
        PositionSource.Satellite => c.Accuracy <= 25 ? FixQuality.Fix3D : FixQuality.Fix2D,
        PositionSource.Unknown => c.Accuracy <= 25 ? FixQuality.Fix3D : FixQuality.Fix2D,
        _ => FixQuality.Fix2D,
    };

    private void OnStatusChanged(Geolocator sender, StatusChangedEventArgs args) =>
        StatusChanged?.Invoke(args.Status switch
        {
            PositionStatus.Ready => "Windows location ready.",
            PositionStatus.Initializing => "Windows location initializing…",
            PositionStatus.NoData => "No location data available.",
            PositionStatus.Disabled => "Location is disabled in Windows settings.",
            PositionStatus.NotInitialized => "Windows location not started.",
            PositionStatus.NotAvailable => "No location hardware available.",
            _ => "Windows location status unknown.",
        });
}

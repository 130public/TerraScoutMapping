namespace TerraScout.Models;

/// <summary>
/// Owns the map's view state — center, zoom and viewport — and every coordinate
/// transform that depends on them.
///
/// Deliberately free of any UI framework type so the projection and gesture math
/// can be unit tested without a XAML tree, a DispatcherQueue or a render device.
/// <see cref="MapView"/> is then only responsible for input and drawing.
/// </summary>
public sealed class MapCamera
{
    public const double MinZoomLevel = 3;
    public const double MaxZoomLevel = 18;

    private double _centerNx = Mercator.LonToNormX(-110.0); // Intermountain West
    private double _centerNy = Mercator.LatToNormY(41.0);
    private double _zoom = 7;

    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }

    public void SetViewport(double width, double height)
    {
        ViewportWidth = double.IsFinite(width) && width > 0 ? width : 0;
        ViewportHeight = double.IsFinite(height) && height > 0 ? height : 0;
    }

    public double Zoom
    {
        get => _zoom;
        set => _zoom = Math.Clamp(value, MinZoomLevel, MaxZoomLevel);
    }

    public double CenterNx => _centerNx;
    public double CenterNy => _centerNy;

    public double CenterLat => Mercator.NormYToLat(_centerNy);
    public double CenterLon => Mercator.NormXToLon(_centerNx);

    public void SetCenter(double lat, double lon)
    {
        _centerNx = Mercator.LonToNormX(lon);
        _centerNy = Math.Clamp(Mercator.LatToNormY(lat), 0, 1);
    }

    /// <summary>World scale in pixels across the full globe at the current zoom.</summary>
    public double WorldScale => Mercator.TileSize * Math.Pow(2, _zoom);

    /// <summary>Top-left corner of the viewport in world pixels.</summary>
    public (double X, double Y) Origin
    {
        get
        {
            var scale = WorldScale;
            return (_centerNx * scale - ViewportWidth / 2,
                    _centerNy * scale - ViewportHeight / 2);
        }
    }

    public (double Lat, double Lon) ScreenToGeo(double x, double y)
    {
        var scale = WorldScale;
        var (ox, oy) = Origin;
        return (Mercator.NormYToLat((oy + y) / scale),
                Mercator.NormXToLon((ox + x) / scale));
    }

    /// <summary>Geographic bounds of the current viewport, used by the region downloader.</summary>
    public (double North, double South, double East, double West) GetBounds()
    {
        var tl = ScreenToGeo(0, 0);
        var br = ScreenToGeo(ViewportWidth, ViewportHeight);
        return (tl.Lat, br.Lat, br.Lon, tl.Lon);
    }

    /// <summary>
    /// Applies a new zoom level while keeping the geographic point under the
    /// anchor exactly fixed on screen. Shared by wheel, pinch, double-tap and the
    /// on-screen zoom buttons.
    /// </summary>
    /// <returns>True when the view actually changed.</returns>
    public bool ZoomAt(double newZoom, double anchorX, double anchorY)
    {
        newZoom = Math.Clamp(newZoom, MinZoomLevel, MaxZoomLevel);
        if (Math.Abs(newZoom - _zoom) < 1e-9) return false;

        var oldScale = WorldScale;
        var wx = (_centerNx * oldScale - ViewportWidth / 2 + anchorX) / oldScale;
        var wy = (_centerNy * oldScale - ViewportHeight / 2 + anchorY) / oldScale;

        _zoom = newZoom;
        var newScale = WorldScale;

        _centerNx = wx + (ViewportWidth / 2 - anchorX) / newScale;
        _centerNy = Math.Clamp(wy + (ViewportHeight / 2 - anchorY) / newScale, 0, 1);
        return true;
    }

    /// <summary>
    /// Converts a pinch scale ratio into a zoom delta. Zoom is logarithmic, so a
    /// linear finger-distance ratio must go through log2 for the map to track the
    /// fingers 1:1 — a factor of 2 is exactly one zoom level.
    /// </summary>
    public bool PinchAt(double scaleFactor, double anchorX, double anchorY)
    {
        if (!double.IsFinite(scaleFactor) || scaleFactor <= 0) return false;
        if (Math.Abs(scaleFactor - 1.0) < 1e-6) return false;
        return ZoomAt(_zoom + Math.Log2(scaleFactor), anchorX, anchorY);
    }

    /// <summary>
    /// Pans by a screen-space delta in pixels. Latitude is clamped on every step,
    /// so an inertial flick at extreme latitude stays bounded instead of wrapping
    /// or going non-finite.
    /// </summary>
    public bool PanBy(double dx, double dy)
    {
        if (dx == 0 && dy == 0) return false;

        var scale = WorldScale;
        _centerNx -= dx / scale;
        _centerNy = Math.Clamp(_centerNy - dy / scale, 0, 1);
        return true;
    }

    /// <summary>Zooms one whole level in, snapping fractional pinch zoom to an integer.</summary>
    public bool ZoomInStep() =>
        ZoomAt(Math.Floor(_zoom) + 1, ViewportWidth / 2, ViewportHeight / 2);

    /// <summary>Zooms one whole level out, snapping fractional pinch zoom to an integer.</summary>
    public bool ZoomOutStep() =>
        ZoomAt(Math.Ceiling(_zoom) - 1, ViewportWidth / 2, ViewportHeight / 2);
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TerraScout.Models;
using TerraScout.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

// Both Microsoft.UI.Dispatching and Windows.System declare a DispatcherQueueTimer,
// and Windows.System is already needed here for VirtualKey. The WinUI one is the
// match for this control's DispatcherQueue.
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace TerraScout.Controls;

public sealed class LayerState
{
    public required TileSource Source { get; init; }
    public bool Visible { get; set; }
    public double Opacity { get; set; } = 1.0;
}

/// <summary>
/// Immediate-mode slippy map drawn with Win2D. Rendering into a single
/// <see cref="CanvasControl"/> rather than managing one XAML Image per tile keeps
/// pan/zoom smooth and runs identically on x64 and ARM64.
/// </summary>
public sealed class MapView : UserControl
{
    public const double MinZoomLevel = MapCamera.MinZoomLevel;
    public const double MaxZoomLevel = MapCamera.MaxZoomLevel;

    private readonly TileLoader _loader;
    private readonly CanvasControl _canvas = new();

    // Decoded, device-bound tiles. A null value means "known to be unavailable".
    private readonly ConcurrentDictionary<string, CanvasBitmap?> _bitmaps = new();
    private readonly ConcurrentDictionary<string, byte> _decoding = new();
    private bool _resourcesReady;

    // WordWrapping.NoWrap is required: these layouts are measured with an
    // unconstrained width, and any wrapping mode would break single words apart.
    private static readonly CanvasTextFormat LabelFormat =
        new()
        {
            FontFamily = "Segoe UI",
            FontSize = 12,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };

    private static readonly CanvasTextFormat ScaleFormat =
        new()
        {
            FontFamily = "Segoe UI",
            FontSize = 11,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };

    /// <summary>Layout box for text we measure rather than constrain.</summary>
    private const float MeasureUnbounded = 4096f;

    private static readonly Color AccentColor = Color.FromArgb(0xFF, 0xFF, 0x6B, 0x35);
    private static readonly Color HaloColor = Color.FromArgb(180, 0, 0, 0);
    private static readonly Color ScaleHaloColor = Color.FromArgb(150, 0, 0, 0);
    private static readonly Color ShadowColor = Color.FromArgb(160, 0, 0, 0);

    // The readout is clickable, so it darkens under the pointer and flashes the
    // app accent to acknowledge a copy.
    private static readonly Color ReadoutHoverColor = Color.FromArgb(205, 0, 0, 0);
    private static readonly Color ReadoutCopiedColor = Color.FromArgb(220, 0xFF, 0x6B, 0x35);
    private static readonly Color ReadoutFailedColor = Color.FromArgb(220, 0xC0, 0x39, 0x2B);

    // Blue reads as "me" on every mapping app, and stays distinct from the
    // orange waypoints and from terrain and land-status overlays alike.
    private static readonly Color GpsColor = Color.FromArgb(0xFF, 0x2E, 0x9B, 0xFF);
    private static readonly Color GpsStaleColor = Color.FromArgb(0xFF, 0x8E, 0x9A, 0xA6);
    private static readonly Color AccuracyFill = Color.FromArgb(38, 0x2E, 0x9B, 0xFF);
    private static readonly Color AccuracyStroke = Color.FromArgb(110, 0x2E, 0x9B, 0xFF);
    private static readonly Color TrackColor = Color.FromArgb(0xFF, 0x36, 0xD3, 0x99);
    private static readonly Color TrackInactiveColor = Color.FromArgb(0xFF, 0x1F, 0x7C, 0x5D);

    private readonly MapCamera _camera = new();

    private Point _lastPointer;
    private bool _dragging;
    private uint _dragPointerId;

    /// <summary>
    /// Ground position under the mouse, or null when the pointer is elsewhere.
    /// The on-map readout prefers this over the map center, because while the
    /// cursor is on the map that is the coordinate the user is actually reading.
    /// </summary>
    private (double Lat, double Lon)? _cursor;

    /// <summary>
    /// Screen bounds of the coordinate readout, refreshed on every draw so hit
    /// testing follows the window as it resizes and the label changes width.
    /// <see cref="Rect.Empty"/> while the readout is not being drawn.
    /// </summary>
    private Rect _readoutRect = Rect.Empty;

    /// <summary>True while the pointer is resting on the readout.</summary>
    private bool _overReadout;

    /// <summary>
    /// When the last copy attempt happened, so the readout can acknowledge it
    /// briefly rather than succeeding or failing silently.
    /// </summary>
    private DateTime _copyNoticeAt = DateTime.MinValue;

    /// <summary>Whether that last attempt failed, which changes the notice.</summary>
    private bool _copyFailed;

    /// <summary>Clears the copy acknowledgement once it has been shown.</summary>
    private DispatcherQueueTimer? _copiedTimer;

    private static readonly TimeSpan CopiedShownFor = TimeSpan.FromSeconds(1.4);

    /// <summary>
    /// The waypoint currently being dragged to a new position, if any. Only the
    /// selected waypoint is draggable, so panning a pin-dense map cannot move a
    /// camp by accident.
    /// </summary>
    private Waypoint? _movingWaypoint;

    /// <summary>
    /// True once a move drag has actually changed the position, so a click that
    /// never moved does not count as an edit worth saving.
    /// </summary>
    private bool _waypointMoved;

    public List<LayerState> Layers { get; } = new();
    public List<Waypoint> Waypoints { get; } = new();

    private GpsFix? _fix;
    private DateTime _fixReceivedAt;

    /// <summary>
    /// The recorded breadcrumb datasets, owned by the window's <see cref="TrackLog"/>
    /// and drawn live as the active one grows.
    /// </summary>
    public IReadOnlyList<TrackDataset>? Tracks { get; set; }

    /// <summary>Id of the dataset currently being recorded, drawn brighter than the rest.</summary>
    public string? ActiveTrackId { get; set; }

    /// <summary>Keeps the map centered on each incoming fix.</summary>
    public bool FollowGps { get; private set; }

    public event Action? ViewChanged;
    public event Action<double, double>? MapRightClicked;

    /// <summary>Raised when a map click selects a waypoint, or clears the selection.</summary>
    public event Action<Waypoint?>? WaypointSelected;

    /// <summary>
    /// Raised once at the end of a drag that repositioned a waypoint, so the
    /// window can persist it without writing to disk on every pointer move.
    /// </summary>
    public event Action<Waypoint>? WaypointMoved;

    /// <summary>
    /// The waypoint drawn with a selection ring, and the only one that can be
    /// dragged to a new position.
    /// </summary>
    public string? SelectedWaypointId { get; private set; }

    public void SetSelectedWaypoint(string? id)
    {
        if (SelectedWaypointId == id) return;
        SelectedWaypointId = id;
        Invalidate();
    }

    /// <summary>
    /// Raised when a manual pan turns follow mode off, so the side pane's toggle
    /// stays truthful without polling.
    /// </summary>
    public event Action? FollowGpsDisabled;

    /// <summary>
    /// The camera with its viewport synced to the current control size. All view
    /// math goes through here so it stays testable in isolation.
    /// </summary>
    private MapCamera Cam
    {
        get
        {
            _camera.SetViewport(ActualWidth, ActualHeight);
            return _camera;
        }
    }

    public double Zoom
    {
        get => _camera.Zoom;
        set
        {
            Cam.Zoom = value;
            Invalidate();
            ViewChanged?.Invoke();
        }
    }

    public double CenterLat => _camera.CenterLat;
    public double CenterLon => _camera.CenterLon;

    public MapView(TileLoader loader)
    {
        _loader = loader;
        _loader.TileReady += OnTileReady;

        _canvas.ClearColor = Color.FromArgb(0xFF, 24, 26, 28);
        _canvas.CreateResources += OnCreateResources;
        _canvas.Draw += OnDraw;
        Content = _canvas;

        IsTabStop = true;
        UseSystemFocusVisuals = false;

        // Touch and pen deliver real pan/pinch gestures with native inertia; mouse
        // goes through the pointer events below so the two paths never fight.
        ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.TranslateY |
                           ManipulationModes.TranslateInertia | ManipulationModes.Scale |
                           ManipulationModes.ScaleInertia;

        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
        PointerExited += OnPointerExited;
        PointerWheelChanged += OnPointerWheelChanged;
        ManipulationDelta += OnManipulationDelta;
        ManipulationStarted += OnManipulationStarted;
        ManipulationCompleted += (_, _) => EndWaypointDrag();
        RightTapped += OnRightTapped;
        Tapped += OnTapped;
        DoubleTapped += OnDoubleTapped;
        KeyDown += OnKeyDown;

        // The viewport bounds change when the window or side pane resizes, which
        // the download estimate depends on.
        SizeChanged += (_, _) =>
        {
            Invalidate();
            ViewChanged?.Invoke();
        };

        Unloaded += (_, _) =>
        {
            _loader.TileReady -= OnTileReady;
            _canvas.RemoveFromVisualTree();
        };
    }

    public void Invalidate()
    {
        if (DispatcherQueue.HasThreadAccess) _canvas.Invalidate();
        else DispatcherQueue.TryEnqueue(() => _canvas.Invalidate());
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        // A lost or recreated device invalidates every cached tile surface.
        _bitmaps.Clear();
        _decoding.Clear();
        _resourcesReady = true;
    }

    private void OnTileReady() => Invalidate();

    public void SetCenter(double lat, double lon)
    {
        Cam.SetCenter(lat, lon);
        Invalidate();
        ViewChanged?.Invoke();
    }

    /// <summary>
    /// Supplies the latest position, or null to clear the marker when GPS stops.
    /// Recenters the map when follow mode is on.
    /// </summary>
    public void SetGpsFix(GpsFix? fix)
    {
        _fix = fix;
        _fixReceivedAt = DateTime.UtcNow;

        if (fix is { } f && FollowGps)
        {
            Cam.SetCenter(f.Lat, f.Lon);
            ViewChanged?.Invoke();
        }

        Invalidate();
    }

    public void SetFollowGps(bool follow)
    {
        if (FollowGps == follow) return;
        FollowGps = follow;

        if (follow && _fix is { } f) SetCenter(f.Lat, f.Lon);
        else Invalidate();
    }

    /// <summary>Zooms one whole level in, snapping fractional pinch zoom to an integer.</summary>
    public void ZoomInStep() => Apply(Cam.ZoomInStep());

    /// <summary>Zooms one whole level out, snapping fractional pinch zoom to an integer.</summary>
    public void ZoomOutStep() => Apply(Cam.ZoomOutStep());

    /// <summary>Repaints and notifies listeners when a camera operation changed the view.</summary>
    private void Apply(bool changed)
    {
        if (!changed) return;
        Invalidate();
        ViewChanged?.Invoke();
    }

    public (double Lat, double Lon) ScreenToGeo(Point p) => Cam.ScreenToGeo(p.X, p.Y);

    /// <summary>Screen position of a geographic point, in the same space as pointer input.</summary>
    private Vector2 GeoToScreen(double lat, double lon)
    {
        var cam = Cam;
        var (originX, originY) = cam.Origin;
        return new Vector2(
            (float)(Mercator.LonToNormX(lon) * cam.WorldScale - originX),
            (float)(Mercator.LatToNormY(lat) * cam.WorldScale - originY));
    }

    /// <summary>
    /// The topmost waypoint marker under a pointer, or null. The radius is
    /// larger than the drawn dot so the target stays reachable with a finger.
    /// </summary>
    private Waypoint? HitTestWaypoint(Point p)
    {
        const float RadiusSq = 20f * 20f;
        var probe = new Vector2((float)p.X, (float)p.Y);

        // Reverse order so the marker drawn last, and therefore on top, wins.
        for (var i = Waypoints.Count - 1; i >= 0; i--)
        {
            var wp = Waypoints[i];
            if (Vector2.DistanceSquared(GeoToScreen(wp.Lat, wp.Lon), probe) <= RadiusSq)
                return wp;
        }

        return null;
    }

    /// <summary>
    /// Begins a drag when the press lands on the already-selected waypoint, or
    /// changes the selection otherwise. Returns true when the press was consumed
    /// and must not start a map pan.
    /// </summary>
    private bool TryBeginWaypointDrag(Point position)
    {
        var hit = HitTestWaypoint(position);

        if (hit is null)
        {
            if (SelectedWaypointId is null) return false;

            // Clicking bare map clears the selection, which also disarms dragging.
            SetSelectedWaypoint(null);
            WaypointSelected?.Invoke(null);
            return false;
        }

        if (SelectedWaypointId == hit.Id)
        {
            _movingWaypoint = hit;
            _waypointMoved = false;
            return true;
        }

        SetSelectedWaypoint(hit.Id);
        WaypointSelected?.Invoke(hit);
        return true;
    }

    /// <summary>Moves the waypoint being dragged to the pointer's ground position.</summary>
    private void DragWaypointTo(Point position)
    {
        if (_movingWaypoint is null) return;

        var (lat, lon) = ScreenToGeo(position);
        if (!double.IsFinite(lat) || !double.IsFinite(lon)) return;

        _movingWaypoint.Lat = lat;
        _movingWaypoint.Lon = lon;
        _waypointMoved = true;
        _cursor = (lat, lon);
        Invalidate();
    }

    /// <summary>Ends a waypoint drag, reporting the move only if it changed anything.</summary>
    private void EndWaypointDrag()
    {
        var wp = _movingWaypoint;
        _movingWaypoint = null;
        if (wp is null) return;

        if (_waypointMoved) WaypointMoved?.Invoke(wp);
        _waypointMoved = false;
        Invalidate();
    }

    /// <summary>Geographic bounds of the current viewport, used by the region downloader.</summary>
    public (double North, double South, double East, double West) GetBounds() => Cam.GetBounds();

    /// <summary>
    /// Applies a new zoom level while keeping the geographic point under
    /// <paramref name="anchor"/> exactly fixed on screen. Shared by wheel, pinch,
    /// double-tap and the on-screen zoom buttons.
    /// </summary>
    private void ZoomAt(double newZoom, Point anchor) =>
        Apply(Cam.ZoomAt(newZoom, anchor.X, anchor.Y));

    /// <summary>
    /// Pans by a screen-space delta in pixels. Latitude is clamped on every step,
    /// so an inertial flick at extreme latitude stays bounded.
    ///
    /// Every caller is a real user gesture, so this is also where follow mode is
    /// released — dragging the map away from the vehicle and having it snap back
    /// a second later would be unusable.
    /// </summary>
    private void PanBy(double dx, double dy)
    {
        if (FollowGps && (dx != 0 || dy != 0))
        {
            FollowGps = false;
            FollowGpsDisabled?.Invoke();
        }

        Apply(Cam.PanBy(dx, dy));
    }

    // ---------- Tile decoding ----------

    private static string Key(string layerId, int z, int x, int y) => $"{layerId}/{z}/{x}/{y}";

    /// <summary>
    /// Returns a device-ready tile if one is available, otherwise starts decoding
    /// whatever the loader has and returns null for this frame.
    /// </summary>
    private CanvasBitmap? GetBitmap(TileSource src, int z, int x, int y)
    {
        var key = Key(src.Id, z, x, y);
        if (_bitmaps.TryGetValue(key, out var bmp)) return bmp;

        var bytes = _loader.Get(src, z, x, y);
        if (bytes is not { Length: > 0 }) return null;

        if (_resourcesReady && _decoding.TryAdd(key, 0))
            _ = DecodeAsync(key, bytes);

        return null;
    }

    private async Task DecodeAsync(string key, byte[] bytes)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            _bitmaps[key] = await CanvasBitmap.LoadAsync(_canvas, stream);
        }
        catch
        {
            _bitmaps[key] = null;
        }
        finally
        {
            _decoding.TryRemove(key, out _);
            Invalidate();
        }
    }

    // ---------- Rendering ----------

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        var cam = Cam;

        // Fractional zoom renders directly, so a pinch scales smoothly instead of
        // snapping between integer levels.
        var iz = (int)Math.Floor(cam.Zoom);
        var tileScale = Math.Pow(2, cam.Zoom - iz);
        var displayTile = Mercator.TileSize * tileScale;

        var (originX, originY) = cam.Origin;

        var minTx = (int)Math.Floor(originX / displayTile);
        var maxTx = (int)Math.Floor((originX + ActualWidth) / displayTile);
        var minTy = (int)Math.Floor(originY / displayTile);
        var maxTy = (int)Math.Floor((originY + ActualHeight) / displayTile);

        var maxIndex = 1 << iz;

        foreach (var layer in Layers.Where(l => l.Visible))
        {
            var src = layer.Source;
            // Clamp to the source's published zoom range, then reuse its deepest
            // level when the user zooms past it.
            var sz = Math.Clamp(iz, src.MinZoom, src.MaxZoom);
            if (iz < src.MinZoom) continue;

            var opacity = (float)layer.Opacity;

            for (var tx = minTx; tx <= maxTx; tx++)
            {
                for (var ty = minTy; ty <= maxTy; ty++)
                {
                    if (ty < 0 || ty >= maxIndex) continue;
                    var wrappedX = ((tx % maxIndex) + maxIndex) % maxIndex;

                    var rect = new Rect(
                        Math.Floor(tx * displayTile - originX),
                        Math.Floor(ty * displayTile - originY),
                        Math.Ceiling(displayTile) + 1,
                        Math.Ceiling(displayTile) + 1);

                    if (sz == iz)
                        DrawTileOrAncestor(ds, src, iz, wrappedX, ty, rect, opacity);
                    else
                        DrawScaled(ds, src, sz, iz - sz, wrappedX, ty, rect, opacity);
                }
            }
        }

        DrawTrack(ds, cam.WorldScale, originX, originY);
        DrawWaypoints(ds, cam.WorldScale, originX, originY);
        DrawGpsPosition(ds, cam.WorldScale, originX, originY);
        DrawScaleBar(ds);
        DrawReadout(ds);
    }

    /// <summary>
    /// Draws the requested tile, or the matching sub-region of the nearest cached
    /// ancestor. The fallback is what keeps the map readable while panning and
    /// when offline.
    /// </summary>
    private void DrawTileOrAncestor(
        CanvasDrawingSession ds, TileSource src, int z, int x, int y, Rect rect, float opacity)
    {
        var img = GetBitmap(src, z, x, y);
        if (img is not null)
        {
            ds.DrawImage(img, rect, img.Bounds, opacity, CanvasImageInterpolation.Linear);
            return;
        }

        for (var k = 1; k <= 4; k++)
        {
            if (z - k < src.MinZoom || z - k < 0) break;
            if (DrawScaled(ds, src, z - k, k, x, y, rect, opacity)) return;
        }
    }

    /// <summary>
    /// Draws tile (<paramref name="x"/>, <paramref name="y"/>) at level
    /// <c>sz + k</c> by sampling the sub-region of its ancestor at level
    /// <paramref name="sz"/>. Also covers sources whose max zoom is shallower
    /// than the current view.
    /// </summary>
    private bool DrawScaled(
        CanvasDrawingSession ds, TileSource src, int sz, int k, int x, int y, Rect rect, float opacity)
    {
        if (k <= 0) return false;

        var px = x >> k;
        var py = y >> k;
        var img = GetBitmap(src, sz, px, py);
        if (img is null) return false;

        var factor = 1 << k;
        var subX = x - (px << k);
        var subY = y - (py << k);

        var sw = img.Size.Width / factor;
        var sh = img.Size.Height / factor;
        var source = new Rect(subX * sw, subY * sh, sw, sh);

        ds.DrawImage(img, rect, source, opacity, CanvasImageInterpolation.Linear);
        return true;
    }

    /// <summary>
    /// Draws each recorded breadcrumb dataset. Segments entirely outside the
    /// viewport are skipped, which keeps a long multi-hour track cheap to draw
    /// while zoomed in.
    /// </summary>
    private void DrawTrack(CanvasDrawingSession ds, double scale, double originX, double originY)
    {
        if (Tracks is null) return;

        foreach (var dataset in Tracks)
        {
            var points = dataset.Points;
            if (!dataset.Visible || points.Count < 2) continue;

            // Finished datasets are muted so the trail being recorded right now
            // stays readable where routes overlap.
            var color = dataset.Id == ActiveTrackId ? TrackColor : TrackInactiveColor;

            var prev = new Vector2(
                (float)(Mercator.LonToNormX(points[0].Lon) * scale - originX),
                (float)(Mercator.LatToNormY(points[0].Lat) * scale - originY));

            for (var i = 1; i < points.Count; i++)
            {
                var current = new Vector2(
                    (float)(Mercator.LonToNormX(points[i].Lon) * scale - originX),
                    (float)(Mercator.LatToNormY(points[i].Lat) * scale - originY));

                if (SegmentVisible(prev, current))
                {
                    ds.DrawLine(prev, current, ShadowColor, 5f);
                    ds.DrawLine(prev, current, color, 2.5f);
                }

                prev = current;
            }
        }
    }

    /// <summary>Cheap reject for a segment whose bounding box misses the viewport.</summary>
    private bool SegmentVisible(Vector2 a, Vector2 b)
    {
        const float Margin = 32f;
        return Math.Max(a.X, b.X) >= -Margin && Math.Min(a.X, b.X) <= ActualWidth + Margin &&
               Math.Max(a.Y, b.Y) >= -Margin && Math.Min(a.Y, b.Y) <= ActualHeight + Margin;
    }

    /// <summary>
    /// Draws the current position: an accuracy circle in real ground units, a
    /// heading cone when moving, and the position puck itself.
    /// </summary>
    private void DrawGpsPosition(
        CanvasDrawingSession ds, double scale, double originX, double originY)
    {
        if (_fix is not { } fix) return;

        var sx = Mercator.LonToNormX(fix.Lon) * scale - originX;
        var sy = Mercator.LatToNormY(fix.Lat) * scale - originY;
        var center = new Vector2((float)sx, (float)sy);

        // A fix that stops updating must not keep claiming to be live.
        var stale = DateTime.UtcNow - _fixReceivedAt > TimeSpan.FromSeconds(10);
        var color = stale ? GpsStaleColor : GpsColor;

        var offscreen = sx < -60 || sy < -60 || sx > ActualWidth + 60 || sy > ActualHeight + 60;
        if (offscreen)
        {
            DrawOffscreenArrow(ds, center, color);
            return;
        }

        if (fix.AccuracyM is { } accuracy && double.IsFinite(accuracy) && accuracy > 0 && !stale)
        {
            var mpp = Mercator.MetersPerPixel(fix.Lat, Zoom);
            // Clamped: a 2 km circle from a Wi-Fi position would otherwise flood
            // the whole viewport with translucent blue.
            var radius = (float)Math.Clamp(accuracy / mpp, 0, Math.Max(ActualWidth, ActualHeight));

            if (radius > 10)
            {
                ds.FillCircle(center, radius, AccuracyFill);
                ds.DrawCircle(center, radius, AccuracyStroke, 1.5f);
            }
        }

        if (fix.HeadingDeg is { } heading && double.IsFinite(heading) && !stale)
            DrawHeadingCone(ds, center, heading, color);

        ds.FillCircle(center, 9, ShadowColor);
        ds.FillCircle(center, 7, color);
        ds.DrawCircle(center, 7, Colors.White, 2.5f);
    }

    /// <summary>
    /// A cone pointing along the course over ground. Bearings are clockwise from
    /// north while screen Y grows downward, so north maps to -Y.
    /// </summary>
    private static void DrawHeadingCone(
        CanvasDrawingSession ds, Vector2 center, double headingDeg, Color color)
    {
        var rad = headingDeg * Math.PI / 180.0;
        var dir = new Vector2((float)Math.Sin(rad), (float)-Math.Cos(rad));
        var perp = new Vector2(-dir.Y, dir.X);

        var tip = center + dir * 26f;
        var left = center + dir * 6f - perp * 9f;
        var right = center + dir * 6f + perp * 9f;

        using var geometry = CanvasGeometry.CreatePolygon(ds, new[] { tip, left, right });
        ds.FillGeometry(geometry, Color.FromArgb(200, color.R, color.G, color.B));
        ds.DrawGeometry(geometry, Colors.White, 1.5f);
    }

    /// <summary>
    /// When the position is off screen — common with follow mode off — an edge
    /// marker still shows which way it lies.
    /// </summary>
    private void DrawOffscreenArrow(CanvasDrawingSession ds, Vector2 target, Color color)
    {
        var center = new Vector2((float)(ActualWidth / 2), (float)(ActualHeight / 2));
        var delta = target - center;
        if (delta.LengthSquared() < 1) return;

        var dir = Vector2.Normalize(delta);
        var edge = new Vector2(
            Math.Clamp(target.X, 22f, (float)ActualWidth - 22f),
            Math.Clamp(target.Y, 22f, (float)ActualHeight - 70f));

        var perp = new Vector2(-dir.Y, dir.X);
        using var geometry = CanvasGeometry.CreatePolygon(ds, new[]
        {
            edge + dir * 11f,
            edge - dir * 7f - perp * 8f,
            edge - dir * 7f + perp * 8f,
        });

        ds.FillGeometry(geometry, Color.FromArgb(220, color.R, color.G, color.B));
        ds.DrawGeometry(geometry, Colors.White, 1.5f);
    }

    private void DrawWaypoints(CanvasDrawingSession ds, double scale, double originX, double originY)
    {
        if (Waypoints.Count == 0) return;

        foreach (var wp in Waypoints)
        {
            var sx = Mercator.LonToNormX(wp.Lon) * scale - originX;
            var sy = Mercator.LatToNormY(wp.Lat) * scale - originY;

            if (sx < -50 || sy < -50 || sx > ActualWidth + 50 || sy > ActualHeight + 50) continue;

            var center = new Vector2((float)sx, (float)sy);
            var selected = wp.Id == SelectedWaypointId;

            if (selected)
            {
                // A halo ring marks the pin that can be dragged, and grows while
                // it is actually moving so the gesture is unmistakable.
                var radius = ReferenceEquals(wp, _movingWaypoint) ? 16f : 13f;
                ds.FillEllipse(center, radius, radius, Color.FromArgb(60, AccentColor.R, AccentColor.G, AccentColor.B));
                ds.DrawEllipse(center, radius, radius, Colors.White, 2);
            }

            ds.FillEllipse(center, 7, 7, AccentColor);
            ds.DrawEllipse(center, 7, 7, Colors.White, 2);

            using var layout = new CanvasTextLayout(
                ds, wp.Name, LabelFormat, MeasureUnbounded, MeasureUnbounded);
            var b = layout.LayoutBounds;

            ds.FillRoundedRectangle(
                new Rect(sx + 11, sy - 9, b.Width + 8, b.Height + 4), 3, 3, HaloColor);
            ds.DrawTextLayout(layout, (float)(sx + 15), (float)(sy - 7), Colors.White);
        }
    }

    private void DrawScaleBar(CanvasDrawingSession ds)
    {
        var mpp = Mercator.MetersPerPixel(CenterLat, Zoom);
        if (mpp <= 0 || double.IsNaN(mpp)) return;

        // Choose a round distance that fits within ~180 px.
        var targetMeters = mpp * 180;
        var nice = new[] { 50.0, 100, 200, 500, 1000, 2000, 5000, 10_000, 20_000, 50_000, 100_000 };
        var meters = nice.LastOrDefault(n => n <= targetMeters, 50.0);
        var px = (float)(meters / mpp);

        var miles = meters / 1609.344;
        var label = meters >= 1000
            ? $"{meters / 1000:0.#} km  /  {miles:0.#} mi"
            : $"{meters:0} m  /  {meters * 3.28084:0} ft";

        // Measured before anything is positioned: the label sits under the bar,
        // so its height is what decides how far up the bar has to start.
        using var layout = new CanvasTextLayout(
            ds, label, ScaleFormat, MeasureUnbounded, MeasureUnbounded);
        var b = layout.LayoutBounds;

        // Bottom-left corner. The label is pinned to the same text top as the
        // right-anchored coordinate readout, so the two corners share a
        // baseline and read as one bottom strip.
        const float x0 = 14f;
        var labelTop = (float)(ActualHeight - b.Height - 24);

        // The bar stacks above its label. The end ticks reach 5 px below the
        // line and the halo starts 1 px above the text, so backing off 10 px
        // leaves a 4 px gap between the tick feet and the halo.
        var y = labelTop - 10;

        foreach (var (color, width) in new[] { (ShadowColor, 4f), (Colors.White, 2f) })
        {
            ds.DrawLine(x0, y, x0 + px, y, color, width);
            ds.DrawLine(x0, y - 5, x0, y + 5, color, width);
            ds.DrawLine(x0 + px, y - 5, x0 + px, y + 5, color, width);
        }

        ds.FillRoundedRectangle(
            new Rect(x0 - 3, labelTop - 1, b.Width + 8, b.Height + 3), 3, 3, ScaleHaloColor);
        ds.DrawTextLayout(layout, x0 + 1, labelTop, Colors.White);
    }

    /// <summary>
    /// Coordinate and zoom readout, drawn on the map itself rather than in a
    /// status bar so the map keeps the full window height.
    ///
    /// It reports the position under the mouse when there is one, because that
    /// is the point the user is pointing at; otherwise it reports the map
    /// center, which is what the crosshair of a touch pinch converges on.
    ///
    /// Clicking or tapping it copies the coordinate - see <see cref="CopyReadout"/>.
    /// </summary>
    private void DrawReadout(CanvasDrawingSession ds)
    {
        var (lat, lon) = _cursor ?? (CenterLat, CenterLon);
        if (!double.IsFinite(lat) || !double.IsFinite(lon))
        {
            // Nothing drawn means nothing to click.
            _readoutRect = Rect.Empty;
            return;
        }

        var notice = DateTime.UtcNow - _copyNoticeAt < CopiedShownFor;
        var prefix = notice
            ? _copyFailed ? "Copy failed" : "Copied"
            : _cursor is null ? "Center" : "Cursor";

        var label = $"{prefix}  {lat:F5}, {lon:F5}      Zoom {Zoom:F1}";

        using var layout = new CanvasTextLayout(
            ds, label, ScaleFormat, MeasureUnbounded, MeasureUnbounded);
        var b = layout.LayoutBounds;

        // Anchored to the bottom-right corner, so the scale bar owns the
        // bottom-left on its own. Right-aligning also steadies the readout:
        // the label changes width as "Center" becomes "Cursor" and as the
        // coordinate sign and digit count change, and pinning the right edge
        // keeps the trailing zoom value from sliding around on every redraw.
        //
        // The halo is inset 3 px left and extends 10 px wide, so its right
        // edge lands at x0 + b.Width + 7; solving for a 14 px gutter gives the
        // offset below. Clamped so an unusually wide label in a narrow window
        // runs off the right rather than off the left, where it would collide
        // with the scale bar.
        var x0 = Math.Max(14f, (float)(ActualWidth - b.Width - 21));

        // Share a text top with the scale bar's label, which is anchored the
        // same way in the opposite corner, so the two read as one bottom strip.
        var top = (float)(ActualHeight - b.Height - 24);

        var halo = new Rect(x0 - 3, top - 1, b.Width + 10, b.Height + 4);
        var fill = notice
            ? _copyFailed ? ReadoutFailedColor : ReadoutCopiedColor
            : _overReadout ? ReadoutHoverColor
            : ScaleHaloColor;

        ds.FillRoundedRectangle(halo, 3, 3, fill);
        ds.DrawTextLayout(layout, x0 + 1, top, Colors.White);

        // The halo is only ~19 px tall, which is well under a comfortable touch
        // target, so the hit area is padded out around it. Padding is added
        // after drawing so it enlarges the target without enlarging the visual.
        _readoutRect = new Rect(
            halo.X - 10, halo.Y - 10, halo.Width + 20, halo.Height + 20);
    }

    /// <summary>
    /// Puts the displayed coordinate on the clipboard as bare decimal degrees.
    /// That is the one format every major map app accepts pasted straight into
    /// its search box - Google Maps, Apple Maps, Bing, OpenStreetMap, CalTopo
    /// and Gaia all parse "44.42760, -110.58848" without further massaging.
    /// The label and zoom are deliberately left out for that reason.
    /// </summary>
    private void CopyReadout()
    {
        var (lat, lon) = _cursor ?? (CenterLat, CenterLon);
        if (!double.IsFinite(lat) || !double.IsFinite(lon)) return;

        // Invariant culture rather than the user's: a locale that writes
        // decimals with a comma would produce "44,42760, -110,58848", which no
        // map app can parse and which is ambiguous even to a human.
        var text = string.Format(CultureInfo.InvariantCulture, "{0:F5}, {1:F5}", lat, lon);

        _copyFailed = false;

        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch (Exception)
        {
            // The clipboard is a shared OS resource and another process can hold
            // it open, so this genuinely does fail in the wild. Say so in the
            // readout rather than failing silently - otherwise the next paste
            // quietly yields whatever was on the clipboard before, which is far
            // worse than knowing the copy did not take.
            _copyFailed = true;
        }

        if (!_copyFailed)
        {
            try
            {
                // Without this the text is dropped when TerraScout exits, which
                // is exactly when someone is most likely to go and paste it.
                Clipboard.Flush();
            }
            catch (Exception)
            {
                // Flush is best-effort; the copy itself already succeeded.
            }
        }

        _copyNoticeAt = DateTime.UtcNow;

        _copiedTimer ??= CreateCopiedTimer();
        _copiedTimer.Stop();
        _copiedTimer.Start();

        Invalidate();
    }

    private DispatcherQueueTimer CreateCopiedTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = CopiedShownFor;
        timer.IsRepeating = false;

        // Only needed to repaint once the acknowledgement has expired; the
        // elapsed check in DrawReadout is what actually decides what is shown.
        timer.Tick += (_, _) => Invalidate();
        return timer;
    }

    // ---------- Mouse / pen ----------

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;

        Focus(FocusState.Pointer);

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;

        // The readout is chrome drawn on top of the map, so a click on it copies
        // the coordinate rather than starting a pan.
        if (_readoutRect.Contains(point.Position))
        {
            CopyReadout();
            e.Handled = true;
            return;
        }

        _lastPointer = point.Position;
        _dragPointerId = e.Pointer.PointerId;
        CapturePointer(e.Pointer);
        e.Handled = true;

        // A drag that starts on the selected pin moves it instead of the map.
        if (TryBeginWaypointDrag(point.Position)) return;

        _dragging = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;

        var pos = e.GetCurrentPoint(this).Position;

        if (_movingWaypoint is not null && e.Pointer.PointerId == _dragPointerId)
        {
            DragWaypointTo(pos);
            return;
        }

        var panning = _dragging && e.Pointer.PointerId == _dragPointerId;

        if (panning)
        {
            PanBy(pos.X - _lastPointer.X, pos.Y - _lastPointer.Y);
            _lastPointer = pos;
        }

        SetOverReadout(!panning && _readoutRect.Contains(pos));

        if (_overReadout)
        {
            // While the pointer is on the readout it is pointing at chrome, not
            // at ground, so the readout falls back to the map center. Without
            // this it would report the coordinate of its own corner, and the
            // value would still be sliding as you moved in to click it.
            _cursor = null;
        }
        else
        {
            var (lat, lon) = ScreenToGeo(pos);
            _cursor = (lat, lon);
        }

        // PanBy already invalidated; a second request would just redraw the same
        // frame's worth of tiles twice per mouse move.
        if (!panning) Invalidate();
    }

    /// <summary>
    /// Tracks readout hover, and switches to a hand cursor so the readout looks
    /// as clickable as it is. Cursors are only touched on an actual change of
    /// state, since assigning one per mouse move is needless churn.
    /// </summary>
    private void SetOverReadout(bool over)
    {
        if (over == _overReadout) return;

        _overReadout = over;
        ProtectedCursor = over
            ? InputSystemCursor.Create(InputSystemCursorShape.Hand)
            : null;
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        // The hand cursor has to be given back whether or not a drag is running,
        // otherwise it leaks onto whatever the pointer moves over next.
        SetOverReadout(false);

        // A drag can legitimately leave the control while the pointer is
        // captured; the readout should keep tracking until the button is up.
        if (_dragging) return;

        _cursor = null;
        Invalidate();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _dragPointerId) return;

        if (_movingWaypoint is not null)
        {
            EndWaypointDrag();
            ReleasePointerCapture(e.Pointer);
            return;
        }

        if (!_dragging) return;

        _dragging = false;
        ReleasePointerCapture(e.Pointer);
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _dragPointerId) return;

        _dragging = false;
        EndWaypointDrag();
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);

        // Precision touchpads report fine-grained deltas; scale proportionally so
        // two-finger scroll zooms smoothly instead of in fixed jumps.
        var steps = point.Properties.MouseWheelDelta / 120.0;
        ZoomAt(Zoom + steps * 0.5, point.Position);
        e.Handled = true;
    }

    // ---------- Touch ----------

    private void OnManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
    {
        if (e.PointerDeviceType == PointerDeviceType.Mouse) return;

        // Same rule as the mouse: only the already-selected pin is draggable, so
        // an ordinary pan that happens to begin on a marker still pans.
        if (TryBeginWaypointDrag(e.Position)) e.Handled = true;
    }

    private void OnManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        // Mouse drag is already handled through the pointer events above.
        if (e.PointerDeviceType == PointerDeviceType.Mouse) return;

        if (_movingWaypoint is not null)
        {
            DragWaypointTo(e.Position);
            e.Handled = true;
            return;
        }

        var d = e.Delta;

        if (d.Translation.X != 0 || d.Translation.Y != 0)
            PanBy(d.Translation.X, d.Translation.Y);

        // Pinch is anchored on the midpoint between the fingers. Zoom is
        // logarithmic, so a linear scale ratio becomes a log2 delta, which keeps
        // the gesture 1:1 with the fingers.
        Apply(Cam.PinchAt(d.Scale, e.Position.X, e.Position.Y));

        // No cursor readout for touch — a finger covers the point it is over, so
        // the readout falls back to the map center, which is what the crosshair
        // of a pinch actually converges on.
        e.Handled = true;
    }

    /// <summary>Right-click, or touch press-and-hold, drops a camp marker.</summary>
    private void OnRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var position = e.GetPosition(this);

        // Chrome, not map: holding the readout should not bury a camp marker
        // underneath it.
        if (_readoutRect.Contains(position))
        {
            e.Handled = true;
            return;
        }

        // Holding on an existing camp selects it rather than stacking a new one
        // on top, which is the only way to arm a drag using touch alone.
        if (HitTestWaypoint(position) is { } hit)
        {
            SetSelectedWaypoint(hit.Id);
            WaypointSelected?.Invoke(hit);
            e.Handled = true;
            return;
        }

        var (lat, lon) = ScreenToGeo(position);
        MapRightClicked?.Invoke(lat, lon);
        e.Handled = true;
    }

    /// <summary>
    /// Copies the coordinate when the readout is tapped. Touch needs its own
    /// path because <see cref="OnPointerPressed"/> ignores touch entirely, so
    /// the manipulation gestures can own panning and pinching uncontested.
    /// </summary>
    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.PointerDeviceType != PointerDeviceType.Touch) return;
        if (!_readoutRect.Contains(e.GetPosition(this))) return;

        CopyReadout();
        e.Handled = true;
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var position = e.GetPosition(this);

        // Two quick copies should not also zoom the map out from under them.
        if (_readoutRect.Contains(position))
        {
            e.Handled = true;
            return;
        }

        ZoomAt(Zoom + 1, position);
        e.Handled = true;
    }

    // ---------- Keyboard ----------

    private static bool IsControlDown() =>
        InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        const double Step = 60.0; // screen pixels per arrow press

        // Ctrl+C mirrors clicking the readout. Worth having on its own merits -
        // it is the shortcut every user already reaches for, and it is the only
        // way to copy the coordinate without a pointer, so keyboard-only and
        // screen-reader users are not shut out of the feature.
        if (e.Key == VirtualKey.C && IsControlDown())
        {
            CopyReadout();
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Left: PanBy(Step, 0); break;
            case VirtualKey.Right: PanBy(-Step, 0); break;
            case VirtualKey.Up: PanBy(0, Step); break;
            case VirtualKey.Down: PanBy(0, -Step); break;
            case VirtualKey.Add: ZoomInStep(); e.Handled = true; return;
            case VirtualKey.Subtract: ZoomOutStep(); e.Handled = true; return;
            case (VirtualKey)0xBB: ZoomInStep(); e.Handled = true; return; // OEM plus
            case (VirtualKey)0xBD: ZoomOutStep(); e.Handled = true; return; // OEM minus
            default: return;
        }

        e.Handled = true;
    }
}

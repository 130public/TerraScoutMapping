using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TerraScout.Controls;
using TerraScout.Models;
using TerraScout.Services;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace TerraScout;

public sealed partial class MainWindow : Window
{
    private readonly TileCache _cache = new();
    private readonly TileLoader _loader;
    private readonly RegionDownloader _downloader;
    private readonly WaypointStore _store = new();
    private readonly MapView _map;
    private readonly GpsService _gps;
    private readonly TrackLog _track = new();

    private CancellationTokenSource? _dlCts;
    private bool _paneOpen = true;

    /// <summary>Guards the follow checkbox against re-entrancy when code sets it.</summary>
    private bool _syncingFollow;

    /// <summary>
    /// Guards the two-way waypoint selection binding between the list and the
    /// map so neither side echoes the other's update back.
    /// </summary>
    private bool _syncingSelection;

    /// <summary>
    /// The pane's designed open width, captured from XAML so the collapse toggle
    /// restores it without duplicating the literal.
    /// </summary>
    private readonly GridLength _paneWidth;

    public MainWindow()
    {
        InitializeComponent();

        _paneWidth = SidePaneColumn.Width;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ResizeToDip(1340, 860);

        _loader = new TileLoader(_cache);
        _downloader = new RegionDownloader(_loader);
        _map = new MapView(_loader);

        MapHost.Child = _map;

        BuildLayerControls();
        BuildZoomBoxes();

        _map.Waypoints.AddRange(_store.Load());
        RefreshWaypointList();

        _track.Load();
        _map.Tracks = _track.Datasets;
        RefreshTrackList();

        _gps = new GpsService(DispatcherQueue);
        _gps.FixReceived += OnGpsFix;
        _gps.StatusChanged += msg => GpsStatusText.Text = msg;
        _gps.Stopped += () => GpsToggle.IsOn = false;

        _map.ViewChanged += UpdateEstimate;
        _map.MapRightClicked += AddWaypoint;
        _map.WaypointSelected += wp => SyncListSelection(wp?.Id);
        _map.WaypointMoved += OnWaypointMoved;
        _map.FollowGpsDisabled += () => SyncFollowUi(false);

        BuildGpsSources();
        UpdateTrackStats();

        Closed += async (_, _) =>
        {
            _track.Save();
            await _gps.StopAsync();
        };

        RootGrid.Loaded += (_, _) =>
        {
            _map.Focus(FocusState.Programmatic);
            UpdateEstimate();
            UpdateCacheText();
        };
    }

    private void BuildLayerControls()
    {
        var first = true;
        foreach (var src in SourceCatalog.Basemaps)
        {
            var state = new LayerState { Source = src, Visible = first, Opacity = 1.0 };
            _map.Layers.Add(state);

            var item = new ComboBoxItem
            {
                Content = src.Name,
                Tag = state
            };
            ToolTipService.SetToolTip(
                item, string.IsNullOrEmpty(src.Notes) ? src.Attribution : src.Notes);

            BasemapPanel.Items.Add(item);
            first = false;
        }

        BasemapPanel.SelectionChanged += Basemap_SelectionChanged;
        if (BasemapPanel.Items.Count > 0) BasemapPanel.SelectedIndex = 0;

        foreach (var src in SourceCatalog.AreaOverlays)
        {
            // Public land is the reason the app exists, so enable it by default.
            AddOverlayToggle(OverlayPanel, src, on: src.Id == "blm-sma");
        }

        // Road layers join _map.Layers after the polygon overlays so their
        // centrelines draw on top of the land-status shading.
        foreach (var src in SourceCatalog.RoadOverlays)
            AddOverlayToggle(RoadPanel, src, on: false);
    }

    /// <summary>
    /// Adds a checkbox and opacity slider for one overlay, and registers its
    /// layer with the map. Shared by the land-status and road groups so both
    /// stack freely and behave identically.
    /// </summary>
    private void AddOverlayToggle(Panel host, TileSource src, bool on)
    {
        var state = new LayerState { Source = src, Visible = on, Opacity = src.DefaultOpacity };
        _map.Layers.Add(state);

        var cb = new CheckBox { Content = src.Name, IsChecked = on };
        ToolTipService.SetToolTip(
            cb, string.IsNullOrEmpty(src.Notes) ? src.Attribution : src.Notes);

        var slider = new Slider
        {
            Minimum = 0.15,
            Maximum = 1.0,
            StepFrequency = 0.05,
            Value = state.Opacity,
            IsEnabled = on,
            Margin = new Thickness(28, 0, 0, 2),
            IsThumbToolTipEnabled = false
        };
        ToolTipService.SetToolTip(slider, "Layer opacity");
        AutomationProperties.SetName(slider, $"{src.Name} opacity");

        cb.Checked += (_, _) =>
        {
            state.Visible = true;
            slider.IsEnabled = true;
            _map.Invalidate();
            UpdateEstimate();
        };
        cb.Unchecked += (_, _) =>
        {
            state.Visible = false;
            slider.IsEnabled = false;
            _map.Invalidate();
            UpdateEstimate();
        };

        slider.ValueChanged += (_, e) =>
        {
            state.Opacity = e.NewValue;
            _map.Invalidate();
        };

        host.Children.Add(cb);
        host.Children.Add(slider);
    }

    private void Basemap_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BasemapPanel.SelectedItem is not ComboBoxItem { Tag: LayerState selected }) return;

        foreach (var l in _map.Layers.Where(l => l.Source.Role == LayerRole.Basemap))
            l.Visible = ReferenceEquals(l, selected);

        _map.Invalidate();

        // The basemap is part of the download set, and not every basemap is
        // downloadable (OpenStreetMap and OpenTopoMap are viewing-only), so the
        // tile estimate and its exclusion notice go stale unless we recompute
        // here. Safe during construction: UpdateEstimate returns early until
        // the zoom boxes are populated and the map has been laid out.
        UpdateEstimate();
    }

    private void BuildZoomBoxes()
    {
        for (var z = 6; z <= 16; z++)
        {
            MinZoomBox.Items.Add(z);
            MaxZoomBox.Items.Add(z);
        }
        MinZoomBox.SelectedItem = 9;
        MaxZoomBox.SelectedItem = 14;
    }

    private List<TileSource> ActiveSources() =>
        _map.Layers.Where(l => l.Visible).Select(l => l.Source).ToList();

    /// <summary>
    /// The visible basemap when its tile policy forbids bulk caching, otherwise
    /// null. A skipped overlay only thins the map, but a skipped basemap leaves
    /// the region with nothing underneath — worth calling out separately.
    /// </summary>
    private TileSource? BlockedBasemap() =>
        ActiveSources().FirstOrDefault(src => src.Role == LayerRole.Basemap && !src.AllowBulkDownload);

    /// <summary>Names of the basemaps that may be cached, for the policy warnings.</summary>
    private static string DownloadableBasemapNames() =>
        string.Join(", ", SourceCatalog.Basemaps.Where(b => b.AllowBulkDownload).Select(b => b.Name));

    /// <summary>Shows or hides the banner warning that the chosen basemap cannot be cached.</summary>
    private void UpdateBasemapWarning()
    {
        if (BlockedBasemap() is not { } blocked)
        {
            BasemapWarning.IsOpen = false;
            return;
        }

        BasemapWarning.Message =
            $"{blocked.Name} is interactive viewing only, so no basemap tiles will be " +
            $"saved. Switch to {DownloadableBasemapNames()} to cache a map for offline use.";
        BasemapWarning.IsOpen = true;
    }

    private void UpdateEstimate()
    {
        if (MinZoomBox.SelectedItem is not int minZ || MaxZoomBox.SelectedItem is not int maxZ) return;
        if (_map.ActualWidth <= 0) return;

        UpdateBasemapWarning();

        var sources = ActiveSources();
        if (sources.Count == 0)
        {
            EstimateText.Text = "No layers selected.";
            EstimateWarning.IsOpen = false;
            return;
        }

        var (n, s, e, w) = _map.GetBounds();
        var tiles = RegionDownloader.EstimateTiles(n, s, e, w, minZ, maxZ, sources);

        var skipped = sources.Where(src => !src.AllowBulkDownload).ToList();
        var counted = sources.Count - skipped.Count;

        if (counted == 0)
        {
            EstimateText.Text = skipped.Count > 0
                ? $"{string.Join(", ", skipped.Select(src => src.Name))} is interactive viewing only " +
                  $"and cannot be downloaded. Downloadable basemaps: {DownloadableBasemapNames()}."
                : "No layers selected.";
            EstimateWarning.IsOpen = false;
            return;
        }

        // Public tile servers average roughly 25 KB per tile in practice.
        var mb = tiles * 25.0 / 1024.0;
        EstimateText.Text =
            $"≈ {tiles:N0} tiles  ·  roughly {mb:N0} MB  ·  {counted} layer(s)" +
            (skipped.Count > 0
                ? $"\n{string.Join(", ", skipped.Select(src => src.Name))} excluded — interactive viewing only."
                : "");

        EstimateWarning.IsOpen = tiles > 150_000;
    }

    private void ZoomRange_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (MinZoomBox.SelectedItem is int a && MaxZoomBox.SelectedItem is int b && a > b)
            MaxZoomBox.SelectedItem = a;
        UpdateEstimate();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => _map.ZoomInStep();

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => _map.ZoomOutStep();

    private void PaneToggle_Click(object sender, RoutedEventArgs e)
    {
        _paneOpen = !_paneOpen;

        // Collapsing the content as well as the column keeps the hidden controls
        // out of the tab order.
        SidePaneColumn.Width = _paneOpen ? _paneWidth : new GridLength(0);
        SidePaneScroll.Visibility = _paneOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Shows the settings page over the map. The map keeps running underneath,
    /// so GPS, recording and any download in flight are unaffected.
    /// </summary>
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        UpdateCacheText();
        SettingsPage.Visibility = Visibility.Visible;
    }

    private void SettingsBack_Click(object sender, RoutedEventArgs e)
    {
        SettingsPage.Visibility = Visibility.Collapsed;
        _map.Focus(FocusState.Programmatic);
    }

    private async void DownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (MinZoomBox.SelectedItem is not int minZ || MaxZoomBox.SelectedItem is not int maxZ) return;

        var sources = ActiveSources();
        if (RegionDownloader.Downloadable(sources).Any() is false)
        {
            await ShowMessageAsync(
                "TerraScout",
                sources.Count == 0
                    ? "Enable at least one layer first."
                    : "The selected layers are interactive viewing only and cannot be " +
                      $"downloaded.\n\nDownloadable basemaps: {DownloadableBasemapNames()}.");
            return;
        }

        // Overlays alone are useless off-grid: roads and land boundaries floating
        // over an empty background. Make the user opt in before spending the
        // download on a region that will have no map underneath it.
        if (BlockedBasemap() is { } blocked && !await ConfirmAsync(
                "Basemap will not be downloaded",
                $"{blocked.Name} is interactive viewing only, so its tiles will be skipped. " +
                "Offline you would see the overlays over an empty background.\n\n" +
                $"These basemaps can be downloaded: {DownloadableBasemapNames()}.\n\n" +
                "Switch basemaps first, or download the overlays only?",
                "Download overlays only"))
            return;

        var (n, s, east, west) = _map.GetBounds();
        var estimate = RegionDownloader.EstimateTiles(n, s, east, west, minZ, maxZ, sources);

        if (estimate > 40_000 && !await ConfirmAsync(
                "Large download",
                $"This will request about {estimate:N0} tiles and may take a long time.\n\n" +
                "Zoom in or lower the max zoom to reduce it.\n\nContinue?",
                "Download anyway"))
            return;

        _dlCts = new CancellationTokenSource();
        SetDownloadingUi(true);

        var progress = new Progress<DownloadProgress>(p =>
        {
            DlProgress.Maximum = Math.Max(p.Total, 1);
            DlProgress.Value = p.Done;
            var pct = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
            DlStatus.Text = $"{p.Done:N0} / {p.Total:N0}  ({pct:F0}%)  ·  {p.Current}" +
                            (p.Failed > 0 ? $"  ·  {p.Failed:N0} unavailable" : "");
        });

        try
        {
            await _downloader.RunAsync(n, s, east, west, minZ, maxZ, sources, progress, _dlCts.Token);
            DlStatus.Text = "Region cached. Enable Offline mode to verify.";
            _loader.DropMemoryCache();
            _map.Invalidate();
        }
        catch (OperationCanceledException)
        {
            DlStatus.Text = "Cancelled. Tiles already downloaded are kept.";
        }
        catch (Exception ex)
        {
            DlStatus.Text = $"Failed: {ex.Message}";
        }
        finally
        {
            SetDownloadingUi(false);
            UpdateCacheText();
            _dlCts?.Dispose();
            _dlCts = null;
        }
    }

    private void SetDownloadingUi(bool active)
    {
        DownloadBtn.IsEnabled = !active;
        CancelBtn.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        DlProgress.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => _dlCts?.Cancel();

    private async void GoBtn_Click(object sender, RoutedEventArgs e)
    {
        var parts = CoordBox.Text.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) &&
            lat is >= -85 and <= 85 && lon is >= -180 and <= 180)
        {
            _map.SetCenter(lat, lon);
            if (_map.Zoom < 11) _map.Zoom = 12;
        }
        else
        {
            await ShowMessageAsync("TerraScout", "Enter coordinates as: latitude, longitude");
        }
    }

    private void AddWaypoint(double lat, double lon)
    {
        var wp = new Waypoint
        {
            Name = $"Camp {_map.Waypoints.Count + 1}",
            Lat = lat,
            Lon = lon
        };
        _map.Waypoints.Add(wp);
        _store.Save(_map.Waypoints);
        RefreshWaypointList();
        _map.SetSelectedWaypoint(wp.Id);
        SyncListSelection(wp.Id);
        _map.Invalidate();
    }

    /// <summary>
    /// Rebuilds the waypoint list, keeping the current selection pointed at the
    /// same camp. The list holds plain strings, so any edit forces a full rebuild.
    /// </summary>
    private void RefreshWaypointList()
    {
        var selectedId = _map.SelectedWaypointId;

        _syncingSelection = true;
        try
        {
            WaypointList.Items.Clear();
            foreach (var wp in _map.Waypoints)
                WaypointList.Items.Add(wp.Display);

            WaypointList.SelectedIndex = selectedId is null
                ? -1
                : _map.Waypoints.FindIndex(w => w.Id == selectedId);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    /// <summary>Points the list at a waypoint without echoing back into the map.</summary>
    private void SyncListSelection(string? id)
    {
        _syncingSelection = true;
        try
        {
            WaypointList.SelectedIndex = id is null
                ? -1
                : _map.Waypoints.FindIndex(w => w.Id == id);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void WaypointList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;

        var i = WaypointList.SelectedIndex;
        if (i >= 0 && i < _map.Waypoints.Count)
        {
            var wp = _map.Waypoints[i];
            _map.SetSelectedWaypoint(wp.Id);

            // Following GPS would drag the view straight back off the camp.
            if (_map.FollowGps)
            {
                _map.SetFollowGps(false);
                SyncFollowUi(false);
            }

            _map.SetCenter(wp.Lat, wp.Lon);
        }
        else
        {
            _map.SetSelectedWaypoint(null);
        }
    }

    /// <summary>Persists a drag-move and refreshes the coordinates shown in the list.</summary>
    private void OnWaypointMoved(Waypoint wp)
    {
        _store.Save(_map.Waypoints);
        RefreshWaypointList();
    }

    private void WaypointList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var i = WaypointList.SelectedIndex;
        if (i < 0 || i >= _map.Waypoints.Count) return;
        var wp = _map.Waypoints[i];
        _map.SetCenter(wp.Lat, wp.Lon);
        if (_map.Zoom < 13) _map.Zoom = 14;
    }

    private async void EditWaypoint_Click(object sender, RoutedEventArgs e)
    {
        var i = WaypointList.SelectedIndex;
        if (i < 0 || i >= _map.Waypoints.Count)
        {
            await ShowMessageAsync("TerraScout", "Select a camp to edit.");
            return;
        }

        var wp = _map.Waypoints[i];

        var name = new TextBox { Header = "Name", Text = wp.Name, SelectionStart = wp.Name.Length };
        var notes = new TextBox
        {
            Header = "Notes",
            Text = wp.Notes,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 90
        };
        var lat = new TextBox { Header = "Latitude", Text = wp.Lat.ToString("F6", CultureInfo.InvariantCulture) };
        var lon = new TextBox { Header = "Longitude", Text = wp.Lon.ToString("F6", CultureInfo.InvariantCulture) };
        var error = new TextBlock
        {
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        var panel = new StackPanel { Spacing = 8, Width = 320 };
        panel.Children.Add(name);
        panel.Children.Add(notes);
        panel.Children.Add(lat);
        panel.Children.Add(lon);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            Title = "Edit camp",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        // Validation runs on the deferral so a bad value keeps the dialog open
        // with the user's text intact, rather than silently discarding the edit.
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var trimmed = name.Text.Trim();
            string? problem = null;

            if (trimmed.Length == 0)
                problem = "Name cannot be empty.";
            else if (!TryParseCoordinate(lat.Text, -90, 90, out var _))
                problem = "Latitude must be a number between -90 and 90.";
            else if (!TryParseCoordinate(lon.Text, -180, 180, out var _))
                problem = "Longitude must be a number between -180 and 180.";

            if (problem is null) return;

            error.Text = problem;
            error.Visibility = Visibility.Visible;
            args.Cancel = true;
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        TryParseCoordinate(lat.Text, -90, 90, out var newLat);
        TryParseCoordinate(lon.Text, -180, 180, out var newLon);

        var moved = Math.Abs(newLat - wp.Lat) > 1e-9 || Math.Abs(newLon - wp.Lon) > 1e-9;

        wp.Name = name.Text.Trim();
        wp.Notes = notes.Text.Trim();
        wp.Lat = newLat;
        wp.Lon = newLon;

        _store.Save(_map.Waypoints);
        RefreshWaypointList();

        // Typing coordinates can send a camp off-screen, so follow it there.
        if (moved) _map.SetCenter(newLat, newLon);
        else _map.Invalidate();
    }

    /// <summary>Parses a typed coordinate, rejecting anything outside the valid range.</summary>
    private static bool TryParseCoordinate(string text, double min, double max, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && value >= min && value <= max;

    private void DeleteWaypoint_Click(object sender, RoutedEventArgs e)
    {
        var i = WaypointList.SelectedIndex;
        if (i < 0 || i >= _map.Waypoints.Count) return;
        _map.Waypoints.RemoveAt(i);
        _map.SetSelectedWaypoint(null);
        _store.Save(_map.Waypoints);
        RefreshWaypointList();
        _map.Invalidate();
    }

    private async void ExportGpx_Click(object sender, RoutedEventArgs e)
    {
        if (_map.Waypoints.Count == 0)
        {
            await ShowMessageAsync("TerraScout", "No waypoints to export.");
            return;
        }

        var path = await PickGpxPathAsync("terrascout-camps");
        if (path is null) return;

        try
        {
            WaypointStore.ExportGpx(_map.Waypoints, path);
            await ShowMessageAsync("TerraScout", $"Exported {_map.Waypoints.Count} waypoint(s).");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("TerraScout", $"Export failed: {ex.Message}");
        }
    }

    /// <summary>Shows a GPX save dialog and returns the chosen path, or null if cancelled.</summary>
    private async Task<string?> PickGpxPathAsync(string suggestedName)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedName
        };
        picker.FileTypeChoices.Add("GPX file", new List<string> { ".gpx" });

        // An unpackaged window must be associated with the picker explicitly.
        WinRT.Interop.InitializeWithWindow.Initialize(
            picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

        return (await picker.PickSaveFileAsync())?.Path;
    }

    private void Offline_Toggled(object sender, RoutedEventArgs e)
    {
        _loader.OfflineMode = OfflineToggle.IsOn;
        _loader.DropMemoryCache();
        _map.Invalidate();
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(
                "Clear cache",
                "Delete all cached tiles? Offline maps will need to be downloaded again.",
                "Delete"))
            return;

        _cache.Clear();
        _loader.DropMemoryCache();
        _map.Invalidate();
        UpdateCacheText();
    }

    private void UpdateCacheText()
    {
        var bytes = _cache.GetSizeBytes();
        var mb = bytes / 1024.0 / 1024.0;
        CacheText.Text = mb >= 1024
            ? $"Cached: {mb / 1024:N2} GB\n{_cache.Root}"
            : $"Cached: {mb:N1} MB\n{_cache.Root}";
    }

    /// <summary>
    /// AppWindow sizes are physical pixels, so scale the intended layout size by
    /// the window's current DPI to get the same result on every display.
    /// </summary>
    private void ResizeToDip(int width, int height)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;
        AppWindow.Resize(new SizeInt32((int)(width * scale), (int)(height * scale)));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    // ---------- GPS ----------

    /// <summary>A selectable receiver: auto-detect, Windows location, or a fixed port.</summary>
    private sealed record GpsSourceOption(GpsSourceKind Kind, string? Port, string Label);

    /// <summary>Points appended before the track is mirrored to disk again.</summary>
    private const int TrackAutosaveInterval = 25;

    private int _pointsSinceSave;

    /// <summary>
    /// Rebuilds the receiver list from the serial ports present right now,
    /// preserving the current choice when the same port is still there.
    /// </summary>
    private void BuildGpsSources()
    {
        var previous = (GpsSourceBox.SelectedItem as ComboBoxItem)?.Tag as GpsSourceOption;

        GpsSourceBox.Items.Clear();
        Add(new GpsSourceOption(GpsSourceKind.AutoDetect, null, "Auto-detect"),
            "Probes every serial port for an NMEA receiver, then falls back to Windows location.");
        Add(new GpsSourceOption(GpsSourceKind.Windows, null, "Windows location service"),
            "Built-in GNSS, or Wi-Fi positioning when no GPS hardware is present.");

        foreach (var port in NmeaSerialProvider.AvailablePorts())
            Add(new GpsSourceOption(GpsSourceKind.Serial, port, $"USB GPS on {port}"),
                $"NMEA 0183 receiver on {port}. The baud rate is detected automatically.");

        var match = GpsSourceBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.Tag is GpsSourceOption o && previous is not null &&
                                 o.Kind == previous.Kind && o.Port == previous.Port);

        GpsSourceBox.SelectedItem = match ?? GpsSourceBox.Items.FirstOrDefault();

        void Add(GpsSourceOption option, string tip)
        {
            var item = new ComboBoxItem { Content = option.Label, Tag = option };
            ToolTipService.SetToolTip(item, tip);
            GpsSourceBox.Items.Add(item);
        }
    }

    private void GpsRefresh_Click(object sender, RoutedEventArgs e)
    {
        BuildGpsSources();
        var ports = NmeaSerialProvider.AvailablePorts();
        GpsPortsText.Text = ports.Length == 0
            ? "No serial ports found. Plug in the USB GPS receiver and rescan."
            : $"Serial ports: {string.Join(", ", ports)}";
    }

    private async void GpsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (GpsToggle.IsOn)
        {
            var option = (GpsSourceBox.SelectedItem as ComboBoxItem)?.Tag as GpsSourceOption
                         ?? new GpsSourceOption(GpsSourceKind.AutoDetect, null, "Auto-detect");

            GpsSourceBox.IsEnabled = false;
            GpsStatusText.Text = "Starting…";
            _gps.Start(option.Kind, option.Port);
        }
        else
        {
            GpsSourceBox.IsEnabled = true;
            await _gps.StopAsync();

            // The marker would otherwise sit at a position that is no longer
            // being updated and quietly go stale.
            _map.SetGpsFix(null);
            _map.SetFollowGps(false);
            SyncFollowUi(false);
            SetFixUi(false);
            GpsCoordText.Text = "No fix";
            GpsDetailText.Text = "";
        }
    }

    private void OnGpsFix(GpsFix fix)
    {
        _map.SetGpsFix(fix);
        SetFixUi(true);

        GpsCoordText.Text = fix.Coordinates;
        GpsDetailText.Text = DescribeFix(fix);

        if (!_track.Add(fix)) return;

        _map.Invalidate();
        UpdateTrackStats();

        if (++_pointsSinceSave < TrackAutosaveInterval) return;
        _pointsSinceSave = 0;
        _track.Save();

        // Rebuilding the list resets focus, so the per-row totals are only
        // refreshed on the same cadence as the autosave.
        RefreshTrackList();
    }

    private static string DescribeFix(GpsFix fix)
    {
        var quality = fix.Quality switch
        {
            FixQuality.Differential => "DGPS/SBAS",
            FixQuality.Fix3D => "3D fix",
            FixQuality.Fix2D => "2D fix",
            _ => "no fix",
        };

        var parts = new List<string>
        {
            quality,
            fix.Accuracy,
            fix.AltitudeFt,
            fix.SpeedMph,
        };

        if (fix.Satellites > 0) parts.Add($"{fix.Satellites} sats");
        parts.Add(fix.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"));

        return string.Join("  ·  ", parts);
    }

    /// <summary>Enables the commands that only make sense once a position exists.</summary>
    private void SetFixUi(bool hasFix)
    {
        FollowCheck.IsEnabled = hasFix;
        GoToFixBtn.IsEnabled = hasFix;
        MarkHereBtn.IsEnabled = hasFix;
        RecordBtn.IsEnabled = hasFix;
    }

    private void Follow_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingFollow) return;
        SetFollow(FollowCheck.IsChecked == true, syncUi: false);
    }

    /// <summary>
    /// Applies a follow request from either the checkbox or the map button.
    /// Starting to follow opens a fresh data set, so each outing is recorded
    /// and exported on its own rather than appended to the previous trip.
    /// </summary>
    private void SetFollow(bool follow, bool syncUi = true)
    {
        _map.SetFollowGps(follow);
        if (syncUi) SyncFollowUi(follow);
        if (follow) BeginDataset();
    }

    private void BeginDataset()
    {
        var dataset = _track.StartNew();
        _map.ActiveTrackId = dataset.Id;
        _pointsSinceSave = 0;
        _track.Save();

        RefreshTrackList(dataset.Id);
        UpdateTrackStats();
        _map.Invalidate();
    }

    /// <summary>
    /// Reflects follow state that the map changed on its own — a manual pan
    /// releases it — without echoing back into the map.
    /// </summary>
    private void SyncFollowUi(bool follow)
    {
        _syncingFollow = true;
        FollowCheck.IsChecked = follow;
        _syncingFollow = false;
    }

    private async void Locate_Click(object sender, RoutedEventArgs e)
    {
        if (!_gps.IsRunning)
        {
            GpsToggle.IsOn = true;
            return;
        }

        if (_gps.LastFix is null)
        {
            await ShowMessageAsync("TerraScout", "Waiting for the first GPS fix.");
            return;
        }

        var follow = !_map.FollowGps;
        SetFollow(follow);
        if (follow && _map.Zoom < 13) _map.Zoom = 14;
    }

    private void GoToFix_Click(object sender, RoutedEventArgs e)
    {
        if (_gps.LastFix is not { } fix) return;
        _map.SetCenter(fix.Lat, fix.Lon);
        if (_map.Zoom < 13) _map.Zoom = 14;
    }

    private void MarkHere_Click(object sender, RoutedEventArgs e)
    {
        if (_gps.LastFix is not { } fix) return;
        AddWaypoint(fix.Lat, fix.Lon);
    }

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        _track.IsRecording = RecordBtn.IsChecked == true;
        RecordBtnText.Text = _track.IsRecording ? "Recording — tap to stop" : "Record track";

        // Recording without following still needs somewhere to put the points.
        if (_track.IsRecording && _track.Active is null)
        {
            BeginDataset();
            return;
        }

        if (!_track.IsRecording) _track.Save();
        RefreshTrackList();
        UpdateTrackStats();
    }

    private void UpdateTrackStats() =>
        TrackStatsText.Text = _track.Active is { } active
            ? $"{active.DisplayName}  ·  {active.Summary()}"
            : "No data set yet. Turn on \u201CFollow my position\u201D to start one.";

    /// <summary>One row in the data set list. Public so XAML binding can read it.</summary>
    public sealed class TrackListItem
    {
        public TrackListItem(TrackDataset dataset, bool isActive)
        {
            Dataset = dataset;
            Title = isActive ? $"{dataset.DisplayName}  (active)" : dataset.DisplayName;
            Detail = dataset.Summary();
            IsVisible = dataset.Visible;
        }

        public TrackDataset Dataset { get; }
        public string Title { get; }
        public string Detail { get; }
        public bool IsVisible { get; }
    }

    /// <summary>Suppresses the per-row visibility handler while the list rebuilds.</summary>
    private bool _syncingTrackList;

    /// <summary>
    /// Rebuilds the data set list, keeping the selection pointed at the same
    /// data set. Rows are snapshots, so any change forces a full rebuild.
    /// </summary>
    private void RefreshTrackList(string? selectId = null)
    {
        var keepId = selectId ?? SelectedDataset()?.Id;

        _syncingTrackList = true;
        try
        {
            TrackList.Items.Clear();
            foreach (var dataset in _track.Datasets)
                TrackList.Items.Add(new TrackListItem(dataset, ReferenceEquals(dataset, _track.Active)));

            TrackList.SelectedIndex = keepId is null ? -1 : IndexOfDataset(keepId);
        }
        finally
        {
            _syncingTrackList = false;
        }
    }

    /// <summary>Shows or hides one data set's trail without discarding its points.</summary>
    private void TrackVisible_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingTrackList) return;
        if (sender is not CheckBox box) return;
        if (box.DataContext is not TrackListItem item) return;

        var visible = box.IsChecked == true;
        if (item.Dataset.Visible == visible) return;

        item.Dataset.Visible = visible;
        _track.Save();
        _map.Invalidate();
    }

    private int IndexOfDataset(string id)
    {
        for (var i = 0; i < _track.Datasets.Count; i++)
            if (_track.Datasets[i].Id == id) return i;
        return -1;
    }

    private TrackDataset? SelectedDataset() =>
        (TrackList.SelectedItem as TrackListItem)?.Dataset;

    private void TrackList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (SelectedDataset() is not { Points.Count: > 0 } dataset) return;

        // Following GPS would drag the view straight back off the older track.
        if (_map.FollowGps)
        {
            _map.SetFollowGps(false);
            SyncFollowUi(false);
        }

        var start = dataset.Points[0];
        _map.SetCenter(start.Lat, start.Lon);
        if (_map.Zoom < 13) _map.Zoom = 14;
    }

    private async void RenameTrack_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDataset() is not { } dataset)
        {
            await ShowMessageAsync("TerraScout", "Select a data set to rename.");
            return;
        }

        var current = dataset.DisplayName;
        var input = new TextBox { Header = "Name", Text = current, SelectionStart = current.Length };

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "Rename data set",
            Content = input,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var name = input.Text.Trim();
        dataset.Name = name == TrackDataset.DefaultName(dataset.StartedUtc) ? "" : name;

        _track.Save();
        RefreshTrackList(dataset.Id);
        UpdateTrackStats();
    }

    private async void ExportTrack_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDataset() is not { } dataset)
        {
            await ShowMessageAsync("TerraScout", "Select a data set to export.");
            return;
        }

        if (dataset.Points.Count < 2)
        {
            await ShowMessageAsync("TerraScout", "This data set needs at least two points.");
            return;
        }

        var path = await PickGpxPathAsync(SafeFileName(dataset.DisplayName));
        if (path is null) return;

        try
        {
            dataset.ExportGpx(path);
            await ShowMessageAsync("TerraScout", $"Exported {dataset.Points.Count:N0} track points.");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("TerraScout", $"Export failed: {ex.Message}");
        }
    }

    /// <summary>Strips characters the save picker rejects in a suggested name.</summary>
    private static string SafeFileName(string name)
    {
        var cleaned = new string(name
            .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)
            .ToArray())
            .Trim();

        return cleaned.Length == 0 ? "terrascout-track" : cleaned;
    }

    private async void DeleteTrack_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDataset() is not { } dataset)
        {
            await ShowMessageAsync("TerraScout", "Select a data set to delete.");
            return;
        }

        if (!await ConfirmAsync(
                "Delete data set",
                $"Discard \u201C{dataset.DisplayName}\u201D and its {dataset.Points.Count:N0} points? " +
                "Export first if you want to keep them.",
                "Delete"))
            return;

        var wasActive = ReferenceEquals(dataset, _track.Active);
        _track.Remove(dataset);

        if (wasActive)
        {
            _map.ActiveTrackId = null;
            _pointsSinceSave = 0;
        }

        RefreshTrackList();
        UpdateTrackStats();
        _map.Invalidate();
    }

    // ---------- Dialogs ----------

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog        {
            XamlRoot = RootGrid.XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
    }

    private async Task<bool> ConfirmAsync(string title, string message, string confirmText)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = confirmText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}

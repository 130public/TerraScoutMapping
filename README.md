# TerraScout

Offline public-land and dispersed-camping mapper for Windows. A focused
replacement for the one onX workflow that has no good desktop story: browsing
BLM/USFS land boundaries and motor-vehicle routes on a big screen, fully offline.

Runs natively on **x64 and ARM64** (Surface Pro included). Built on **WinUI 3 /
Windows App SDK**, with the map surface drawn through **Win2D**, so the same
managed source builds and behaves identically on both architectures.

## Why not QGIS

QGIS is the general-purpose answer and requires a 1 GB geodatabase download plus
manual layer styling. TerraScout targets the specific task: it pulls the same
authoritative federal data as pre-rendered tiles, styles it correctly out of the
box, and caches it for offline use in one click.

## Data sources

All endpoints are public, free, and require no account or API key.

| Layer | Source | Notes |
|---|---|---|
| USGS Topo | The National Map | Digital 7.5' quad; section lines and jeep tracks |
| USGS Imagery | The National Map | Federal aerial imagery |
| Esri World Imagery | ArcGIS Online | Highest zoom (19) |
| Esri World Street Map | ArcGIS Online | Road-map rendering, cacheable offline |
| Esri World Topo Map | ArcGIS Online | Topographic rendering, cacheable offline |
| OpenStreetMap | OpenStreetMap | Standard road map; **interactive viewing only** |
| OpenTopoMap | OpenTopoMap | Contour-heavy topo; **interactive viewing only** |
| Public Land (BLM SMA) | BLM `gis.blm.gov` | Surface management agency; private land omitted |
| BLM Land Only | BLM `gis.blm.gov` | BLM parcels in isolation |
| USFS MVUM | USFS EDW | Designated motor-vehicle roads and trails |
| USFS All System Roads | USFS EDW | **Every** NFS road, including gated/closed logging spurs |
| WA DNR Forest Roads | WA DNR `gis.dnr.wa.gov` | State trust land logging roads, labelled by road number; Washington only |
| OR/WA Logging Roads (BLM) | BLM Oregon State Office `gis.blm.gov/orarcgis` | 1.8M BLM, county and private timberland roads incl. the O&C checkerboard; Oregon/Washington only |
| USGS Roads & 4WD Tracks | USGS National Map `carto.nationalmap.gov` | Nationwide local roads, 4WD tracks and closed roads; best choice for CA and AZ |
| BLM Public Motorized Routes | BLM `gis.blm.gov` | BLM routes designated open to motor vehicles; strongest in AZ and the desert Southwest |
| BLM NLCS | BLM `gis.blm.gov` | Wilderness/monuments where rules are stricter |

The BLM SMA layer is the same authoritative dataset commercial apps license.

### Road layers

Road layers are grouped under their own **Roads** heading, separate from the
land-status polygons, but they stack freely like any other overlay. Coverage is
agency-specific and patchy — no single source covers a whole trip — so a route
that crosses from national forest onto state trust land usually needs two of
them on at once. Lower the opacity on whichever should sit underneath:

- **USFS MVUM** answers *may I legally drive this?* It shows only routes
  designated open to motor vehicles. Coverage is per-forest and genuinely
  patchy — Coconino renders densely while Mt Baker-Snoqualmie publishes almost
  nothing — so a blank MVUM does not mean there are no roads.
- **USFS All System Roads** answers *what roads physically exist?* It includes
  maintenance-level 1 and decommissioned roads, with a separate sublayer for
  roads closed to motorized use that appears at zoom 12 and draws in hatched
  symbology. Being on this layer is **not** permission to drive it; cross-check
  the MVUM.
- **WA DNR Forest Roads** covers Washington state trust land, which neither
  federal layer touches. Most timber ground outside the national forests falls
  here, and the road-number labels are what the gate signs actually match.
- **OR/WA Logging Roads (BLM)** is the densest layer available for Oregon,
  drawn from the BLM Oregon State Office publication road network and coloured
  by owner. It is the only layer that fills in the O&C checkerboard, where half
  the sections are BLM timberland and half are private, and it reaches into
  Washington too. It is hidden above 1:300,000, so nothing draws below zoom 11.
- **USGS Roads & 4WD Tracks** is the fallback for California and Arizona.
  Neither state publishes a forestry road service the app can consume, so this
  nationwide National Map layer — local roads, 4WD tracks and closed roads — is
  the best available substitute.
- **BLM Public Motorized Routes** covers BLM-designated motorized routes
  nationally. Useful in Arizona and the desert Southwest; nearly empty in
  western Oregon, where the BLM OR/WA layer applies instead.

### Coverage gaps

Private timber roads (Weyerhaeuser, Sierra Pacific, Hancock) are not published
in any public GIS service, so no layer can show them. Those lands are
permit-access and have to be checked against each company's own map.

Two datasets that would otherwise fit are published only as hosted ArcGIS
**FeatureServers**, which expose `query` but no raster `export`, so the tile
pipeline cannot consume them:

- CAL FIRE Forest Practice roads (~480k features) — the real California
  logging-road network on private and state timberland.
- Oregon Dept. of Forestry `Transportation_Road` — state forest roads for
  Tillamook, Clatsop and Santiam.

Rendering either one needs a GeoJSON query path and client-side drawing rather
than a tile source. In Oregon the loss is small, because the BLM OR/WA layer
already draws a dense network over the state forests. Arizona has no state
forestry road service at all — the AZGeo `DFFM` and `ADOT` folders are empty —
and in practice its forest roads are all USFS anyway.

Road layers default to full opacity rather than the 0.55 used for the polygon
overlays — government line symbology is thin and pale, and washing it out makes
it unreadable over a topo basemap.

### Bulk-download policy

Sources carry an `AllowBulkDownload` flag and the region downloader honours it.
OpenStreetMap and OpenTopoMap both render live but are excluded from region
downloads, and the estimate line says so. The OSM Foundation tile usage policy
forbids scraping and prefetch features outright, and OpenTopoMap is a small
volunteer service — so neither is ever bulk-fetched, no matter what zoom range
is selected. Esri World Street Map covers the same road-map need and *is*
cacheable, so use it for the layer you actually intend to take offline.

Because the basemap is part of the download set, choosing one of those two means
a region would be cached with **no map under the overlays** — roads and land
boundaries floating over an empty background, which you would not discover until
you were already off-grid. Two things guard against that:

- A warning banner appears in the **Offline download** panel as soon as a
  viewing-only basemap is selected, naming the basemaps that can be cached.
- Pressing **Download this region** asks for confirmation first, and the only
  way past it is the explicit *Download overlays only* button.

Note for maintainers: `tile.openstreetmap.org` blocklists the word `offline`
in the `User-Agent` header. A blocked request still returns HTTP 200, but the
body is a small "Access blocked" PNG rather than the real tile, so the failure
renders as a map full of warning graphics instead of surfacing as an error.
`TileLoader`'s UA string is deliberately worded to avoid that word.

## Features

- Pan/zoom slippy map with ancestor-tile fallback, so the view stays readable
  while tiles load and when offline
- Full touch support: one-finger pan with inertia, anchored pinch-to-zoom,
  double-tap to zoom in, and 48 px on-screen zoom buttons for one-handed use
- Basemap selection, a single-select road layer picker, and independently
  toggled land-status overlays with opacity sliders
- Road coverage for Forest Service system roads (including gated logging
  spurs), Washington DNR state-land logging roads, BLM Oregon/Washington
  timberland roads, and nationwide USGS 4WD tracks
- Collapsible side panel so the map can use the full screen, with hardware setup
  and housekeeping moved to a separate settings page
- **Offline region download**: caches every tile in the current view across a
  zoom range, with live progress, cancel, and a pre-flight size estimate
- Offline mode that renders exclusively from the disk cache
- Camp waypoints via right-click or touch press-and-hold, persisted to JSON,
  exportable as GPX
- **Waypoint editing**: rename a camp, retype its coordinates, or select it and
  drag the marker on the map to reposition it
- **Live GPS**: your position on the map from either a built-in GNSS chip or a
  USB receiver, with follow mode, breadcrumb track recording, and GPX export
- **Track data sets**: every outing is recorded separately, and each one can be
  named, exported as GPX, or deleted on its own
- Scale bar in both metric and imperial
- **Copy coordinates**: click or tap the coordinate readout in the bottom-right
  corner to put it on the clipboard, ready to paste into any map app

## Layout

The side panel holds only what you either judge against the map or reach for
while moving: your position and the follow toggle, track recording and the data
set list, camp waypoints, the basemap/roads/public-land layers, a coordinate
jump box, and the region download button. The download stays here because the
region it caches is whatever the map is showing.

Everything else is behind the gear in the title bar: the GPS receiver choice and
serial port rescan, the download zoom range, and offline mode with the tile cache
size and its clear button. None of those are decided by looking at the map, and
none belong in reach on a washboard road.

## Copying coordinates

The readout in the bottom-right corner shows the coordinate under the pointer,
or the map centre when the pointer is elsewhere. Click it — or tap it on a
touchscreen, or press <kbd>Ctrl</kbd>+<kbd>C</kbd> with the map focused — and
the coordinate goes to the clipboard. It briefly reads **Copied** to confirm,
or **Copy failed** in red if another process was holding the clipboard open.

The copied text is bare decimal degrees with five decimal places, for example:

```
44.42760, -110.58848
```

That is the one format every major map app parses straight from its search box
— Google Maps, Apple Maps, Bing, OpenStreetMap, CalTopo and Gaia all accept it
unchanged. The label and zoom level are deliberately left out for that reason,
and the number is always formatted with a `.` decimal separator regardless of
system locale, since a comma-decimal locale would emit `44,42760, -110,58848`
and no map app can read that.

Five decimals is roughly 1 m of precision and matches what the readout displays,
so what you paste is exactly what you saw.

## Camp waypoints

Right-click the map — or press and hold on a touchscreen — to drop a camp
marker. Markers persist to `%LOCALAPPDATA%\TerraScout\waypoints.json` and can be
exported as GPX for a handheld GPS or phone app.

To change one, select it either in the list or by clicking its marker. The
selected camp draws a ring around it. From there:

- **Edit** opens a dialog for the name, notes, and exact coordinates. Typing
  coordinates is the precise option, and the only one that works without a
  pointing device.
- **Dragging the ringed marker** moves the camp to wherever you drop it.

Only the *selected* marker can be dragged. Clicking an unselected marker just
selects it, so panning across a map dense with camps can never scoop one up by
accident. Press and hold on a marker selects it rather than stacking a second
camp on top — which is also how you arm a drag using touch alone.

Double-tapping a row in the list still jumps the map to that camp.

## GPS

TerraScout reads your position from either of two sources, chosen under **GPS
receiver** on the settings page.

**Windows location** uses the built-in `Geolocator`, which covers a tablet's
internal GNSS chip and falls back to Wi-Fi positioning indoors. Because the app
ships unpackaged, it is not covered by the Microsoft Store app privacy setting —
enable *Settings → Privacy & security → Location → **Let desktop apps access your
location***, or the provider will report access denied and stop.

**A USB receiver** — the common "G-mouse" pucks built on u-blox, and anything
else speaking NMEA 0183 — enumerates as a virtual COM port. Pick the port from
the dropdown, or leave the source on **Auto-detect** and TerraScout will probe
every port at 9600, 4800, 38400, 115200, 57600 and 19200 baud and take the first
one emitting a checksum-valid sentence. Detection does not wait for a satellite
lock, so a receiver still cold-starting indoors is found. `DTR` and `RTS` are
asserted on open because several receivers keep their transmitter powered down
until the host raises those lines.

Either way the map draws a position puck, an accuracy circle, and a heading cone
once you are moving. **Follow my position** keeps the puck centered and releases
automatically the moment you pan by hand. When the fix goes off-screen an arrow
on the edge points back to it.

**Track recording** drops a breadcrumb every 6 m of movement, forces a point
every 30 s while stationary, and discards any fix worse than 100 m accuracy so
Wi-Fi positions never corrupt a real track.

Points go into a **data set**, and a new one is started every time you turn on
**Follow my position** — so a weekend of separate outings does not collapse into
one continuous line. Data sets are listed under the record button with their
point count, distance and duration; the one being recorded draws brighter on the
map than the rest. Each row has a checkbox that shows or hides that trail on
the map, and each data set can be renamed, exported, or deleted individually.
Double-clicking one jumps the map to where it started.

All data sets autosave to `%LOCALAPPDATA%\TerraScout\tracks.json` (a track file
from an earlier version is imported on first run). Export writes a GPX 1.1
`<trk>` with elevation, UTC timestamps and satellite counts — importable into
BaseCamp, Gaia or onX.

Serial support comes from the `System.IO.Ports` package. It is not part of the
.NET 8 shared framework and has to be referenced explicitly.

## Build

Requires the .NET 8 SDK. WinUI 3 needs an explicit runtime identifier:

```powershell
dotnet build -c Release -r win-arm64
```

Self-contained builds (no .NET runtime or Windows App SDK runtime needed on the
target):

```powershell
dotnet publish -c Release -r win-arm64 --self-contained true -o dist\win-arm64
dotnet publish -c Release -r win-x64   --self-contained true -o dist\win-x64
```

The default deployment is unpackaged (a plain `TerraScout.exe`) and carries the
Windows App SDK runtime alongside it, so no separate runtime install is needed.
Framework-dependent builds are smaller but require the matching-architecture
.NET 8 Desktop Runtime — note that an ARM64 machine does *not* include the x64
runtime by default. See [MSIX package](#msix-package) for the installable form.

`EnableMsixTooling` must stay `true` in `TerraScout.csproj`. It gates the targets
that emit the app's own `TerraScout.pri` into the publish output. With it `false`
the build and the `bin\` output are fine, but `dotnet publish` silently omits
that file and the published `TerraScout.exe` dies at startup inside
`Microsoft.UI.Xaml.dll` with `0xC000027B` (stowed exception, `E_FAIL`) and no
managed stack trace.

Stop any running `TerraScout.exe` before building or publishing — a live process
holds a lock on the output and fails the copy with an opaque `MSB3027` error that
does not mention the running app.

### MSIX package

`Tools\New-MsixPackage.ps1` produces an installable, signed MSIX in `dist\msix`.
Windows refuses to install an unsigned package, so create a development
certificate first. This is a one-time setup:

```powershell
pwsh -NoProfile -File Tools\New-SigningCert.ps1
```

It prints a thumbprint and writes a `.cer` to `%USERPROFILE%\.terrascout`. Trust
it once from an **elevated** prompt — a self-signed certificate is not trusted
until it is in the machine's `TrustedPeople` store, and installing without this
fails with `0x80073CF0` / `0x800B0109`:

```powershell
Import-Certificate -FilePath $HOME\.terrascout\TerraScoutDev.cer `
    -CertStoreLocation Cert:\LocalMachine\TrustedPeople
```

Then build, and install:

```powershell
pwsh -NoProfile -File Tools\New-MsixPackage.ps1 -CertThumbprint <thumbprint>
Add-AppxPackage -Path dist\msix\TerraScout-1.0.0.0-arm64.msix
```

Pass `-Rid win-x64` for the Intel build and `-Version` to stamp a different
package version — Windows only treats a package as an upgrade when the version
increases. `-SkipPublish` repacks the existing payload without rebuilding.

Notes on how it is put together:

- There is no Visual Studio on the build machines, so the MSBuild appx targets
  are unavailable. The script drives `makeappx.exe` and `signtool.exe` from the
  Windows SDK over a normal `dotnet publish` payload instead.
- `Package.appxmanifest` is the checked-in template. The script stamps `Version`
  and `ProcessorArchitecture` into a copy and writes it to the staging folder as
  `AppxManifest.xml`.
- `<Identity Name>` must stay `TerraScout`. The build's `TerraScout.pri` is
  renamed to `resources.pri` for the package, and its root resource map is named
  after the assembly; a mismatch breaks `ms-appx:///` lookups at startup.
  Re-indexing the payload with `makepri new` instead of renaming fails with
  `PRI175` / `PRI277`, because the folder and PRI indexers both find files such
  as `Microsoft.UI.Xaml\Assets\NoiseAsset_256X256_PNG.png`.
- `Publisher` in the manifest must match the signing certificate's subject
  exactly (`CN=TerraScout Dev` by default). Change both together to use a real
  code signing certificate.
- The tile and splash images in `Assets\Package` are generated from the same
  glyph as the app icon — see [App icon](#app-icon) — by
  `Tools\New-PackageAssets.ps1`.
- Never commit a `.pfx` or `.cer`; `.gitignore` already excludes both, along
  with `*.msix` and `dist\`.

**Where settings go when packaged.** Windows redirects a packaged app's writes
to `%LOCALAPPDATA%`, so `tracks.json`, `waypoints.json` and the tile cache move
from `%LOCALAPPDATA%\TerraScout` to
`%LOCALAPPDATA%\Packages\TerraScout_<hash>\LocalCache\Local\TerraScout`. The
unpackaged build does not see data saved by the packaged one, and uninstalling
the package deletes it.

### App icon

`Assets\TerraScout.ico` is generated, not hand-drawn. It renders the same Segoe
Fluent Icons glyph the title bar draws (`U+E826`, a folded map with a download
badge) in the app accent `#FF6B35`. To regenerate it — after changing the title
bar glyph or the accent colour — run from the repo root:

```powershell
pwsh -NoProfile -File Tools\New-AppIcon.ps1
```

Keep the glyph in `Tools\New-AppIcon.ps1` in sync with the `FontIcon` in
`MainWindow.xaml`, otherwise the taskbar and the title bar drift apart.

Two separate mechanisms are needed, and both are load-bearing:

- `<ApplicationIcon>` in `TerraScout.csproj` embeds the icon in the exe's Win32
  resources. This is what Explorer shows for the file itself.
- `AppWindow.SetIcon` in `App.xaml.cs` sets it on the live window. An unpackaged
  WinUI window does **not** inherit the binary's icon — without this call
  `WM_GETICON` and `GCLP_HICON` both return null and the taskbar button and
  Alt+Tab fall back to a generic icon.

## Tests

The camera and projection math lives in `Models\MapCamera.cs`, and the GPS
parsing and track logic in `Services\NmeaParser.cs`, `Models\TrackLog.cs` and
`Models\TrackDataset.cs`.
All are deliberately free of any WinUI, Win2D, or `Windows.Foundation` reference
so they can be exercised without a XAML tree, a dispatcher, or a render device.

The harness is a sibling project at `..\TerraScout.Tests` — a plain `net8.0`
console app that link-references those files plus `Models\Mercator.cs` and
`Models\GpsFix.cs`:

```powershell
cd ..\TerraScout.Tests
dotnet run -c Release
```

It exits 0 on pass and 1 on failure, so it drops into CI unchanged. The 89 checks
cover anchor invariance and accumulated zoom drift, pinch scale-factor composition,
zoom clamping and step snapping, pan reversibility and the latitude clamp at both
poles, bounds ordering and narrowing (which backs the download estimate), guards
against degenerate scale factors and viewport sizes, great-circle distance, NMEA
checksum validation and sentence parsing across GGA/RMC/GSA/GSV/VTG, hemisphere
signs and no-fix states, the track log's movement thresholds, and GPX output
parsed back as real GPX 1.1.

The serial transport and the Windows location provider are not covered — they
need real hardware and a live permission prompt. Validate the USB path against
an actual receiver before relying on it in the field.

It lives outside this directory on purpose: an SDK-style project globs `**/*.cs`
beneath its own folder, so a nested test project would be swept into
`TerraScout.csproj`'s compile items and break the app build.

## Field use

1. While on wifi, navigate to your area and enable the layers you want.
2. Set the zoom range (9–14 is a good balance) and click **Download this region**.
3. Turn on **Offline mode** to confirm the area renders with no network.
4. Cached tiles live in `%LOCALAPPDATA%\TerraScout\tiles` and persist across runs.

Budget roughly 25 KB per tile; the estimate line shows the projected total
before you start.

## Camping rules worth knowing

BLM is generally 14 days in a 28-day period. Most USFS districts require
dispersed camping within 150 ft of a designated MVUM route — enable the MVUM
overlay together with BLM SMA to see both constraints at once. Always confirm
local rules with the managing field office.

## Attribution

Map data © USGS, Bureau of Land Management, USDA Forest Service, Esri,
OpenTopoMap and OpenStreetMap contributors (CC-BY-SA).

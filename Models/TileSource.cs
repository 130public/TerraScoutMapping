namespace TerraScout.Models;

public enum SourceKind
{
    /// <summary>Standard slippy-map tile URL with {z}/{x}/{y} placeholders.</summary>
    Xyz,
    /// <summary>ArcGIS dynamic MapServer export, tiled client-side via bbox.</summary>
    ArcGisExport
}

public enum LayerRole
{
    Basemap,
    Overlay
}

public sealed class TileSource
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string UrlTemplate { get; init; }
    public LayerRole Role { get; init; } = LayerRole.Overlay;
    public SourceKind Kind { get; init; } = SourceKind.Xyz;
    public int MinZoom { get; init; } = 0;
    public int MaxZoom { get; init; } = 19;
    public string Attribution { get; init; } = "";
    public string Notes { get; init; } = "";

    /// <summary>
    /// Starting opacity for an overlay. Polygon layers are washed out so the
    /// terrain stays readable underneath, but line work like road networks is
    /// already thin and drawn in pale government symbology, so it defaults to
    /// fully opaque or it disappears against a topo basemap.
    /// </summary>
    public double DefaultOpacity { get; init; } = 0.55;

    /// <summary>
    /// True for road and route networks. They all answer the same question —
    /// "what can I drive here?" — so the UI groups them together, separately
    /// from the land-status polygons. Coverage is patchy and agency-specific,
    /// so they stack freely: no single source covers a whole trip.
    /// </summary>
    public bool IsRoadLayer { get; init; }

    /// <summary>
    /// False for providers whose usage policy forbids prefetching or scraping.
    /// Such a source still renders live, but is skipped by the region downloader.
    /// </summary>
    public bool AllowBulkDownload { get; init; } = true;

    public string BuildUrl(int z, int x, int y)
    {
        if (Kind == SourceKind.ArcGisExport)
        {
            var (minX, minY, maxX, maxY) = Mercator.TileBounds3857(z, x, y);
            return UrlTemplate
                .Replace("{bbox}", string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "{0},{1},{2},{3}", minX, minY, maxX, maxY));
        }

        return UrlTemplate
            .Replace("{z}", z.ToString())
            .Replace("{x}", x.ToString())
            .Replace("{y}", y.ToString());
    }
}

/// <summary>
/// Verified public-land and topographic sources. Every endpoint here was
/// confirmed live; ArcGIS cached services use {z}/{y}/{x} ordering, which is
/// deliberately different from the OSM-style {z}/{x}/{y}.
/// </summary>
public static class SourceCatalog
{
    public static IReadOnlyList<TileSource> All { get; } = new List<TileSource>
    {
        new()
        {
            Id = "usgs-topo",
            Name = "USGS Topo",
            Role = LayerRole.Basemap,
            UrlTemplate = "https://basemap.nationalmap.gov/arcgis/rest/services/USGSTopo/MapServer/tile/{z}/{y}/{x}",
            MaxZoom = 16,
            Attribution = "USGS The National Map",
            Notes = "Digital 7.5-minute quad. Shows section lines and jeep tracks."
        },
        new()
        {
            Id = "usgs-imagery",
            Name = "USGS Imagery",
            Role = LayerRole.Basemap,
            UrlTemplate = "https://basemap.nationalmap.gov/arcgis/rest/services/USGSImageryOnly/MapServer/tile/{z}/{y}/{x}",
            MaxZoom = 16,
            Attribution = "USGS The National Map"
        },
        new()
        {
            Id = "esri-imagery",
            Name = "Esri World Imagery",
            Role = LayerRole.Basemap,
            UrlTemplate = "https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}",
            MaxZoom = 19,
            Attribution = "Esri, Maxar, Earthstar Geographics"
        },
        new()
        {
            Id = "esri-street",
            Name = "Esri World Street Map",
            Role = LayerRole.Basemap,
            UrlTemplate = "https://server.arcgisonline.com/ArcGIS/rest/services/World_Street_Map/MapServer/tile/{z}/{y}/{x}",
            MaxZoom = 19,
            Attribution = "Esri, HERE, Garmin, OpenStreetMap contributors",
            Notes = "Road-map rendering that is cacheable for offline use."
        },
        new()
        {
            Id = "esri-topo",
            Name = "Esri World Topo Map",
            Role = LayerRole.Basemap,
            UrlTemplate = "https://server.arcgisonline.com/ArcGIS/rest/services/World_Topo_Map/MapServer/tile/{z}/{y}/{x}",
            MaxZoom = 19,
            Attribution = "Esri, HERE, Garmin, USGS, OpenStreetMap contributors",
            Notes = "Topographic rendering that is cacheable for offline use."
        },
        new()
        {
            Id = "osm",
            Name = "OpenStreetMap",
            Role = LayerRole.Basemap,
            UrlTemplate = "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
            MaxZoom = 19,
            AllowBulkDownload = false,
            Attribution = "© OpenStreetMap contributors (ODbL)",
            Notes = "Interactive viewing only. The OSM Foundation tile policy " +
                    "forbids bulk downloading and prefetching, so it is excluded " +
                    "from region downloads. Use Esri World Street Map for a " +
                    "cacheable road map."
        },
        new()
        {
            Id = "opentopomap",
            Name = "OpenTopoMap",
            Role = LayerRole.Basemap,
            UrlTemplate = "https://tile.opentopomap.org/{z}/{x}/{y}.png",
            MaxZoom = 17,
            AllowBulkDownload = false,
            Attribution = "OpenTopoMap (CC-BY-SA), OpenStreetMap contributors",
            Notes = "Interactive viewing only. A small volunteer server, so it is " +
                    "excluded from region downloads. Note the {z}/{x}/{y} order, " +
                    "unlike the ArcGIS sources."
        },
        new()
        {
            Id = "blm-sma",
            Name = "Public Land (BLM SMA)",
            Role = LayerRole.Overlay,
            UrlTemplate = "https://gis.blm.gov/arcgis/rest/services/lands/BLM_Natl_SMA_Cached_without_PriUnk/MapServer/tile/{z}/{y}/{x}",
            MaxZoom = 16,
            Attribution = "Bureau of Land Management",
            Notes = "Authoritative surface-management agency boundaries. Private land omitted, which is what keeps the map readable."
        },
        new()
        {
            Id = "blm-only",
            Name = "BLM Land Only",
            Role = LayerRole.Overlay,
            UrlTemplate = "https://gis.blm.gov/arcgis/rest/services/lands/BLM_Natl_SMA_Cached_BLM_Only/MapServer/tile/{z}/{y}/{x}",
            MaxZoom = 16,
            Attribution = "Bureau of Land Management",
            Notes = "BLM parcels in isolation. Best single layer for dispersed camping."
        },
        new()
        {
            Id = "usfs-mvum",
            Name = "USFS MVUM Roads & Trails",
            Role = LayerRole.Overlay,
            IsRoadLayer = true,
            Kind = SourceKind.ArcGisExport,
            UrlTemplate = "https://apps.fs.usda.gov/arcx/rest/services/EDW/EDW_MVUM_01/MapServer/export" +
                          "?bbox={bbox}&bboxSR=3857&imageSR=3857&size=256,256&format=png32" +
                          "&transparent=true&layers=show:1,2&f=image",
            MinZoom = 9,
            MaxZoom = 16,
            Attribution = "USDA Forest Service EDW",
            Notes = "Designated motor-vehicle routes. Most districts require dispersed camping within 150 ft of one."
        },
        new()
        {
            Id = "usfs-roads",
            Name = "USFS All System Roads",
            Role = LayerRole.Overlay,
            IsRoadLayer = true,
            Kind = SourceKind.ArcGisExport,
            DefaultOpacity = 1.0,
            UrlTemplate = "https://apps.fs.usda.gov/arcx/rest/services/EDW/EDW_RoadBasic_01/MapServer/export" +
                          "?bbox={bbox}&bboxSR=3857&imageSR=3857&size=256,256&format=png32" +
                          "&transparent=true&layers=show:0,1&f=image",
            MinZoom = 11,
            MaxZoom = 16,
            Attribution = "USDA Forest Service EDW",
            Notes = "Every National Forest System road, including gated and " +
                    "decommissioned logging spurs that the MVUM omits. Roads " +
                    "closed to motorized use appear from zoom 12 in hatched " +
                    "symbology — present on the map does not mean legal to drive."
        },
        new()
        {
            Id = "wadnr-roads",
            Name = "WA DNR Forest Roads",
            Role = LayerRole.Overlay,
            IsRoadLayer = true,
            Kind = SourceKind.ArcGisExport,
            DefaultOpacity = 1.0,
            UrlTemplate = "https://gis.dnr.wa.gov/site3/rest/services/Public_Transportation/" +
                          "WADNR_PUBLIC_ENG_Roads/MapServer/export" +
                          "?bbox={bbox}&bboxSR=3857&imageSR=3857&size=256,256&format=png32" +
                          "&transparent=true&layers=show:2,5,7&f=image",
            MinZoom = 12,
            MaxZoom = 16,
            Attribution = "Washington State Department of Natural Resources",
            Notes = "Active logging roads on Washington state trust land, labelled " +
                    "by road number. Washington only — blank elsewhere, and blank " +
                    "inside national forests, where the USFS layer applies instead."
        },
        new()
        {
            Id = "blmor-roads",
            Name = "OR/WA Logging Roads (BLM)",
            Role = LayerRole.Overlay,
            IsRoadLayer = true,
            Kind = SourceKind.ArcGisExport,
            DefaultOpacity = 1.0,
            UrlTemplate = "https://gis.blm.gov/orarcgis/rest/services/Roads_Project/BLM_OR_Roads/MapServer/export" +
                          "?bbox={bbox}&bboxSR=3857&imageSR=3857&size=256,256&format=png32" +
                          "&transparent=true&layers=show:11&f=image",
            MinZoom = 11,
            MaxZoom = 17,
            Attribution = "Bureau of Land Management, Oregon State Office",
            Notes = "The densest road layer available for Oregon and Washington: " +
                    "1.8M BLM, county and private timberland roads, including the " +
                    "O&C checkerboard that the USFS layers leave blank. Coloured " +
                    "by owner. Oregon and Washington only. Hidden above 1:300,000, " +
                    "so nothing draws below zoom 11, and a private road on the map " +
                    "is not a public right of way."
        },
        new()
        {
            Id = "usgs-trans",
            Name = "USGS Roads & 4WD Tracks",
            Role = LayerRole.Overlay,
            IsRoadLayer = true,
            Kind = SourceKind.ArcGisExport,
            DefaultOpacity = 1.0,
            UrlTemplate = "https://carto.nationalmap.gov/arcgis/rest/services/transportation/MapServer/export" +
                          "?bbox={bbox}&bboxSR=3857&imageSR=3857&size=256,256&format=png32" +
                          "&transparent=true&layers=show:31,32,35,36&f=image",
            MinZoom = 11,
            MaxZoom = 17,
            Attribution = "USGS The National Map: National Transportation Dataset; " +
                          "U.S. Census Bureau TIGER/Line; U.S. Forest Service",
            Notes = "Nationwide local roads, 4WD tracks and closed roads. The best " +
                    "single choice for California and Arizona, where no state " +
                    "forestry road service is published. Shared USGS infrastructure, " +
                    "so keep region downloads modest."
        },
        new()
        {
            Id = "blm-gtlf",
            Name = "BLM Public Motorized Routes",
            Role = LayerRole.Overlay,
            IsRoadLayer = true,
            Kind = SourceKind.ArcGisExport,
            DefaultOpacity = 1.0,
            UrlTemplate = "https://gis.blm.gov/arcgis/rest/services/transportation/BLM_Natl_GTLF_Public_Display/MapServer/export" +
                          "?bbox={bbox}&bboxSR=3857&imageSR=3857&size=256,256&format=png32" +
                          "&transparent=true&layers=show:0,1&f=image",
            MinZoom = 9,
            MaxZoom = 17,
            Attribution = "Bureau of Land Management",
            Notes = "BLM roads designated for public motorized use. Strongest in " +
                    "Arizona and the desert Southwest; sparse in western Oregon, " +
                    "where the BLM OR/WA layer is the one to use."
        },
        new()
        {
            Id = "blm-nlcs",
            Name = "BLM Conservation Lands (NLCS)",
            Role = LayerRole.Overlay,
            Kind = SourceKind.ArcGisExport,
            UrlTemplate = "https://gis.blm.gov/arcgis/rest/services/lands/BLM_Natl_NLCS_Generalized/MapServer/export" +
                          "?bbox={bbox}&bboxSR=3857&imageSR=3857&size=256,256&format=png32" +
                          "&transparent=true&f=image",
            MinZoom = 6,
            MaxZoom = 16,
            Attribution = "Bureau of Land Management",
            Notes = "Wilderness and monuments, where camping rules are stricter."
        }
    };

    public static IEnumerable<TileSource> Basemaps => All.Where(s => s.Role == LayerRole.Basemap);
    public static IEnumerable<TileSource> Overlays => All.Where(s => s.Role == LayerRole.Overlay);

    /// <summary>Road networks, grouped under their own heading in the UI.</summary>
    public static IEnumerable<TileSource> RoadOverlays => Overlays.Where(s => s.IsRoadLayer);

    /// <summary>Overlays that stack freely, such as land-status polygons.</summary>
    public static IEnumerable<TileSource> AreaOverlays => Overlays.Where(s => !s.IsRoadLayer);
}

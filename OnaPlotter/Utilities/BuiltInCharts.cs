using OnaPlotter.Engine.Vector;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Synthesises the OpenStreetMap + OpenSeaMap chart descriptors, and that of
/// the vector base map, whose tile address changes
/// (<see cref="OnaPlotter.Services.Map.VectorBaseMap"/>). They flow
/// through the regular chart pipeline (<c>ChartApi.GetAllAsync</c> →
/// <c>ChartLayerController.ToggleAsync</c> →
/// <c>IChartLayers.AddChartLayer</c>) so the helm gets the same
/// uniform control surface (toggle, reorder, quick-bar, opacity stacking)
/// over them as over SignalK-served charts. Tiles still fetch from the
/// original internet URLs - not from the SignalK server - to preserve the
/// offline-friendly fallback behaviour (the boat doesn't need to host a
/// basemap tileset).
///
/// <para>Identifiers (<c>osm</c>, <c>openseamap</c>, <c>osm-vector</c>) are deliberately
/// short and lowercase so they survive any future SK chart server
/// that happens to also publish a chart with the same name - a
/// real SK chart would be prefixed with the plugin's namespace
/// (<c>signalk-charts-foo:osm</c>), so collisions are unlikely.
/// All disable upscale (<see cref="SignalkChart.AllowUpscale"/>
/// = false): an upscaled basemap over an upscaled SignalK chart reads as a
/// flicker.</para>
/// </summary>
public static class BuiltInCharts
{
    /// <summary>Chart identifier for OSM. Used as the persistence
    /// key in <c>EnabledChartIds</c>; do not change once shipped or
    /// existing helms lose their basemap selection on next load.</summary>
    public const string OsmIdentifier = "osm";

    /// <summary>Chart identifier for OpenSeaMap (transparent seamark
    /// overlay). Same persistence-key contract as
    /// <see cref="OsmIdentifier"/>.</summary>
    public const string OpenSeaMapIdentifier = "openseamap";

    /// <summary>Chart identifier for the vector base map. Same
    /// persistence-key contract as <see cref="OsmIdentifier"/>.</summary>
    public const string OsmVectorIdentifier = "osm-vector";

    /// <summary>The credit OpenFreeMap, OpenMapTiles and OpenStreetMap ask
    /// for.</summary>
    internal const string VectorBaseAttribution =
        "<a href=\"https://openfreemap.org\" target=\"_blank\" rel=\"noreferrer\">OpenFreeMap</a> "
        + "<a href=\"https://www.openmaptiles.org/\" target=\"_blank\" rel=\"noreferrer\">&copy; OpenMapTiles</a> "
        + "Data from <a href=\"https://www.openstreetmap.org/copyright\" target=\"_blank\" rel=\"noreferrer\">OpenStreetMap</a>";

    /// <summary>The synthetic basemap / seamark charts every list starts
    /// with. Returned as an immutable read-only list
    /// so callers can foreach without surprising a downstream
    /// modification.</summary>
    public static IReadOnlyList<SignalkChart> All { get; } =
    [
        new SignalkChart
        {
            Identifier = OsmIdentifier,
            Name = "OpenStreetMap",
            Description = "Worldwide road / coastline basemap.",
            Url = "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
            MinZoom = 1,
            MaxZoom = ChartUpscale.NativeMaxZoom,
            Bounds = null,
            AllowUpscale = false,
            // ODbL: short visible text + link to the canonical
            // copyright page (which lists contributors). The
            // conventional "contributors" word is dropped to keep
            // the chip narrow at the chart edge.
            Attribution = "<a href=\"https://www.openstreetmap.org/copyright\" target=\"_blank\" rel=\"noreferrer\">&copy; OpenStreetMap</a>",
            // Trusted: this string is hardcoded inside the WASM
            // bundle; AttributionSanitizer passes it through to
            // the credit line's innerHTML sink unchanged so the ODbL credit
            // renders as a clickable link.
            IsTrustedAttribution = true,
            Opacity = 1.0,
        },
        new SignalkChart
        {
            Identifier = OpenSeaMapIdentifier,
            Name = "OpenSeaMap",
            Description = "Seamark / nav-aid overlay (buoys, lights, harbours).",
            Url = "https://tiles.openseamap.org/seamark/{z}/{x}/{y}.png",
            MinZoom = 1,
            MaxZoom = ChartUpscale.NativeMaxZoom,
            Bounds = null,
            AllowUpscale = false,
            Attribution = "<a href=\"https://www.openseamap.org/\" target=\"_blank\" rel=\"noreferrer\">&copy; OpenSeaMap</a>",
            // Trusted (same rationale as the OSM entry above).
            IsTrustedAttribution = true,
            // 0.8 only reaches the History page's built-in base layers.
            // On the Map page OpenSeaMap is an overlay and ChartStack
            // always draws it at 1.0.
            Opacity = 0.8,
        },
    ];

    /// <summary>The vector base map: a reference map of coastline, land, roads,
    /// runways, nature reserves and names from OpenStreetMap.</summary>
    /// <param name="tileUrl">Its tile address; null while none is known, and
    /// the chart is then listed but not drawn.</param>
    public static SignalkChart VectorBase(string? tileUrl) => new()
    {
        Identifier = OsmVectorIdentifier,
        Name = "OpenStreetMap vector",
        Description = "Reference map from OpenStreetMap: coastline, land, roads, airports, nature reserves, names. Not a nautical chart: no depths, buoys or lights.",
        // Said outright, so the chart is a vector one without an address too.
        Format = "pbf",
        Url = tileUrl,
        VectorStyleId = OsmBaseStyle.Id,
        // The zooms the tiles have data for.
        MinZoom = 0,
        MaxZoom = OsmBaseStyle.MaxZoom,
        AllowUpscale = false,
        Attribution = VectorBaseAttribution,
        // Trusted (same rationale as the OSM entry above): the fixed credit,
        // never the one the network sends.
        IsTrustedAttribution = true,
        Opacity = 1.0,
    };

    /// <summary>True when an identifier names one of the synthetic
    /// charts, which are always listed.</summary>
    public static bool IsBuiltIn(string id) =>
        id is OsmIdentifier or OpenSeaMapIdentifier or OsmVectorIdentifier;
}

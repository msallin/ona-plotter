using System.Text.Json.Serialization;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// DTO for a chart resource from the SignalK charts API, describing a tile
/// layer with its coverage bounds, zoom range, and tile URL template.
/// When adding a property, compare it in
/// <c>ChartListMerge.SameChart</c> too, or a re-fetched chart whose new
/// field changed is taken for the one already listed.
/// <para><see cref="RenderKind"/>, <see cref="VectorStyleId"/> and
/// <see cref="IsOverlay"/> are worked out
/// from the descriptor on their first read and stored, not recomputed on
/// every read. Changing <see cref="Identifier"/>, <see cref="Type"/>,
/// <see cref="Format"/>, a tile URL or a list of layers marks the chart for a fresh
/// classification on the next read, so a value is never stale: a chart
/// <c>ChartApi</c> deserialised and then resolved against the server
/// origin classifies by its final URL. One mechanism, no call to forget.</para>
/// </summary>
public sealed class SignalkChart
{
    private string _identifier = "";
    private string? _type;
    private string? _format;
    private string? _tilemapUrl;
    private string? _url;
    private string[]? _layers;
    private string[]? _chartLayers;
    private readonly string? _ownStyleId;

    private bool _classified;
    private ChartRenderKind _renderKind;
    private string? _vectorStyleId;
    private bool _isOverlay;

    [JsonPropertyName("identifier")]
    public string Identifier { get => _identifier; set { _identifier = value; _classified = false; } }

    [JsonPropertyName("name")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string Name { get; set; } = "";

    [JsonPropertyName("description")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Description { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get => _type; set { _type = value; _classified = false; } }

    [JsonPropertyName("format")]
    public string? Format { get => _format; set { _format = value; _classified = false; } }

    /// <summary>
    /// V1 tile URL template, e.g. "/signalk/chart-tiles/openseamap/{z}/{x}/{y}".
    /// </summary>
    [JsonPropertyName("tilemapUrl")]
    public string? TilemapUrl { get => _tilemapUrl; set { _tilemapUrl = value; _classified = false; } }

    /// <summary>
    /// V2 tile URL (same role as tilemapUrl).
    /// </summary>
    [JsonPropertyName("url")]
    public string? Url { get => _url; set { _url = value; _classified = false; } }

    /// <summary>
    /// The layers in the tiles of a vector chart, as V2 lists them, e.g.
    /// ["DEPARE", "SOUNDG"].
    /// </summary>
    [JsonPropertyName("layers")]
    [JsonConverter(typeof(LenientStringArrayJsonConverter))]
    public string[]? Layers { get => _layers; set { _layers = value; _classified = false; } }

    /// <summary>
    /// The same list in V1.
    /// </summary>
    [JsonPropertyName("chartLayers")]
    [JsonConverter(typeof(LenientStringArrayJsonConverter))]
    public string[]? ChartLayers { get => _chartLayers; set { _chartLayers = value; _classified = false; } }

    [JsonPropertyName("minzoom")]
    public int? MinZoom { get; set; }

    [JsonPropertyName("maxzoom")]
    public int? MaxZoom { get; set; }

    /// <summary>
    /// Bounds as [west, south, east, north].
    /// </summary>
    [JsonPropertyName("bounds")]
    [JsonConverter(typeof(LenientBoundsJsonConverter))]
    public double[]? Bounds { get; set; }

    /// <summary>
    /// Whether chart upscaling (overzoom) applies to
    /// this chart when the helm has the feature enabled. Default true
    /// because every SignalK-served chart wants the helm-controlled
    /// behaviour. The built-in OSM + OpenSeaMap charts set this to
    /// false so they go blank past their native cap: their blurry
    /// tiles, a frame later than the chart's GPU-upscaled view, would
    /// look like OSM loading on top of the chart. SK servers don't ship this
    /// field; the JSON deserialiser keeps the default.
    /// <c>ChartLayerController</c> combines it with the helm's setting.
    /// </summary>
    [JsonPropertyName("allowUpscale")]
    public bool AllowUpscale { get; set; } = true;

    /// <summary>
    /// HTML attribution string rendered in the chart's bottom-right
    /// corner whenever this layer is on the map. SK chart-server
    /// charts don't ship attribution today (the helm picks the chart,
    /// the server doesn't preach about it), so the default is empty.
    /// The built-in OSM + OpenSeaMap charts populate this with the
    /// ODbL / CC-BY-SA-required credit + link so the helm satisfies
    /// the licence as soon as a basemap is enabled.
    ///
    /// <para>NOTE: this string lands in the chart's credit line
    /// (<c>glChrome.js</c>), which uses <c>innerHTML</c>. Untrusted
    /// SK-server-supplied values are HTML-escaped via
    /// <see cref="OnaPlotter.Utilities.AttributionSanitizer"/> before
    /// forwarding; only entries with <see cref="IsTrustedAttribution"/> =
    /// true are passed through raw. See the sanitizer doc for the
    /// trust-boundary rationale.</para>
    /// </summary>
    [JsonPropertyName("attribution")]
    public string Attribution { get; set; } = "";

    /// <summary>
    /// Marks the <see cref="Attribution"/> string as safe to render
    /// as HTML. Defaults to false so any value coming over the wire
    /// from an SK chart provider is treated as untrusted text and
    /// HTML-escaped before reaching that <c>innerHTML</c> sink.
    /// Set explicitly to true only for entries synthesised inside
    /// the WASM bundle (the built-in OSM + OpenSeaMap entries in
    /// <see cref="OnaPlotter.Utilities.BuiltInCharts"/>). JSON-ignored
    /// so a hostile chart provider can't set it themselves.
    /// </summary>
    [JsonIgnore]
    public bool IsTrustedAttribution { get; set; } = false;

    /// <summary>
    /// Id of the Ona style its vector tiles are drawn with
    /// (<see cref="VectorStyles"/>); null for a chart of any other kind and for
    /// vector tiles Ona has no style for.
    /// <list type="bullet">
    /// <item><see cref="S57Style.Id"/> for the vector tiles of an electronic
    /// chart: of <see cref="Type"/> "S-57", or with a layer every such chart
    /// has (<see cref="Layers"/>, <see cref="ChartLayers"/>), as some servers
    /// list one as a plain "tilelayer".</item>
    /// <item><see cref="OsmBaseStyle.Id"/> only where
    /// <see cref="BuiltInCharts.VectorBase"/> sets it.</item>
    /// </list>
    /// JSON-ignored: a server cannot ask for a style by its id.
    /// <para>Example: type "S-57", format "pbf" -> s57;
    /// type "tilelayer", format "pbf", layers ["DEPARE", "LNDARE"] -> s57;
    /// type "tilelayer", format "pbf", layers ["water", "roads"] -> null;
    /// type "S-57", no format -> null.</para>
    /// </summary>
    [JsonIgnore]
    public string? VectorStyleId
    {
        get
        {
            if (!_classified) Classify();
            return _vectorStyleId;
        }
        init { _ownStyleId = value; _classified = false; }
    }

    /// <summary>Whether it is Ona's vector base map, a map to find one's way
    /// by and not a nautical chart.</summary>
    [JsonIgnore]
    public bool IsVectorBase => VectorStyleId == OsmBaseStyle.Id;

    /// <summary>Whether it is an electronic chart Ona draws.</summary>
    [JsonIgnore]
    public bool IsS57 => VectorStyleId == S57Style.Id;

    /// <summary>
    /// Descriptor opacity (0..1): 0.8 by default, 1.0 for the built-in
    /// OSM, 0.8 for OpenSeaMap (pinned in <c>BuiltInCharts</c>). The
    /// Map page ignores it: the chart stack
    /// (<see cref="OnaPlotter.Engine.Charts.ChartStack"/>) sets every layer's opacity, base
    /// charts 1.0 alone or a 1.0 -> 0.45 ramp when stacked, overlay
    /// charts (<see cref="IsOverlay"/>) always 1.0 because they carry
    /// their own transparency. On the History page, SignalK charts use a
    /// fixed 0.85 and only the built-in OSM / OpenSeaMap base layers use
    /// this value.
    /// </summary>
    [JsonPropertyName("opacity")]
    public double Opacity { get; set; } = 0.8;

    /// <summary>
    /// True for a transparent overlay chart (OpenSeaMap seamarks, depth
    /// surveys and the like) rather than a base chart. Overlays are drawn
    /// above the rain radar and the base charts, so precipitation or an
    /// opaque chart never hides a buoy, light or sounding. The SignalK charts
    /// API has no dedicated overlay field, so it is recognised from the
    /// descriptor:
    /// <list type="bullet">
    /// <item>a <see cref="Type"/> of "overlay" (case-insensitive): the
    /// MBTiles-spec value ("overlay" | "baselayer") that
    /// @signalk/charts-plugin copies only from a tile directory's
    /// metadata.json; a .mbtiles file is always listed as "tilelayer";</item>
    /// <item>an id with "overlay" as a whole word between '-', '_', '.' or
    /// ':' delimiters (case-insensitive), the naming convention that works
    /// for .mbtiles files, whose file name becomes the id;</item>
    /// <item>the built-in OpenSeaMap id, an id containing "seamark", or a
    /// tile URL with a <c>/seamark/</c> path segment.</item>
    /// </list>
    /// The id token must be exactly "overlay": "overlays" and "overlayer"
    /// do not count, so the rule stays a single documented spelling and a
    /// base chart bundle named e.g. "noaa-with-overlays" is not lifted
    /// above the radar by accident.
    /// An S-57 chart (<see cref="IsS57"/>) is never one, whatever its name: it
    /// is opaque, and above the radar it would hide the rain.
    /// <para>Example: type "overlay", id "usace-cwbl-2026" -> overlay;
    /// id "usace-surveys-overlay" -> overlay;
    /// id "signalk-charts:depth_overlay" -> overlay;
    /// id "signalk-charts:seamarks" -> overlay;
    /// url "https://tiles.openseamap.org/seamark/{z}/{x}/{y}.png" -> overlay;
    /// id "overlays" or "overlayer" -> base chart;
    /// type "tilelayer", id "noaa-enc", url "/charts/noaa/{z}/{x}/{y}" -> base chart.</para>
    /// </summary>
    [JsonIgnore]
    public bool IsOverlay
    {
        get
        {
            if (!_classified) Classify();
            return _isOverlay;
        }
    }

    /// <summary>
    /// How this chart's tiles would be drawn, from <see cref="Type"/>,
    /// <see cref="Format"/> and the tile URL's file extension, all compared
    /// case-insensitively. Which kinds Ona draws:
    /// <see cref="IsRenderable"/>. A chart is refused only on
    /// positive evidence that it is not raster: refusing a raster chart
    /// costs the helm a chart, and tile servers name their tiles freely.
    /// <list type="number">
    /// <item>Type "mapstyleJSON" -> StyleJson. The other known non-tile
    /// types ("tileJSON", "WMS", "WMTS") -> Unsupported, and so is "S-57"
    /// unless the format or extension says vector tiles. Any other
    /// type, known ("tilelayer", the MBTiles "overlay" / "baselayer") or not
    /// ("raster", "xyz"), lets the format or extension decide.</item>
    /// <item>A tile URL with a placeholder Ona does not fill in ("{time}",
    /// "{apikey}") -> Unsupported: no tile of it can be fetched. It fills in
    /// {z}, {x}, {y}, {-y}, {s} and {r}, as glTiles.js does.</item>
    /// <item>The URL extension pbf / mvt -> VectorPbf, also under a raster
    /// format: some servers give every online chart the format png.</item>
    /// <item>Any other explicit format is strict: png / jpg / jpeg / webp / gif ->
    /// RasterXyz, pbf / mvt -> VectorPbf, anything else -> Unsupported. The
    /// media types the MBTiles spec also allows ("image/png", "image/jpg",
    /// "application/x-protobuf", ...) count as their short form.</item>
    /// <item>Without a format, the URL extension
    /// json (a style or TileJSON document) -> Unsupported. Any other
    /// extension (jpg90, png256, php, aspx, ...) or none (the plugin's own
    /// "/signalk/chart-tiles/noaa/{z}/{x}/{y}") -> RasterXyz.</item>
    /// </list>
    /// <para>Example: type "tilelayer", format "PBF" -> VectorPbf;
    /// no type or format, url "https://tile.openstreetmap.org/{z}/{x}/{y}.png" -> RasterXyz;
    /// no format, url ".../{z}/{x}/{y}@2x.jpg90?access_token=t" -> RasterXyz;
    /// no format, url ".../tile.php?z={z}&amp;x={x}&amp;y={y}" -> RasterXyz;
    /// no format, url ".../{z}/{x}/{y}.mvt?key=k" -> VectorPbf;
    /// type "raster", format "png" -> RasterXyz;
    /// type "S-57", format "pbf" -> VectorPbf;
    /// type "WMS", format "png" -> Unsupported.</para>
    /// </summary>
    [JsonIgnore]
    public ChartRenderKind RenderKind
    {
        get
        {
            if (!_classified) Classify();
            return _renderKind;
        }
    }

    /// <summary>True when Ona can draw the chart: a
    /// <see cref="ChartRenderKind.RasterXyz"/> one, or vector tiles it has a
    /// style for (<see cref="VectorStyleId"/>). Anything else is listed but
    /// cannot be enabled.</summary>
    [JsonIgnore]
    public bool IsRenderable => RenderKind switch
    {
        ChartRenderKind.RasterXyz => true,
        ChartRenderKind.VectorPbf => VectorStyleId is not null,
        ChartRenderKind.StyleJson or ChartRenderKind.Unsupported => false,
    };

    // Works out RenderKind, VectorStyleId and IsOverlay from the descriptor as it is now.
    private void Classify()
    {
        string? tileUrl = GetTileUrl();
        _renderKind = ClassifyRenderKind(_type, _format, tileUrl);
        _vectorStyleId = _ownStyleId ?? (_renderKind == ChartRenderKind.VectorPbf && IsElectronicChart() ? S57Style.Id : null);
        _isOverlay = _vectorStyleId != S57Style.Id && ClassifyOverlay(_identifier, _type, tileUrl);
        _classified = true;
    }

    private bool IsElectronicChart() => IsS57Type(_type.AsSpan().Trim()) || HasChartLayer(_layers) || HasChartLayer(_chartLayers);

    // The land, the depth areas, their contours, the coastline and the
    // soundings: no electronic chart is without all of them.
    private static bool HasChartLayer(string[]? layers) =>
        layers is not null && layers.Any(layer => IsAny(layer, "LNDARE", "DEPARE", "DEPCNT", "COALNE", "SOUNDG"));

    private static bool IsS57Type(ReadOnlySpan<char> trimmedType) => trimmedType.Equals("S-57", StringComparison.OrdinalIgnoreCase);

    private static ChartRenderKind ClassifyRenderKind(string? type, string? format, string? tileUrl)
    {
        var t = type.AsSpan().Trim();
        if (t.Equals("mapstyleJSON", StringComparison.OrdinalIgnoreCase)) return ChartRenderKind.StyleJson;
        if (IsS57Type(t)) return ClassifyTiles(format, tileUrl) == ChartRenderKind.VectorPbf ? ChartRenderKind.VectorPbf : ChartRenderKind.Unsupported;
        return IsNonTileType(t) ? ChartRenderKind.Unsupported : ClassifyTiles(format, tileUrl);
    }

    private static ChartRenderKind ClassifyTiles(string? format, string? tileUrl)
    {
        if (HasUnknownPlaceholder(tileUrl)) return ChartRenderKind.Unsupported;
        var ext = TileUrlExtension(tileUrl);
        if (IsAny(ext, "pbf", "mvt")) return ChartRenderKind.VectorPbf;
        var f = format.AsSpan().Trim();
        if (!f.IsEmpty)
        {
            return IsRasterFormat(f) ? ChartRenderKind.RasterXyz
                : IsVectorFormat(f) ? ChartRenderKind.VectorPbf
                : ChartRenderKind.Unsupported;
        }
        if (ext.Equals("json", StringComparison.OrdinalIgnoreCase)) return ChartRenderKind.Unsupported;
        return ChartRenderKind.RasterXyz;
    }

    /// <summary>Whether tiles of this <see cref="Format"/> are raster or
    /// vector tiles.</summary>
    internal static bool IsDrawnFormat(string format) =>
        IsRasterFormat(format.AsSpan().Trim()) || IsVectorFormat(format.AsSpan().Trim());

    private static bool IsRasterFormat(ReadOnlySpan<char> format) =>
        IsAny(format, "png", "jpg", "jpeg", "webp", "gif",
            "image/png", "image/jpeg", "image/jpg", "image/webp", "image/gif");

    private static bool IsVectorFormat(ReadOnlySpan<char> format) =>
        IsAny(format, "pbf", "mvt", "application/x-protobuf", "application/vnd.mapbox-vector-tile");

    // glTiles.js, compileTemplate: the same names, in the same case.
    private static bool HasUnknownPlaceholder(string? url)
    {
        var rest = url.AsSpan();
        while (rest.IndexOf('{') is >= 0 and var open)
        {
            rest = rest[(open + 1)..];
            int close = rest.IndexOf('}');
            if (close < 0) return false;
            // Other text in braces, such as JSON in a query, goes out as it is.
            if (close > 0 && char.IsAsciiLetter(rest[0]) && rest[..close] is not ("z" or "x" or "y" or "s" or "r")) return true;
            rest = rest[(close + 1)..];
        }
        return false;
    }

    private static bool ClassifyOverlay(string identifier, string? type, string? tileUrl) =>
        string.Equals(type, "overlay", StringComparison.OrdinalIgnoreCase)
        || HasIdToken(identifier, "overlay")
        || identifier == BuiltInCharts.OpenSeaMapIdentifier
        || identifier.Contains("seamark", StringComparison.OrdinalIgnoreCase)
        || (tileUrl?.Contains("/seamark/", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// True when <paramref name="token"/> is one of the '-' / '_' / '.' /
    /// ':' delimited words of <paramref name="identifier"/>, ignoring case.
    /// <para>Example: "signalk-charts:depth_overlay" splits into
    /// "signalk", "charts", "depth", "overlay" -> matches "overlay".</para>
    /// </summary>
    private static bool HasIdToken(string identifier, string token)
    {
        var id = identifier.AsSpan();
        foreach (var part in id.SplitAny("-_.:"))
        {
            if (id[part].Equals(token, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsAny(ReadOnlySpan<char> value, params ReadOnlySpan<string> options)
    {
        foreach (var option in options)
        {
            if (value.Equals(option, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>True for a <see cref="Type"/> known not to describe an XYZ
    /// tile layer: "mapstyleJSON", "tileJSON", "S-57", "WMS", "WMTS"
    /// (case-insensitive, trimmed). Every other type, including one Ona
    /// has never seen, is treated as a tile layer.</summary>
    internal static bool IsNonTileType(string? type) => IsNonTileType(type.AsSpan().Trim());

    private static bool IsNonTileType(ReadOnlySpan<char> trimmedType) =>
        IsAny(trimmedType, "mapstyleJSON", "tileJSON", "S-57", "WMS", "WMTS");

    /// <summary>
    /// File extension of a tile URL template's last path segment, or empty
    /// when it has none. Query string and fragment are ignored.
    /// <para>Example: "https://t.example/{z}/{x}/{y}.PNG?key=a.b" -> "PNG";
    /// "/signalk/chart-tiles/noaa/{z}/{x}/{y}" -> "";
    /// "https://t.example/{z}/{x}/{y}@2x.webp" -> "webp".</para>
    /// </summary>
    private static ReadOnlySpan<char> TileUrlExtension(string? url)
    {
        var path = url.AsSpan();
        int end = path.IndexOfAny('?', '#');
        if (end >= 0) path = path[..end];
        var segment = path[(path.LastIndexOf('/') + 1)..];
        int dot = segment.LastIndexOf('.');
        return dot < 0 ? default : segment[(dot + 1)..];
    }

    /// <summary>
    /// Returns the tile URL, preferring tilemapUrl (v1) over url (v2).
    /// </summary>
    public string? GetTileUrl() => TilemapUrl ?? Url;
}

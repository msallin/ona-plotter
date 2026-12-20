using System.Text.Json.Serialization;

namespace OnaPlotter.Models;

/// <summary>
/// DTO for a chart resource from the SignalK charts API, describing a tile
/// layer with its coverage bounds, zoom range, and tile URL template.
/// When adding a property, compare it in
/// <c>ChartListMerge.SameChart</c> too, or a re-fetched chart whose new
/// field changed is taken for the one already listed.
/// </summary>
public sealed class SignalkChart
{
    [JsonPropertyName("identifier")]
    public string Identifier { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("format")]
    public string? Format { get; set; }

    /// <summary>
    /// V1 tile URL template, e.g. "/signalk/chart-tiles/openseamap/{z}/{x}/{y}".
    /// </summary>
    [JsonPropertyName("tilemapUrl")]
    public string? TilemapUrl { get; set; }

    /// <summary>
    /// V2 tile URL (same role as tilemapUrl).
    /// </summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("minzoom")]
    public int? MinZoom { get; set; }

    [JsonPropertyName("maxzoom")]
    public int? MaxZoom { get; set; }

    /// <summary>
    /// Bounds as [west, south, east, north].
    /// </summary>
    [JsonPropertyName("bounds")]
    public double[]? Bounds { get; set; }

    /// <summary>
    /// Whether the chart-upscale (overzoom) decorator should apply to
    /// this chart when the helm has the feature enabled. Default true
    /// because every SignalK-served chart wants the helm-controlled
    /// behaviour. The built-in OSM + OpenSeaMap charts set this to
    /// false so they go blank past their native cap rather than
    /// rendering blurry tiles on top of the chart's GPU-upscaled view
    /// - helm reported the upscaled OSM as "OSM is loading on top of
    /// my chart" because the second-frame rerender looked like a
    /// flicker. SK servers don't ship this field today; the JSON
    /// deserialiser keeps the default. Plumbed through
    /// <c>ChartLayerController.ToggleAsync</c> which collapses the
    /// per-helm setting with this flag before passing to JS.
    /// </summary>
    [JsonPropertyName("allowUpscale")]
    public bool AllowUpscale { get; set; } = true;

    /// <summary>
    /// HTML attribution string rendered in Leaflet's bottom-right
    /// corner whenever this layer is on the map. SK chart-server
    /// charts don't ship attribution today (the helm picks the chart,
    /// the server doesn't preach about it), so the default is empty.
    /// The built-in OSM + OpenSeaMap charts populate this with the
    /// ODbL / CC-BY-SA-required credit + link so the helm satisfies
    /// the licence as soon as a basemap is enabled.
    ///
    /// <para>NOTE: this string lands in Leaflet's <c>AttributionControl</c>
    /// which uses <c>innerHTML</c>. Untrusted SK-server-supplied
    /// values are HTML-escaped via
    /// <see cref="OnaPlotter.Utilities.AttributionSanitizer"/> before
    /// forwarding; only entries with
    /// <see cref="IsTrustedAttribution"/> = true are passed through
    /// raw. See the sanitizer doc for the trust-boundary rationale.</para>
    /// </summary>
    [JsonPropertyName("attribution")]
    public string Attribution { get; set; } = "";

    /// <summary>
    /// Marks the <see cref="Attribution"/> string as safe to render
    /// as HTML. Defaults to false so any value coming over the wire
    /// from an SK chart provider is treated as untrusted text and
    /// HTML-escaped before reaching Leaflet's <c>innerHTML</c> sink.
    /// Set explicitly to true only for entries synthesised inside
    /// the WASM bundle (the built-in OSM + OpenSeaMap entries in
    /// <see cref="OnaPlotter.Utilities.BuiltInCharts"/>). JSON-ignored
    /// so a hostile chart provider can't set it themselves.
    /// </summary>
    [JsonIgnore]
    public bool IsTrustedAttribution { get; set; } = false;

    /// <summary>
    /// Descriptor opacity (0..1): 0.8 by default, 1.0 for the built-in
    /// OSM, 0.8 for OpenSeaMap (pinned in <c>BuiltInCharts</c>). On the
    /// Map page it is only the layer's initial opacity: the chart stack
    /// (<c>chartStack.js</c>) then sets every layer's opacity, base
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
    /// in their own map pane above the weather radar and the base charts,
    /// so precipitation or an opaque chart never hides a buoy, light or
    /// sounding. The SignalK charts API has no dedicated overlay field, so
    /// it is recognised from the descriptor:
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
    /// <para>Example: type "overlay", id "usace-cwbl-2026" -> overlay;
    /// id "usace-surveys-overlay" -> overlay;
    /// id "signalk-charts:depth_overlay" -> overlay;
    /// id "signalk-charts:seamarks" -> overlay;
    /// url "https://tiles.openseamap.org/seamark/{z}/{x}/{y}.png" -> overlay;
    /// id "overlays" or "overlayer" -> base chart;
    /// type "tilelayer", id "noaa-enc", url "/charts/noaa/{z}/{x}/{y}" -> base chart.</para>
    /// </summary>
    [JsonIgnore]
    public bool IsOverlay =>
        string.Equals(Type, "overlay", StringComparison.OrdinalIgnoreCase)
        || HasIdToken("overlay")
        || Identifier == OnaPlotter.Utilities.BuiltInCharts.OpenSeaMapIdentifier
        || Identifier.Contains("seamark", StringComparison.OrdinalIgnoreCase)
        || (GetTileUrl()?.Contains("/seamark/", StringComparison.OrdinalIgnoreCase) ?? false);

    private static readonly char[] IdTokenDelimiters = ['-', '_', '.', ':'];

    /// <summary>
    /// True when <paramref name="token"/> is one of the delimiter-separated
    /// words of <see cref="Identifier"/>, ignoring case.
    /// <para>Example: "signalk-charts:depth_overlay" splits into
    /// "signalk", "charts", "depth", "overlay" -> matches "overlay".</para>
    /// </summary>
    private bool HasIdToken(string token)
    {
        foreach (var part in Identifier.Split(IdTokenDelimiters))
        {
            if (part.Equals(token, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Returns the tile URL, preferring tilemapUrl (v1) over url (v2).
    /// </summary>
    public string? GetTileUrl() => TilemapUrl ?? Url;
}

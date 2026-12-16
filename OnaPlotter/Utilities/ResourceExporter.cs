using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Utilities;

/// <summary>
/// Per-resource export to GPX 1.1 or GeoJSON RFC 7946. Routes /
/// waypoints / notes / regions can be saved out individually so the
/// helm can hand a single passage / waypoint to a colleague over
/// chat without sending the whole vault.
/// <para>
/// Format philosophy:
/// </para>
/// <list type="bullet">
///   <item><description>GPX - universal interop with the broad
///     ecosystem of GPS tools and chart software. <c>rte</c> for
///     routes (each <c>rtept</c> with its point name and description),
///     <c>wpt</c> for points. Notes degrade to <c>wpt</c>
///     with the description in <c>desc</c>. Regions have no native
///     shape in GPX 1.1, so <see cref="RegionGpx"/> is intentionally
///     absent - the UI hides the GPX option on the regions tab.</description></item>
///   <item><description>GeoJSON - browsers + QGIS-style tools + peer
///     SignalK clients. Lossless for everything we store: routes are
///     LineString, waypoints / notes are Point, regions are Polygon
///     (or MultiPolygon for the rare multi-ring shape).</description></item>
/// </list>
/// <para>
/// This is the only GPX / GeoJSON writer; <see cref="ResourceImporter"/>
/// is the matching reader.
/// </para>
/// </summary>
public static class ResourceExporter
{
    private static readonly XNamespace Gpx = "http://www.topografix.com/GPX/1/1";
    /// <summary>Garmin TrackPointExtension v2 namespace. The de-facto
    /// standard for per-trkpt speed / course / depth: OpenCPN,
    /// SeaPilot, Navionics, B&amp;G H-series chartplotters and Garmin
    /// devices all read this convention without configuration. Emitted
    /// from <see cref="TripGpx"/> when the caller opts the matching
    /// fields in via <see cref="GpxTrackPointOptions"/>.</summary>
    private static readonly XNamespace GpxTpx =
        "http://www.garmin.com/xmlschemas/TrackPointExtension/v2";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The GPX <c>creator</c> attribute of every export.
    /// <see cref="ResourceImporter.ParseGpx"/> uses it to read rtept
    /// names and descriptions back as stored.</summary>
    internal const string GpxCreator = "OnaPlotter";

    // 6 decimals = ~11 cm at the equator. More than enough for a
    // helm passing a passage to a friend; fewer would lose the
    // anchor circle's centre when round-tripped.
    private const string LatLonFormat = "F6";
    // Radians (the internal NavigationData / SignalK unit) -> degrees
    // for the gpxtpx <course> element (degrees-true convention).
    private const double RadToDeg = 180.0 / Math.PI;

    // GeoJSON Feature shapes serialise via OnaGeoJsonContext (source-
    // gen, WriteIndented=true).

    // ---------------- ROUTE -----------------------------------------

    /// <summary>GPX 1.1 export of a single route. Returns null when
    /// the route has no LineString geometry or no readable position
    /// (defensive: the UI shouldn't offer Export on a malformed row, but
    /// a stale list-cache could surface one).
    /// <para>
    /// Per-point data from <c>coordinatesMeta</c> goes on each
    /// <c>rtept</c>: <c>name</c> when the point has a name of its own
    /// (as OnaPlotter writes it, see <see cref="RoutePointNames"/>), and
    /// the description as <c>desc</c>. Numbered names (WP1, WP2, ...)
    /// are left out: they say nothing a reader's own numbering doesn't,
    /// and a route OnaPlotter saved (generic names on every point) then
    /// exports as bare positions, as it always did. <c>coordinatesMeta</c>
    /// is parallel to the raw coordinates array, so names and
    /// descriptions are looked up by raw index even when an unreadable
    /// position is skipped.
    /// <code>
    /// coordinatesMeta [{name:"WP1", description:"2026-12-15 16:00 · TWS 13.9 kn"}, {name:"Buoy A"}]
    ///   -> &lt;rtept ..&gt;&lt;desc&gt;2026-12-15 16:00 · TWS 13.9 kn&lt;/desc&gt;&lt;/rtept&gt;
    ///      &lt;rtept ..&gt;&lt;name&gt;Buoy A&lt;/name&gt;&lt;/rtept&gt;
    /// </code>
    /// </para>
    /// </summary>
    public static string? RouteGpx(SignalkRoute route)
    {
        if (route.Feature?.Geometry?.Type is not "LineString") return null;
        var coordinates = route.Feature.Geometry.Coordinates;
        if (coordinates.ValueKind != JsonValueKind.Array) return null;

        var rte = new XElement(Gpx + "rte");
        AddText(rte, "name", route.Name);
        AddText(rte, "desc", route.Description);

        // Coordinates field is a JsonElement; iterate as [lon, lat]
        // per GeoJSON convention and swap to GPX's lat/lon attrs.
        var meta = route.Feature.Properties?.PointMeta;
        var names = RoutePointNames.Resolve(meta, coordinates.GetArrayLength());
        bool anyPoint = false;
        int index = 0;
        foreach (var pt in coordinates.EnumerateArray())
        {
            int i = index++;
            var lonLat = ReadLonLat(pt);
            if (lonLat is null) continue;
            var rtept = new XElement(Gpx + "rtept",
                new XAttribute("lat", lonLat.Value.lat.ToString(LatLonFormat, Inv)),
                new XAttribute("lon", lonLat.Value.lon.ToString(LatLonFormat, Inv)));
            // GPX 1.1 wptType sequence: name before desc.
            if (!RoutePointNames.IsGeneric(names[i]))
                AddText(rtept, "name", names[i]);
            AddText(rtept, "desc", PointDescription(meta, i));
            rte.Add(rtept);
            anyPoint = true;
        }

        return anyPoint ? WrapGpx(rte) : null;
    }

    /// <summary>GeoJSON Feature export of a single route. Always a
    /// LineString; the SignalK route shape's coordinates field is
    /// already in [lon, lat] order, so we just round-trip the
    /// geometry verbatim and rebuild the properties block. When some
    /// point has a description or a name of its own,
    /// <c>properties.coordinatesMeta</c> holds one Signal K-shaped
    /// <c>{ name, description? }</c> entry per exported point (names as
    /// OnaPlotter writes them), so the file re-imports with its point
    /// data; otherwise (no meta, or numbered names only) the properties
    /// carry name / description / distance only, as they always did.</summary>
    public static string? RouteGeoJson(SignalkRoute route)
    {
        if (route.Feature?.Geometry?.Type is not "LineString") return null;
        var coordinates = route.Feature.Geometry.Coordinates;
        if (coordinates.ValueKind != JsonValueKind.Array) return null;

        var meta = route.Feature.Properties?.PointMeta;
        var names = RoutePointNames.Resolve(meta, coordinates.GetArrayLength());
        var coords = new List<double[]>();
        var pointMeta = new List<GeoJsonRoutePointMeta>();
        bool informative = false;
        int index = 0;
        foreach (var pt in coordinates.EnumerateArray())
        {
            int i = index++;
            var lonLat = ReadLonLat(pt);
            if (lonLat is null) continue;
            coords.Add([lonLat.Value.lon, lonLat.Value.lat]);
            var description = PointDescription(meta, i);
            informative |= description is not null || !RoutePointNames.IsGeneric(names[i]);
            pointMeta.Add(new GeoJsonRoutePointMeta(names[i], description));
        }
        if (coords.Count == 0) return null;

        var feature = new GeoJsonRouteFeature(
            "Feature",
            new GeoJsonRouteProperties(route.Name ?? "", route.Description ?? "", route.Distance)
            {
                CoordinatesMeta = informative ? [.. pointMeta] : null,
            },
            new GeoJsonLineStringGeometry("LineString", [.. coords]));
        return JsonSerializer.Serialize(feature, OnaGeoJsonContext.Default.GeoJsonRouteFeature);
    }

    /// <summary>Description of raw point <paramref name="index"/>,
    /// trimmed; null when absent or blank.</summary>
    private static string? PointDescription(RoutePointMeta?[]? meta, int index)
    {
        var description = meta is not null && index < meta.Length ? meta[index]?.Description?.Trim() : null;
        return string.IsNullOrEmpty(description) ? null : description;
    }

    // ---------------- WAYPOINT --------------------------------------

    public static string? WaypointGpx(SignalkWaypoint w)
    {
        if (w.Latitude is null || w.Longitude is null) return null;
        var wpt = new XElement(Gpx + "wpt",
            new XAttribute("lat", w.Latitude.Value.ToString(LatLonFormat, Inv)),
            new XAttribute("lon", w.Longitude.Value.ToString(LatLonFormat, Inv)));
        AddText(wpt, "name", w.Name);
        AddText(wpt, "desc", w.Description);
        return WrapGpx(wpt);
    }

    public static string? WaypointGeoJson(SignalkWaypoint w)
    {
        if (w.Latitude is null || w.Longitude is null) return null;
        var feature = new GeoJsonWaypointFeature(
            "Feature",
            new GeoJsonWaypointProperties(w.Name ?? "")
            {
                Description = string.IsNullOrEmpty(w.Description) ? null : w.Description,
            },
            // GeoJSON convention is [lon, lat]. Swap from the
            // helm-friendly [lat, lon] used in the model.
            new GeoJsonPointGeometry("Point", [w.Longitude.Value, w.Latitude.Value]));
        return JsonSerializer.Serialize(feature, OnaGeoJsonContext.Default.GeoJsonWaypointFeature);
    }

    // ---------------- NOTE ------------------------------------------

    /// <summary>GPX export of a note. Notes have no native shape in
    /// GPX so they round-trip as <c>wpt</c> with title -> <c>name</c>
    /// and description -> <c>desc</c>. Common GPX-aware tools preserve
    /// both fields on re-import.</summary>
    public static string? NoteGpx(SignalkNote n)
    {
        if (n.Position is null) return null;
        var wpt = new XElement(Gpx + "wpt",
            new XAttribute("lat", n.Position.Latitude.ToString(LatLonFormat, Inv)),
            new XAttribute("lon", n.Position.Longitude.ToString(LatLonFormat, Inv)));
        AddText(wpt, "name", n.Title);
        AddText(wpt, "desc", n.Description);
        return WrapGpx(wpt);
    }

    public static string? NoteGeoJson(SignalkNote n)
    {
        if (n.Position is null) return null;
        var feature = new GeoJsonNoteFeature(
            "Feature",
            new GeoJsonTitleDescProperties(n.Title ?? "", n.Description ?? ""),
            new GeoJsonPointGeometry("Point", [n.Position.Longitude, n.Position.Latitude]));
        return JsonSerializer.Serialize(feature, OnaGeoJsonContext.Default.GeoJsonNoteFeature);
    }

    // ---------------- TRIP (history segment) ------------------------

    /// <summary>GPX 1.1 export of a single track segment as a
    /// <c>&lt;trk&gt;</c> with one <c>&lt;trkseg&gt;</c>. Each point
    /// emits its lat / lon plus the captured timestamp inside
    /// <c>&lt;time&gt;</c>; standard GPX-aware tools read this back as
    /// a track and can replay it. Returns null when the slice has
    /// fewer than two points (a single fix isn't a track).
    /// <para>Optional per-trkpt extensions (speed / course / depth) are
    /// emitted via the Garmin TrackPointExtension v2 namespace when the
    /// caller opts them in through <paramref name="options"/>. Each
    /// field skips per-point when the underlying
    /// <see cref="TrackPoint"/> field is null, so a partial recording
    /// (e.g. no depth sensor on board) emits speed + course only.</para>
    /// </summary>
    /// <param name="name">Track name. Caller passes "Trip yyyy-MM-dd"
    /// or whatever the helm typed.</param>
    /// <param name="points">Chronological points to write. Caller is
    /// responsible for slicing the larger TrackPoint array down to
    /// the segment's window.</param>
    /// <param name="options">Optional per-trkpt extensions to emit.
    /// Defaults to <see cref="GpxTrackPointOptions.None"/> for a bare
    /// position + time export.</param>
    public static string? TripGpx(string name, IReadOnlyList<TrackPoint> points,
        GpxTrackPointOptions? options = null)
    {
        if (points is null || points.Count < 2) return null;
        options ??= GpxTrackPointOptions.None;
        var trk = new XElement(Gpx + "trk");
        AddText(trk, "name", name);
        var seg = new XElement(Gpx + "trkseg");
        foreach (var p in points)
        {
            var pt = new XElement(Gpx + "trkpt",
                new XAttribute("lat", p.Latitude.ToString(LatLonFormat, Inv)),
                new XAttribute("lon", p.Longitude.ToString(LatLonFormat, Inv)));
            // GPX spec uses ISO 8601 in UTC. TrackPoint.Timestamp is
            // already UTC at ingest (TrackApi adjusts to universal
            // before constructing the record); the 'o' format emits
            // the canonical Z-suffixed form.
            pt.Add(new XElement(Gpx + "time",
                p.Timestamp.ToString("o", Inv)));
            if (options.Any)
            {
                var ext = BuildTrackPointExtension(p, options);
                if (ext is not null) pt.Add(new XElement(Gpx + "extensions", ext));
            }
            seg.Add(pt);
        }
        trk.Add(seg);
        return WrapGpx(trk, withTrackPointExtensionNs: options.Any);
    }

    /// <summary>Build the per-trkpt
    /// <c>&lt;gpxtpx:TrackPointExtension&gt;</c> child element with
    /// the subset of fields requested by <paramref name="opts"/> AND
    /// present on the point. Returns null when no requested field has
    /// a value (the caller skips emitting the wrapping
    /// <c>&lt;extensions&gt;</c> in that case so silent rows stay bare).</summary>
    private static XElement? BuildTrackPointExtension(
        TrackPoint p, GpxTrackPointOptions opts)
    {
        var tpe = new XElement(GpxTpx + "TrackPointExtension");
        bool any = false;
        if (opts.Speed && p.SpeedOverGround is double sog)
        {
            // m/s, two decimals. The gpxtpx convention is m/s -
            // consumers (OpenCPN etc.) re-format to knots / kph at
            // render time.
            tpe.Add(new XElement(GpxTpx + "speed", sog.ToString("F2", Inv)));
            any = true;
        }
        if (opts.Course && p.CourseOverGround is double cogRad)
        {
            // gpxtpx <course> is degrees-true [0..360). TrackPoint
            // carries SK's radians; convert + wrap so a value that
            // round-tripped past 2π doesn't emit a degree value
            // outside the expected range.
            double cogDeg = (cogRad * RadToDeg) % 360.0;
            if (cogDeg < 0) cogDeg += 360.0;
            tpe.Add(new XElement(GpxTpx + "course", cogDeg.ToString("F1", Inv)));
            any = true;
        }
        if (opts.Depth && p.Depth is double depthM)
        {
            // Metres, two decimals. Depth is depth-below-transducer
            // as recorded by SignalK; consumers don't get to know the
            // transducer offset, but for "is the bottom getting close"
            // this is the data the helm cares about.
            tpe.Add(new XElement(GpxTpx + "depth", depthM.ToString("F2", Inv)));
            any = true;
        }
        return any ? tpe : null;
    }

    /// <summary>GeoJSON Feature export of a single trip: a LineString
    /// of [lon, lat] coordinates with a properties bag carrying the
    /// trip's headline stats (name, start / end UTC, duration, distance,
    /// SOG / TWS aggregates). Stats are taken verbatim from the
    /// supplied <see cref="TrackSegment"/> - callers should pass the
    /// segmenter's output rather than recomputing.</summary>
    public static string? TripGeoJson(
        string name, TrackSegment segment, IReadOnlyList<TrackPoint> points)
    {
        if (points is null || points.Count < 2) return null;
        var coords = new double[points.Count][];
        for (int i = 0; i < points.Count; i++)
            coords[i] = [points[i].Longitude, points[i].Latitude];

        var feature = new GeoJsonTripFeature(
            "Feature",
            new GeoJsonTripProperties(
                Name: name ?? "",
                // ISO-8601 in UTC. Same convention as the GPX <time>
                // elements above so downstream tooling sees one format.
                StartUtc: segment.StartUtc.ToString("o", Inv),
                EndUtc: segment.EndUtc.ToString("o", Inv),
                // Numeric fields stay raw so the consumer can format
                // (knots vs m/s, nm vs km, h:mm vs seconds). Nullable
                // doubles ride through unchanged; they emit as
                // "key": null when absent (no DefaultIgnoreCondition).
                DurationSec: segment.Duration.TotalSeconds,
                DistanceMeters: segment.DistanceMetres,
                SogAvgMs: segment.SogAvgMs,
                SogMaxMs: segment.SogMaxMs,
                SogMinMs: segment.SogMinMs,
                TwsAvgMs: segment.WindSpeedAvgMs,
                PointCount: segment.PointCount,
                IsStationary: segment.IsStationary),
            new GeoJsonLineStringGeometry("LineString", coords));
        return JsonSerializer.Serialize(feature, OnaGeoJsonContext.Default.GeoJsonTripFeature);
    }

    // ---------------- REGION ----------------------------------------

    /// <summary>GeoJSON Polygon / MultiPolygon export. GPX has no
    /// equivalent so this is the only format on offer. Outer rings
    /// only - <see cref="SignalkRegion.OuterRings"/> already drops
    /// inner holes during parse, matching the rendering pipeline.
    /// Order: each ring is closed (first == last) per RFC 7946; the
    /// model carries Leaflet-order [lat, lon] which we swap to
    /// [lon, lat] here.</summary>
    public static string? RegionGeoJson(SignalkRegion r)
    {
        if (r.OuterRings.Count == 0) return null;

        // GeoJSON Polygon = array of rings; first ring is the outer,
        // rest are holes. We have only outer rings, so wrap each in
        // a single-ring array. MultiPolygon when there's more than
        // one outer ring (rare; SignalK regions in the wild are
        // almost always single-Polygon).
        var rings = r.OuterRings
            .Select(ring => CloseRing(ring.Select(p => new[] { p[1], p[0] }).ToArray()))
            .ToArray();

        var properties = new GeoJsonNameDescProperties(r.Name ?? "", r.Description ?? "");
        // Single-Polygon and MultiPolygon are distinct record shapes
        // because source-gen wants a concrete type per call site;
        // dispatch on ring count.
        if (rings.Length == 1)
        {
            var feature = new GeoJsonRegionPolygonFeature(
                "Feature",
                properties,
                new GeoJsonPolygonGeometry("Polygon", [rings[0]]));
            return JsonSerializer.Serialize(feature, OnaGeoJsonContext.Default.GeoJsonRegionPolygonFeature);
        }
        else
        {
            var multi = rings.Select(ring => new[] { ring }).ToArray();
            var feature = new GeoJsonRegionMultiPolygonFeature(
                "Feature",
                properties,
                new GeoJsonMultiPolygonGeometry("MultiPolygon", multi));
            return JsonSerializer.Serialize(feature, OnaGeoJsonContext.Default.GeoJsonRegionMultiPolygonFeature);
        }
    }

    // ---------------- helpers ---------------------------------------

    /// <summary>Wraps a single GPX child element in the gpx 1.1
    /// document envelope; <see cref="ResourceImporter.ParseGpx"/> reads
    /// it back losslessly.</summary>
    private static string WrapGpx(XElement child, bool withTrackPointExtensionNs = false)
    {
        var gpx = new XElement(Gpx + "gpx",
            new XAttribute("version", "1.1"),
            new XAttribute("creator", GpxCreator),
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"));
        // Declare gpxtpx only when the document actually uses it -
        // a bare position+time export shouldn't ship an unused
        // namespace declaration cluttering the root element.
        if (withTrackPointExtensionNs)
        {
            gpx.Add(new XAttribute(XNamespace.Xmlns + "gpxtpx", GpxTpx.NamespaceName));
        }
        gpx.Add(child);
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), gpx);
        return doc.ToString();
    }

    /// <summary>Adds a GPX text child (<c>name</c>, <c>desc</c>) when
    /// <paramref name="text"/> has content. Characters XML 1.0 cannot
    /// carry (control characters other than tab / CR / LF, lone
    /// surrogates) are dropped: the writer would throw on them, and
    /// text from a peer client or an imported file can contain them.
    /// <code>
    /// "bad \u0001 char" -> &lt;desc&gt;bad  char&lt;/desc&gt;
    /// </code>
    /// </summary>
    private static void AddText(XElement parent, string localName, string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var clean = XmlText(text);
        if (clean.Length > 0) parent.Add(new XElement(Gpx + localName, clean));
    }

    internal static string XmlText(string text)
    {
        System.Text.StringBuilder? sb = null;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int length = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2
                : System.Xml.XmlConvert.IsXmlChar(c) ? 1 : 0;
            if (length == 0)
            {
                sb ??= new System.Text.StringBuilder(text, 0, i, text.Length);
                continue;
            }
            sb?.Append(text, i, length);
            i += length - 1;
        }
        return sb?.ToString() ?? text;
    }

    /// <summary>GeoJSON [lon, lat] reader for a single
    /// <c>JsonElement</c> coordinate pair. Returns null on
    /// malformed shape so the caller can skip a single bad point
    /// without dropping the whole feature.</summary>
    private static (double lon, double lat)? ReadLonLat(JsonElement pt)
    {
        if (pt.ValueKind != JsonValueKind.Array) return null;
        int i = 0;
        double lon = 0, lat = 0;
        foreach (var v in pt.EnumerateArray())
        {
            // TryGetDouble throws on a non-Number kind ([8.6, null]).
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d)) return null;
            if (i == 0) lon = d;
            else if (i == 1) lat = d;
            i++;
        }
        if (i < 2) return null;
        return (lon, lat);
    }

    /// <summary>Ensure RFC 7946 polygon-ring closure: first vertex
    /// equals last. Most stored regions are already closed; cheap
    /// to verify defensively.</summary>
    private static double[][] CloseRing(double[][] ring)
    {
        if (ring.Length < 1) return ring;
        var first = ring[0];
        var last = ring[^1];
        if (first[0] == last[0] && first[1] == last[1]) return ring;
        var closed = new double[ring.Length + 1][];
        Array.Copy(ring, closed, ring.Length);
        closed[^1] = first;
        return closed;
    }

    // Properties-bag construction is inlined at each export site via
    // the per-shape named records (GeoJsonRouteProperties,
    // GeoJsonWaypointProperties, GeoJsonTitleDescProperties,
    // GeoJsonNameDescProperties) so source-gen, not reflection, picks
    // the shape. See OnaPlotter/Models/GeoJsonDtos.cs.
}

/// <summary>Opt-in toggles for per-trkpt extensions emitted by
/// <see cref="ResourceExporter.TripGpx"/>. All flags default to false
/// so the bare <c>lat / lon / time</c> shape is what callers get if
/// they don't ask for anything else.
///
/// <para>The three supported fields are written under the Garmin
/// <c>TrackPointExtension</c> v2 namespace, which OpenCPN, SeaPilot,
/// Navionics, B&amp;G H-series and Garmin devices all read by
/// convention. Wind angle / speed and compass heading are not in
/// the standard extension set, so they're not exposed here -
/// callers needing those should use <see cref="ResourceExporter.TripGeoJson"/>
/// which carries a free-form properties bag.</para></summary>
/// <param name="Speed">Emit <c>&lt;gpxtpx:speed&gt;</c> in m/s
/// from <see cref="OnaPlotter.Models.TrackPoint.SpeedOverGround"/>.
/// Skipped per-point when SOG is null on the source row.</param>
/// <param name="Course">Emit <c>&lt;gpxtpx:course&gt;</c> in
/// degrees-true [0..360) from
/// <see cref="OnaPlotter.Models.TrackPoint.CourseOverGround"/>
/// (radians -&gt; degrees + wrap). Skipped per-point when COG is null.</param>
/// <param name="Depth">Emit <c>&lt;gpxtpx:depth&gt;</c> in metres
/// from <see cref="OnaPlotter.Models.TrackPoint.Depth"/> (depth-
/// below-transducer per SignalK). Skipped per-point when depth is
/// null.</param>
public sealed record GpxTrackPointOptions(
    bool Speed = false,
    bool Course = false,
    bool Depth = false)
{
    /// <summary>True when any field is enabled. The serialiser checks
    /// this so a "all-false" options bag is indistinguishable from
    /// <see cref="None"/> at runtime (no namespace declaration, no
    /// per-point extension elements).</summary>
    public bool Any => Speed || Course || Depth;

    /// <summary>Sentinel for "bare export, no extensions". Same shape
    /// as the default ctor; named so the call site reads clearly.</summary>
    public static GpxTrackPointOptions None { get; } = new();

    /// <summary>Sentinel for "everything we can". Used as the default
    /// pre-checked state on the export prompt so the helm opts OUT of
    /// fields they don't want rather than into ones they do (richer
    /// export by default; the file is just as round-trip-readable
    /// even if the consumer ignores extensions).</summary>
    public static GpxTrackPointOptions All { get; } =
        new(Speed: true, Course: true, Depth: true);
}

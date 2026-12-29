using System.Globalization;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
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
///     shape in GPX 1.1, so a GPX export of regions is intentionally
///     absent - the UI hides the GPX option on the regions tab.</description></item>
///   <item><description>GeoJSON - browsers + QGIS-style tools + peer
///     SignalK clients. Lossless for everything we store: routes are
///     LineString, waypoints / notes are Point, regions are Polygon
///     (or MultiPolygon for the rare multi-ring shape).</description></item>
/// </list>
/// <para>
/// This is the only GPX / GeoJSON export; <see cref="ResourceImporter"/>
/// is the matching reader. What a resource puts into a GPX file is decided
/// here, how it is written in <see cref="GpxWriter"/>.
/// </para>
/// <para>
/// Null for a resource whose position or line is missing or not on the
/// chart (<see cref="ChartPosition"/>): the file would put it somewhere it
/// is not.
/// </para>
/// </summary>
public static class ResourceExporter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The GPX <c>creator</c> attribute of every export.
    /// <see cref="ResourceImporter.ParseGpx"/> uses it to read rtept
    /// names and descriptions back as stored.</summary>
    internal const string GpxCreator = "OnaPlotter";

    // GeoJSON Feature shapes serialise via OnaGeoJsonContext (source-
    // gen, WriteIndented=true).

    // ---------------- ROUTE -----------------------------------------

    /// <summary>GPX 1.1 export of a single route. Returns null when
    /// the route has no LineString geometry or a position that cannot be
    /// read (<see cref="WholeLine"/>).
    /// <para>
    /// Per-point data from <c>coordinatesMeta</c> goes on each
    /// <c>rtept</c>: <c>name</c> when the point has a name of its own
    /// (as OnaPlotter writes it, see <see cref="RoutePointNames"/>), and
    /// the description as <c>desc</c>. Numbered names (WP1, WP2, ...)
    /// are left out: they say nothing a reader's own numbering doesn't,
    /// and a route OnaPlotter saved (generic names on every point) then
    /// exports as bare positions, as it always did.
    /// <code>
    /// coordinatesMeta [{name:"WP1", description:"2026-12-15 16:00 · TWS 13.9 kn"}, {name:"Buoy A"}]
    ///   -> &lt;rtept ..&gt;&lt;desc&gt;2026-12-15 16:00 · TWS 13.9 kn&lt;/desc&gt;&lt;/rtept&gt;
    ///      &lt;rtept ..&gt;&lt;name&gt;Buoy A&lt;/name&gt;&lt;/rtept&gt;
    /// </code>
    /// </para>
    /// </summary>
    public static string? RouteGpx(SignalkRoute route)
    {
        if (WholeLine(route) is not { } line) return null;

        using var gpx = new GpxWriter(GpxCreator);
        gpx.Start("rte");
        gpx.Text("name", route.Name);
        gpx.Text("desc", route.Description);

        var meta = route.Feature!.Properties?.PointMeta;
        var names = RoutePointNames.Resolve(meta, line.Length);
        for (int i = 0; i < line.Length; i++)
        {
            gpx.StartPoint("rtept", line[i][0], line[i][1]);
            // GPX 1.1 wptType sequence: name before desc.
            if (!RoutePointNames.IsGeneric(names[i]))
                gpx.Text("name", names[i]);
            gpx.Text("desc", PointDescription(meta, i));
            gpx.End();
        }

        return gpx.Finish();
    }

    /// <summary>GeoJSON Feature export of a single route: its LineString
    /// and a rebuilt properties block. When some
    /// point has a description or a name of its own,
    /// <c>properties.coordinatesMeta</c> holds one Signal K-shaped
    /// <c>{ name, description? }</c> entry per exported point (names as
    /// OnaPlotter writes them), so the file re-imports with its point
    /// data; otherwise (no meta, or numbered names only) the properties
    /// carry name / description / distance only, as they always did.</summary>
    public static string? RouteGeoJson(SignalkRoute route)
    {
        if (WholeLine(route) is not { } line) return null;

        var meta = route.Feature!.Properties?.PointMeta;
        var names = RoutePointNames.Resolve(meta, line.Length);
        var pointMeta = new GeoJsonRoutePointMeta[line.Length];
        bool informative = false;
        for (int i = 0; i < line.Length; i++)
        {
            var description = PointDescription(meta, i);
            informative |= description is not null || !RoutePointNames.IsGeneric(names[i]);
            pointMeta[i] = new GeoJsonRoutePointMeta(names[i], description);
        }

        var feature = new GeoJsonRouteFeature(
            "Feature",
            new GeoJsonRouteProperties(route.Name ?? "", route.Description ?? "", route.Distance)
            {
                CoordinatesMeta = informative ? pointMeta : null,
            },
            new GeoJsonLineStringGeometry("LineString", Array.ConvertAll(line, p => new[] { p[1], p[0] })));
        return JsonSerializer.Serialize(feature, OnaGeoJsonContext.Default.GeoJsonRouteFeature);
    }

    /// <summary>The points of a route, <c>[lat, lon]</c> each; null without any, and
    /// when one of them cannot be read: a line that leaves one out has a leg
    /// nobody planned.</summary>
    private static double[][]? WholeLine(SignalkRoute route) =>
        route.Feature?.Geometry is { Type: "LineString" } geometry
        && geometry.Coordinates.ToLineString() is var line && RouteGeometry.IsWhole(route, line)
            ? line
            : null;

    /// <summary>Description of point <paramref name="index"/>,
    /// trimmed; null when absent or blank.</summary>
    private static string? PointDescription(RoutePointMeta?[]? meta, int index)
    {
        var description = meta is not null && index < meta.Length ? meta[index]?.Description?.Trim() : null;
        return string.IsNullOrEmpty(description) ? null : description;
    }

    // ---------------- WAYPOINT --------------------------------------

    public static string? WaypointGpx(SignalkWaypoint w)
    {
        if (w.Latitude is not { } lat || w.Longitude is not { } lon || !ChartPosition.IsValid(lat, lon)) return null;
        return PointGpx(lat, lon, w.Name, w.Description);
    }

    public static string? WaypointGeoJson(SignalkWaypoint w, ShareStamp stamp)
    {
        if (w.Latitude is not { } lat || w.Longitude is not { } lon || !ChartPosition.IsValid(lat, lon)) return null;
        var feature = new GeoJsonWaypointFeature(
            "Feature",
            new GeoJsonWaypointProperties(w.Name ?? "")
            {
                Description = string.IsNullOrEmpty(w.Description) ? null : w.Description,
                SharedBy = stamp.SharedBy,
                SharedAt = stamp.SharedAt,
            },
            // GeoJSON convention is [lon, lat]. Swap from the
            // helm-friendly [lat, lon] used in the model.
            new GeoJsonPointGeometry("Point", [lon, lat]));
        return JsonSerializer.Serialize(feature, OnaGeoJsonContext.Default.GeoJsonWaypointFeature);
    }

    // ---------------- NOTE ------------------------------------------

    /// <summary>GPX export of a note. Notes have no native shape in
    /// GPX so they round-trip as <c>wpt</c> with title -> <c>name</c>
    /// and description -> <c>desc</c>. Common GPX-aware tools preserve
    /// both fields on re-import.</summary>
    public static string? NoteGpx(SignalkNote n)
    {
        if (n.Position is not { } at || !ChartPosition.IsValid(at.Latitude, at.Longitude)) return null;
        return PointGpx(at.Latitude, at.Longitude, n.Title, n.Description);
    }

    public static string? NoteGeoJson(SignalkNote n)
    {
        if (n.Position is not { } at || !ChartPosition.IsValid(at.Latitude, at.Longitude)) return null;
        var feature = new GeoJsonNoteFeature(
            "Feature",
            new GeoJsonTitleDescProperties(n.Title ?? "", n.Description ?? ""),
            new GeoJsonPointGeometry("Point", [at.Longitude, at.Latitude]));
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
        using var gpx = new GpxWriter(GpxCreator, withTrackPointExtension: options.Any);
        gpx.Start("trk");
        gpx.Text("name", name);
        gpx.Start("trkseg");
        foreach (var p in points)
        {
            gpx.StartPoint("trkpt", p.Latitude, p.Longitude);
            // GPX spec uses ISO 8601 in UTC. TrackPoint.Timestamp is
            // already UTC at ingest (TrackApi adjusts to universal
            // before constructing the record); the 'o' format emits
            // the canonical Z-suffixed form.
            gpx.Text("time", p.Timestamp.ToString("o", Inv));
            WriteTrackPointExtension(gpx, p, options);
            gpx.End();
        }
        return gpx.Finish();
    }

    /// <summary>The point's <c>&lt;gpxtpx:TrackPointExtension&gt;</c> with the
    /// fields that <paramref name="options"/> asks for AND the point has.
    /// Nothing at all without any, so silent rows stay bare.</summary>
    private static void WriteTrackPointExtension(GpxWriter gpx, TrackPoint p, GpxTrackPointOptions options)
    {
        double? speed = options.Speed ? p.SpeedOverGround : null;
        double? course = options.Course ? p.CourseOverGround : null;
        double? depth = options.Depth ? p.Depth : null;
        if (speed is null && course is null && depth is null) return;

        gpx.StartExtension();
        // The TrackPointExtension schema is a sequence: depth, speed, course.
        // Metres, two decimals. Depth is depth-below-transducer
        // as recorded by SignalK; consumers don't get to know the
        // transducer offset, but for "is the bottom getting close"
        // this is the data the helm cares about.
        gpx.ExtensionField("depth", depth, "F2");
        // m/s, two decimals. The gpxtpx convention is m/s -
        // consumers (OpenCPN etc.) re-format to knots / kph at
        // render time.
        gpx.ExtensionField("speed", speed, "F2");
        gpx.ExtensionField("course", DegreesTrue(course), "F1");
        gpx.End();
        gpx.End();
    }

    /// <summary>gpxtpx <c>course</c> is degrees-true [0..360). TrackPoint
    /// carries SK's radians; converted and wrapped, so that a value past 2π
    /// does not leave the range.</summary>
    private static double? DegreesTrue(double? radians)
    {
        if (radians is not { } course) return null;
        double degrees = (course * GeoMath.RadToDeg) % 360.0;
        return degrees < 0 ? degrees + 360.0 : degrees;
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

    /// <summary>GeoJSON Polygon / MultiPolygon export. GPX has no equivalent
    /// so this is the only format on offer. Outer rings only -
    /// <see cref="SignalkRegion.OuterRings"/> already drops inner holes
    /// during parse, matching the rendering pipeline. Order: each ring is
    /// closed (first == last) per RFC 7946; the model carries [lat, lon]
    /// which we swap to [lon, lat] here.</summary>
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

        var properties = new GeoJsonRegionProperties(r.Name ?? "", r.Description ?? "") { IsHazard = r.IsHazard };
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

    // A document of one waypoint, the GPX shape of a pin and of a note.
    private static string PointGpx(double lat, double lon, string? name, string? description)
    {
        using var gpx = new GpxWriter(GpxCreator);
        gpx.StartPoint("wpt", lat, lon);
        gpx.Text("name", name);
        gpx.Text("desc", description);
        return gpx.Finish();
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
    // GeoJsonRegionProperties) so source-gen, not reflection, picks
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
}

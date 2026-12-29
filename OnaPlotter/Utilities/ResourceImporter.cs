using System.Globalization;
using System.Text.Json;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Parses a single GPX 1.1 or GeoJSON RFC 7946 payload into typed
/// route / waypoint / note / region records the Resources page creates
/// through the <c>ResourceStore</c>. What the file has but cannot be
/// used is listed with the reason (<see cref="ImportResult.Unusable"/>).
/// <para>
/// Mirrors <see cref="ResourceExporter"/>'s shape conventions on
/// the read side: GeoJSON Point + a <c>title</c> property reads as
/// a Note (round-trips with the exporter's NoteGeoJson, an untitled
/// note's blank title included, unless the point has a name); any
/// other Point reads as a Waypoint; LineString reads as a Route;
/// Polygon / MultiPolygon reads as a Region. GPX <c>rte</c> reads
/// as a Route; GPX <c>trk</c> reads as a simplified Route when the
/// file has no usable <c>rte</c>; GPX <c>wpt</c> reads as a Waypoint (no native
/// note / region shape in GPX 1.1).
/// </para>
/// <para>
/// Format detection is content-sniffing: first non-whitespace
/// character. <c>&lt;</c> -&gt; XML / GPX; <c>{</c> or <c>[</c> -&gt;
/// JSON / GeoJSON. Filename extension is not consulted - helms
/// drop in files from various sources and the extension is
/// sometimes wrong (e.g. a "<c>passage.txt</c>" that contains
/// GPX). Sniffing makes the import robust to that.
/// </para>
/// <para>
/// GPX coordinates written with a decimal comma (some apps on devices
/// set to a German / Swiss region) are accepted. See
/// <see cref="TryParseGpxCoordinate"/>.
/// </para>
/// <para>
/// A route with a point that cannot be read, or is not on the chart, is
/// not imported: a line that leaves one out has a leg nobody planned. A
/// track goes on without such a fix, like over a gap in the recording.
/// </para>
/// </summary>
public static class ResourceImporter
{
    private const string OffChart = "its position is missing or not on the chart";
    private const string PointOffChart = "a waypoint of it is missing its position or not on the chart";
    private const string TooShort = "it has fewer than 2 points on the chart";

    /// <summary>Sniffs the first non-whitespace byte to decide
    /// GPX vs GeoJSON. Returns null when the payload is neither
    /// (binary file, malformed, empty).</summary>
    public static ImportFormat? DetectFormat(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        // First non-whitespace char.
        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (char.IsWhiteSpace(c)) continue;
            return c switch
            {
                '<' => ImportFormat.Gpx,
                '{' or '[' => ImportFormat.GeoJson,
                _ => (ImportFormat?)null,
            };
        }
        return null;
    }

    /// <summary>Parse a GPX or GeoJSON payload, auto-detecting
    /// which one. Throws on malformed XML / JSON; the caller
    /// (Resources.razor) wraps with a user-facing toast.</summary>
    public static ImportResult Parse(string content)
    {
        var fmt = DetectFormat(content)
            ?? throw new FormatException(
                "Unrecognised import format. Expected GPX (XML) or GeoJSON (JSON).");
        return fmt switch
        {
            ImportFormat.Gpx => ParseGpx(content),
            ImportFormat.GeoJson => ParseGeoJson(content),
            _ => throw new FormatException("Unsupported import format."),
        };
    }

    // ---------------- GPX -----------------------------------------

    /// <summary>Reads a GPX file (<see cref="GpxFile"/> says what of it is
    /// seen) as routes and waypoints.</summary>
    /// <exception cref="System.Xml.XmlException">The file is not
    /// well-formed.</exception>
    public static ImportResult ParseGpx(string xml)
    {
        var file = GpxFile.Parse(xml);
        var routes = new List<ImportedRoute>();
        var waypoints = new List<ImportedWaypoint>();
        var unusable = new List<UnusableItem>();
        // OnaPlotter's own export writes each rtept's point name and
        // description as stored (see ResourceExporter.RouteGpx); read
        // them back as such instead of as foreign free text.
        bool ownExport = file.Creator == ResourceExporter.GpxCreator;

        foreach (var rte in file.Routes)
        {
            var points = rte.Points;
            string name = rte.Name ?? "Imported route";
            if (points.Exists(p => p.LatLon is null)) unusable.Add(new($"route '{name}'", PointOffChart));
            // GPX writers occasionally emit empty rte elements as
            // header/metadata stubs.
            else if (points.Count == 1) unusable.Add(new($"route '{name}'", TooShort));
            else if (points.Count >= 2)
            {
                var coords = points.ConvertAll(p => p.LatLon!);
                ChartPosition.JoinAcrossAntimeridian(coords);
                routes.Add(new ImportedRoute(name, rte.Description, [.. coords], GpxPointMeta(points, ownExport)));
            }
        }

        // Tracks: many planners (e.g. Waterway Guide) export a passage
        // as a <trk> rather than a <rte>. Each <trk> becomes one route,
        // its <trkseg>s joined in order (a segment break - GPS outage -
        // becomes a straight leg), thinned with the same RDP pass
        // History's "Save as route" uses: a raw track carries hundreds
        // of points, far too many for a navigable route.
        // Only used when the file yielded no usable route: exporters
        // that write both usually describe the same passage twice and
        // the <rte> is the intent. Tracks skipped that way are counted
        // so the import toast can say so instead of dropping silently.
        int ignoredTracks = 0, lostFixes = 0;
        bool useTracks = routes.Count == 0;
        foreach (var trk in file.Tracks)
        {
            string name = trk.Name ?? "Imported track";
            var coords = new List<double[]>(trk.Points.Count);
            foreach (var trkpt in trk.Points)
                if (trkpt.LatLon is { } fix) coords.Add(fix);
            if (coords.Count < 2)
            {
                if (trk.Points.Count > 0) unusable.Add(new($"track '{name}'", TooShort));
                continue;
            }
            if (!useTracks) { ignoredTracks++; continue; }
            lostFixes += trk.Points.Count - coords.Count;
            ChartPosition.JoinAcrossAntimeridian(coords);
            coords = RouteSimplify.Rdp(coords, RouteSimplify.TrackToRouteToleranceMeters);
            routes.Add(new ImportedRoute(name, trk.Description, [.. coords]));
        }

        foreach (var wpt in file.Waypoints)
        {
            if (wpt.LatLon is not [var lat, var lon])
            {
                unusable.Add(new($"waypoint '{wpt.Name ?? "Imported waypoint"}'", OffChart));
                continue;
            }
            var description = wpt.Description
                ?? (PredictWindRoutePoint.TryDescribe(wpt.Name, out var decoded) ? decoded : null);
            waypoints.Add(new ImportedWaypoint(wpt.Name ?? "Imported waypoint", description, lat, lon));
        }

        return new ImportResult(routes, waypoints, [], [], unusable)
        {
            IgnoredTracks = ignoredTracks,
            LostTrackFixes = lostFixes,
        };
    }

    // The coordinatesMeta of a GPX route, one entry per point; null when no
    // point has a name or description. An own export is read as stored.
    private static RoutePointMeta?[]? GpxPointMeta(List<GpxPoint> points, bool ownExport)
    {
        var meta = new RoutePointMeta?[points.Count];
        bool any = false;
        for (int i = 0; i < meta.Length; i++)
        {
            var point = points[i];
            meta[i] = ownExport
                ? StoredPointMeta(point.Name, point.Description)
                : RoutePointMetaFromGpx(point.Name, point.Description);
            any |= meta[i] is not null;
        }
        return any ? meta : null;
    }

    /// <summary>
    /// Builds the coordinatesMeta entry for one GPX route point. The GPX
    /// <c>name</c> never becomes the point name: it is free text (e.g.
    /// PredictWind's "20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009"),
    /// while the point name is an NMEA waypoint id that must stay short
    /// and comma-free (see <see cref="RoutePointNames"/>). The name goes
    /// into the description instead, decoded when it is a PredictWind
    /// forecast name, followed by the GPX <c>desc</c> when that adds
    /// something. A bare number as name ("WP3", "003": planners that
    /// number their points) says nothing the chart's own numbering
    /// doesn't, so it counts as no name; a file whose points carry only
    /// such names imports exactly as one without names. Null when the
    /// point has neither.
    /// <code>
    /// name "20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009"
    ///   -> "2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa"
    /// name "Buoy A", desc "red can" -> "Buoy A · red can"
    /// desc "red can"                -> "red can"
    /// name "WP3" / "003"            -> null
    /// name "003", desc "Buoy A"     -> "Buoy A"
    /// </code>
    /// </summary>
    private static RoutePointMeta? RoutePointMetaFromGpx(string? name, string? desc)
    {
        if (name is not null && IsPointNumber(name))
        {
            if (desc == name) desc = null;
            name = null;
        }
        if (name is null) return desc is null ? null : new RoutePointMeta(null, desc);
        var text = PredictWindRoutePoint.TryDescribe(name, out var decoded) ? decoded : name;
        if (desc is not null && desc != name) text += " · " + desc;
        return new RoutePointMeta(null, text);
    }

    /// <summary>
    /// Point meta from a file that carries stored point names and
    /// descriptions (OnaPlotter's own GPX export, a GeoJSON route's
    /// <c>coordinatesMeta</c>). The description is taken verbatim: an
    /// own export carries it already decoded, so it is not decoded
    /// again. A generic name (WP3) is dropped; other names, a bare number
    /// like "003" included, are kept, since OnaPlotter stored them as
    /// written. A name that
    /// would not survive as a waypoint id unchanged (too long, NMEA
    /// reserved or non-ASCII characters, see
    /// <see cref="RoutePointNames.IsSafe"/>) is read like a foreign GPX
    /// name instead, so its full text lands in the description rather
    /// than only as a cut-down id.
    /// <code>
    /// ("Buoy A", "red can")                            -> ("Buoy A", "red can")
    /// ("20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009", null)
    ///   -> (null, "2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa")
    /// ("Buoy, A", "red can")                           -> (null, "Buoy, A · red can")
    /// </code>
    /// </summary>
    private static RoutePointMeta? StoredPointMeta(string? name, string? desc)
    {
        // Only the generic WPn is dropped: a stored name such as "003" was
        // kept by RoutePointNames.Resolve when it was saved, so it is the
        // point's real name (unlike in a foreign GPX, see IsPointNumber).
        if (RoutePointNames.IsGeneric(name)) name = null;
        if (name is not null && !RoutePointNames.IsSafe(name)) return RoutePointMetaFromGpx(name, desc);
        return name is null && desc is null ? null : new RoutePointMeta(name, desc);
    }

    // "WP3", "wp12", "003", "7": a point number, not a description.
    private static bool IsPointNumber(string name) =>
        RoutePointNames.IsGeneric(name) || name.All(char.IsAsciiDigit);

    /// <summary>
    /// Reads one GPX <c>lat</c> / <c>lon</c> attribute value. Invariant
    /// culture first; a value written with a decimal comma (PredictWind
    /// Offshore on a device set to a German / Swiss region writes
    /// <c>lat="32,23809"</c>) is accepted only when the whole value is
    /// digits-comma-digits, so thousands separators, exponents and text
    /// never slip through. Values outside [-limit, limit], NaN and
    /// infinities are rejected: a point off the globe is never a usable
    /// waypoint.
    /// <code>
    /// "32.23809"  -> 32.23809   (GPX as specified)
    /// "32,23809"  -> 32.23809   (decimal comma)
    /// " -80,6 "   -> -80.6
    /// "1,234,5"   -> rejected   (more than one comma)
    /// "3,2E1"     -> rejected   (comma form takes digits only)
    /// "95"        -> rejected   (limit 90)
    /// </code>
    /// </summary>
    internal static bool TryParseGpxCoordinate(string? raw, double limit, out double value)
    {
        value = 0;
        if (raw is null) return false;
        var inv = CultureInfo.InvariantCulture;
        if (!double.TryParse(raw, NumberStyles.Float, inv, out value))
        {
            if (!NumberText.IsDecimalComma(raw)
                || !double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, inv, out value))
                return false;
        }
        return value >= -limit && value <= limit;
    }

    // ---------------- GeoJSON -------------------------------------

    public static ImportResult ParseGeoJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var routes = new List<ImportedRoute>();
        var waypoints = new List<ImportedWaypoint>();
        var notes = new List<ImportedNote>();
        var regions = new List<ImportedRegion>();
        var unusable = new List<UnusableItem>();

        var root = doc.RootElement;
        // Accept both:
        //   { type: "FeatureCollection", features: [ ... ] }
        //   { type: "Feature", ... }     <- single feature
        //   [ ... ]                      <- bare array of features
        if (root.ValueKind == JsonValueKind.Object
            && ReadString(root, "type") == "FeatureCollection"
            && root.Field("features") is { ValueKind: JsonValueKind.Array } feats)
        {
            foreach (var f in feats.EnumerateArray())
                Dispatch(f, routes, waypoints, notes, regions, unusable);
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            Dispatch(root, routes, waypoints, notes, regions, unusable);
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in root.EnumerateArray())
                Dispatch(f, routes, waypoints, notes, regions, unusable);
        }
        else
        {
            throw new FormatException(
                "GeoJSON root must be a Feature, FeatureCollection, or array of Features.");
        }

        return new ImportResult(routes, waypoints, notes, regions, unusable);
    }

    private static void Dispatch(
        JsonElement feature,
        List<ImportedRoute> routes,
        List<ImportedWaypoint> waypoints,
        List<ImportedNote> notes,
        List<ImportedRegion> regions,
        List<UnusableItem> unusable)
    {
        var geom = feature.Field("geometry");
        var props = feature.Field("properties");
        var coords = geom.Field("coordinates");
        var name = ReadString(props, "name");
        var title = ReadString(props, "title");
        var description = ReadString(props, "description");

        switch (ReadString(geom, "type"))
        {
            case "LineString":
                {
                    name ??= "Imported route";
                    var line = coords.ToLineString();
                    if (coords.ValueKind != JsonValueKind.Array || line.Length < coords.GetArrayLength())
                        unusable.Add(new($"route '{name}'", PointOffChart));
                    else if (line.Length < 2)
                        unusable.Add(new($"route '{name}'", TooShort));
                    else
                    {
                        ChartPosition.JoinAcrossAntimeridian(line);
                        routes.Add(new ImportedRoute(name, description, line, GeoJsonPointMeta(props, line.Length)));
                    }
                    return;
                }
            case "Point":
                {
                    // A title -> Note, also a blank one without a name, as
                    // ResourceExporter.NoteGeoJson writes an untitled note.
                    // Name -> Waypoint. Both -> prefer Note (the more
                    // specific shape; SignalK Notes carry both fields).
                    if (title is null && name is null && props.Field("title").TextOrNull() is not null)
                        title = "Imported note";
                    name ??= "Imported waypoint";
                    if (coords.ToLatLonPoint() is not { } at)
                        unusable.Add(new(title is null ? $"waypoint '{name}'" : $"note '{title}'", OffChart));
                    else if (title is not null)
                        notes.Add(new ImportedNote(title, description, at.Latitude, at.Longitude));
                    else
                        waypoints.Add(new ImportedWaypoint(name, description, at.Latitude, at.Longitude));
                    return;
                }
            case ("Polygon" or "MultiPolygon") and var type:
                {
                    // The outer rings; holes are left out (matches
                    // ResourceExporter, which also drops holes).
                    name ??= "Imported region";
                    var rings = RegionRing.ExtractOuterRings(coords, type, out var unread);
                    int flawed = rings.Count == 0 ? Math.Max(unread.Count, 1) : unread.Count;
                    // Listed once, the toast counts and names items.
                    if (flawed > 0)
                        unusable.Add(new($"region '{name}'", flawed == 1
                            ? "its outline is not one the chart can show"
                            : $"{flawed} of its outlines are not ones the chart can show"));
                    bool isHazard = props.IsMarkedHazard();
                    for (int i = 0; i < rings.Count; i++)
                    {
                        // Suffix multi-polygon shards "<name> 2", "<name> 3"
                        // so the helm sees them as distinct rows in the
                        // Resources list. Single Polygon -> no suffix.
                        var ring = rings[i];
                        regions.Add(new ImportedRegion(i == 0 ? name : $"{name} {i + 1}", description,
                            ring[..PolygonGeometry.OpenLength(ring)], isHazard));
                    }
                    return;
                }
            // Not worth failing the whole import for (e.g. a
            // GeometryCollection or a MultiLineString).
            case var other:
                unusable.Add(new($"'{title ?? name ?? "unnamed"}'", other is null
                    ? "it has no place on the chart"
                    : $"a {other} cannot be imported"));
                return;
        }
    }

    /// <summary>
    /// A GeoJSON route's <c>properties.coordinatesMeta</c> (Signal K's
    /// per-point <c>{ name, description }</c>, also what
    /// <see cref="ResourceExporter.RouteGeoJson"/> writes) lined up with
    /// the points. Read leniently: an array that isn't one entry per
    /// point is ignored rather than risk pinning a description to
    /// the wrong point, and malformed entries read as null. Names and
    /// descriptions are trimmed and read by <see cref="StoredPointMeta"/>.
    /// Null when nothing usable is left.
    /// <code>
    /// coordinates [[1,2], [5,6]], coordinatesMeta [{name:"WP1"}, {name:"Buoy A", description:"red can"}]
    ///   -> [null, ("Buoy A", "red can")]
    /// </code>
    /// </summary>
    private static RoutePointMeta?[]? GeoJsonPointMeta(JsonElement props, int points)
    {
        var meta = RoutePointMeta.ReadArray(props.Field("coordinatesMeta"));
        if (meta is null || meta.Length != points) return null;
        var result = new RoutePointMeta?[points];
        bool any = false;
        for (int i = 0; i < points; i++)
        {
            var entry = meta[i];
            result[i] = StoredPointMeta(Trimmed(entry?.Name), Trimmed(entry?.Description));
            any |= result[i] is not null;
        }
        return any ? result : null;

        static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static string? ReadString(JsonElement props, string key)
    {
        var s = props.Field(key).TextOrNull();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }
}

public enum ImportFormat { Gpx, GeoJson }

/// <summary>An imported route. <paramref name="PointMeta"/> is parallel
/// to <paramref name="CoordsLatLon"/> (entries may be null) and is null
/// when the source carried no per-point name or description.</summary>
public sealed record ImportedRoute(string Name, string? Description, double[][] CoordsLatLon,
    RoutePointMeta?[]? PointMeta = null);
public sealed record ImportedWaypoint(string Name, string? Description, double Lat, double Lon);
public sealed record ImportedNote(string Title, string? Description, double Lat, double Lon);
public sealed record ImportedRegion(string Name, string? Description, double[][] RingLatLon, bool IsHazard = false);

/// <summary>What the file has but cannot be imported, and why, for the helm:
/// <c>("route 'Home'", "it has fewer than 2 points on the chart")</c>.</summary>
public sealed record UnusableItem(string Item, string Reason);

public sealed record ImportResult(
    IReadOnlyList<ImportedRoute> Routes,
    IReadOnlyList<ImportedWaypoint> Waypoints,
    IReadOnlyList<ImportedNote> Notes,
    IReadOnlyList<ImportedRegion> Regions,
    IReadOnlyList<UnusableItem> Unusable)
{
    public int TotalCount => Routes.Count + Waypoints.Count + Notes.Count + Regions.Count;

    /// <summary>GPX tracks not imported because the file already had
    /// usable routes; surfaced in the import toast.</summary>
    public int IgnoredTracks { get; init; }

    /// <summary>Fixes the imported tracks go on without, as they are not on
    /// the chart; surfaced in the import toast.</summary>
    public int LostTrackFixes { get; init; }
}

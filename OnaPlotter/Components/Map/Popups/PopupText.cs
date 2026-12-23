using System.Globalization;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Components.Map.Popups;

/// <summary>
/// The texts the chart popups print, as the Leaflet popup builders print
/// them (<c>aisLayer.js</c>, <c>ownBoatPopup.js</c>, <c>waypointLayer.js</c>,
/// <c>noteLayer.js</c>, <c>regionLayer.js</c>, <c>marinePoiLayer.js</c>), so
/// both engines' popups read alike. Positions come from
/// <see cref="Utilities.Format.LatLonDms"/>, the one formatter both share.
/// Invariant culture throughout; local times in the given zone.
/// </summary>
public static class PopupText
{
    /// <summary>The dash of a missing number (<c>'--'</c>).</summary>
    public const string Missing = "--";

    /// <summary>The dash of a missing date (<c>'—'</c>).</summary>
    public const string MissingDate = "—";

    private static readonly string[] Days = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    /// <summary><c>n.toFixed(d)</c>, or <see cref="Missing"/> for none.
    /// Example: (12.345, 1) gives "12.3"; (null, 2) gives "--".</summary>
    public static string Fixed(double? n, int digits) =>
        n is double v ? v.ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) : Missing;

    /// <summary>The signalk-flags image of an MMSI on the server at
    /// <paramref name="baseUrl"/> (trailing slashes dropped, as
    /// <c>setSignalKBaseUrl</c>; none is the app's own origin).</summary>
    public static string FlagUrl(string? baseUrl, string mmsi) =>
        $"{(baseUrl ?? "").TrimEnd('/')}/signalk/v2/api/resources/flags/mmsi/{Uri.EscapeDataString(mmsi)}";

    /// <summary>The MarineTraffic page of an MMSI.</summary>
    public static string MarineTrafficUrl(string mmsi) => $"https://www.marinetraffic.com/en/ais/details/ships/mmsi:{mmsi}";

    /// <summary>The VesselFinder search for an MMSI (its search takes
    /// <c>?name=</c> for MMSIs too).</summary>
    public static string VesselFinderUrl(string mmsi) => $"https://www.vesselfinder.com/vessels?name={mmsi}";

    /// <summary>An ISO 8601 instant, or null when missing or unreadable.
    /// Signal K's timestamps are UTC, so one without an offset is read as UTC;
    /// the Leaflet popups' <c>new Date()</c> reads it as local time, hours
    /// off.</summary>
    public static DateTimeOffset? ParseInstant(string? iso) =>
        !string.IsNullOrEmpty(iso)
        && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

    /// <summary><c>localHhMm</c>: an instant as the helm's 24 h "HH:mm",
    /// or null. Example: "2026-05-17T11:42:13Z" in UTC+2 gives "13:42".</summary>
    public static string? LocalHhMm(string? iso, TimeZoneInfo zone) =>
        ParseInstant(iso) is { } at ? TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture) : null;

    /// <summary><c>formatAgo</c>: "12 s ago", "3 min ago", "2 h 5 min ago",
    /// or null for a missing or negative age (clock skew).</summary>
    public static string? Ago(double? ageSeconds)
    {
        if (ageSeconds is not double s || !double.IsFinite(s) || s < 0) return null;
        if (s < 60) return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(s, MidpointRounding.AwayFromZero)} s ago");
        long m = (long)Math.Floor(s / 60);
        if (m < 60) return string.Create(CultureInfo.InvariantCulture, $"{m} min ago");
        long h = m / 60;
        return string.Create(CultureInfo.InvariantCulture, $"{h} h {m - h * 60} min ago");
    }

    /// <summary>The AIS popup's "Last" cell (<c>formatLastAisSeenRow</c>):
    /// "13:42 (3 min ago)", or one half when the other is unknown; null for
    /// neither (no row).</summary>
    public static string? LastSeen(string? lastAisSeenIso, DateTimeOffset now, TimeZoneInfo zone)
    {
        string? hhmm = LocalHhMm(lastAisSeenIso, zone);
        string? ago = ParseInstant(lastAisSeenIso) is { } at ? Ago((now - at).TotalSeconds) : null;
        if (hhmm is null && ago is null) return null;
        return hhmm is not null && ago is not null ? $"{hhmm} ({ago})" : hhmm ?? ago;
    }

    /// <summary>A waypoint's or note's creation (<c>formatCreatedAt</c>), the
    /// helm's local time: "Sun 2026-05-17 13:42", or "—".</summary>
    public static string CreatedLocal(string? iso, TimeZoneInfo zone)
    {
        if (ParseInstant(iso) is not { } at) return MissingDate;
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return Days[(int)local.DayOfWeek] + " " + local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>A region's creation (<c>regionLayer.js</c>
    /// <c>formatCreatedAt</c>), in UTC: "2026-04-01 14:32 UTC", or null.</summary>
    public static string? CreatedUtc(string? iso) =>
        ParseInstant(iso) is { } at ? at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC" : null;

    /// <summary>A region's area (<c>formatArea</c>): "1,234 m²" under a
    /// hectare, "2.4 ha" under a square kilometre, then "3.21 km²".</summary>
    public static string Area(double sqm)
    {
        if (sqm < 10_000) return Math.Round(sqm, MidpointRounding.AwayFromZero).ToString("#,0", CultureInfo.InvariantCulture) + " m²";
        if (sqm < 1_000_000) return (sqm / 10_000).ToString("F1", CultureInfo.InvariantCulture) + " ha";
        return (sqm / 1_000_000).ToString("F2", CultureInfo.InvariantCulture) + " km²";
    }

    /// <summary>A region's place (<c>formatCoords</c>): a circle's
    /// "47.40000, 8.55000  r 250 m", else a polygon's centroid and vertex
    /// count "47.40000, 8.55000, 5 vertices"; null for neither.</summary>
    public static string? RegionCoords(double? centerLat, double? centerLon, double? radiusMeters,
        double? centroidLat, double? centroidLon, int vertexCount)
    {
        var c = CultureInfo.InvariantCulture;
        if (centerLat is double la && centerLon is double lo && radiusMeters is double r)
            return string.Create(c, $"{la:F5}, {lo:F5}  r {Math.Round(r, MidpointRounding.AwayFromZero):0} m");
        if (centroidLat is double cla && centroidLon is double clo)
            return string.Create(c, $"{cla:F5}, {clo:F5}") + (vertexCount != 0 ? string.Create(c, $", {vertexCount} vertices") : "");
        return null;
    }

    /// <summary>The first <paramref name="length"/> characters of an id
    /// (<c>id.substring(0, n)</c>), the name of an unnamed resource.</summary>
    public static string Prefix(string id, int length) => id.Length <= length ? id : id[..length];

    /// <summary>The OSM tags a marine POI popup shows first, in order, with
    /// their labels (<c>POPUP_TAG_LABELS</c>).</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> PoiTagLabels =
    [
        ("operator", "Operator"),
        ("opening_hours", "Hours"),
        ("phone", "Phone"),
        ("contact:phone", "Phone"),
        ("vhf_channel", "VHF"),
        ("fuel:diesel", "Diesel"),
        ("fuel:petrol", "Petrol"),
        ("capacity", "Berths"),
        ("depth", "Depth"),
        ("fee", "Fee"),
    ];

    /// <summary>A POI's labelled tag rows, in <see cref="PoiTagLabels"/>
    /// order, the empty ones left out.</summary>
    public static IEnumerable<(string Label, string Value)> PoiRows(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null) yield break;
        foreach (var (key, label) in PoiTagLabels)
            if (tags.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value)) yield return (label, value);
    }

    /// <summary>A POI's website (<c>website</c>, else <c>contact:website</c>)
    /// when it is an http(s) URL (<c>safeWebsiteUrl</c>), trimmed; else
    /// null, so a "javascript:" value never becomes a link.</summary>
    public static string? PoiWebsite(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null) return null;
        string raw = tags.TryGetValue("website", out var w) && !string.IsNullOrEmpty(w) ? w
            : tags.TryGetValue("contact:website", out var cw) && !string.IsNullOrEmpty(cw) ? cw : "";
        string url = raw.Trim();
        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : null;
    }

    /// <summary>The OSM page of a POI id ("n123" a node, "w456" a way, "r789"
    /// a relation), or null for another id.</summary>
    public static string? OsmUrl(string? id)
    {
        if (id is null || id.Length < 2) return null;
        string? type = id[0] switch { 'n' => "node", 'w' => "way", 'r' => "relation", _ => null };
        return type is null ? null : $"https://www.openstreetmap.org/{type}/{id[1..]}";
    }

    /// <summary>The POI popup's title and subtitle: its name over its
    /// category, or the category alone.</summary>
    public static (string Title, string? Subtitle) PoiTitle(MarinePoiPayload poi) =>
        string.IsNullOrEmpty(poi.Name) ? (poi.Category.ToString(), null) : (poi.Name, poi.Category.ToString());
}

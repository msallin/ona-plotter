using OnaPlotter.Models;

namespace OnaPlotter.Services.Pois;

/// <summary>
/// Pure parser turning an <see cref="OverpassResponse"/> into a
/// <see cref="MarinePoi"/> array. No I/O; what an element is, is said by
/// <see cref="MarinePoiTagRules"/>.
///
/// <para>One element produces zero or one POI: zero when the element
/// lacks a coordinate (a way without <c>out center</c> - shouldn't
/// happen given the query, defensive against schema drift) or its
/// tags don't match any category; one otherwise, with all the categories
/// it matches.</para>
/// </summary>
public static class OverpassResponseParser
{
    /// <summary>
    /// Walk every element, extract a POI when classification + coords
    /// succeed. Caller passes <paramref name="now"/> so tests can pin
    /// the LastSeenUtc; production wires through <see cref="TimeProvider"/>.
    /// </summary>
    public static IReadOnlyList<MarinePoi> Parse(OverpassResponse? response, DateTime now)
    {
        if (response?.Elements is null || response.Elements.Length == 0) return [];
        var pois = new List<MarinePoi>(response.Elements.Length);
        foreach (var el in response.Elements)
        {
            var poi = TryMapElement(el, now);
            if (poi is not null) pois.Add(poi);
        }
        return pois;
    }

    /// <summary>Classify by tags + extract coordinates. Returns null
    /// when the element is unmappable.</summary>
    internal static MarinePoi? TryMapElement(OverpassElement? el, DateTime now)
    {
        if (el is null) return null;
        if (el.Id == 0) return null;

        // Coordinate: nodes have direct lat/lon; ways/relations have
        // them under .center (because the query uses `out center`).
        // Either path is acceptable; the helm renders a marker either
        // way and doesn't see the difference.
        double? lat = el.Lat ?? el.Center?.Lat;
        double? lon = el.Lon ?? el.Center?.Lon;
        if (lat is null || lon is null) return null;
        if (!double.IsFinite(lat.Value) || !double.IsFinite(lon.Value)) return null;
        if (lat.Value < -90 || lat.Value > 90) return null;
        if (lon.Value < -180 || lon.Value > 180) return null;

        if (el.Tags is null || el.Tags.Count == 0) return null;
        var categories = MarinePoiTagRules.CategoriesOf(el.Tags);
        if (categories.Length == 0) return null;

        var typePrefix = el.Type switch
        {
            "node" => "n",
            "way" => "w",
            "relation" => "r",
            _ => null,
        };
        if (typePrefix is null) return null;

        var id = typePrefix + el.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var name = el.Tags.TryGetValue("name", out var n) && !string.IsNullOrWhiteSpace(n)
            ? n
            : null;

        return new MarinePoi(
            Id: id,
            Lat: lat.Value,
            Lon: lon.Value,
            Categories: categories,
            Name: name,
            Tags: ProjectPopupTags(el.Tags),
            LastSeenUtc: now);
    }

    /// <summary>
    /// Subset of OSM tags we keep for the popup. Drops editor-only
    /// metadata (uid, source, addr:* unless useful) so the
    /// localStorage cache stays compact.
    /// <para>OSM tag schema documentation:
    /// <c>https://wiki.openstreetmap.org/wiki/Map_features</c>.</para>
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ProjectPopupTags(IReadOnlyDictionary<string, string> tags)
    {
        var keep = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in PopupTagKeys)
        {
            if (tags.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v))
            {
                keep[key] = v;
            }
        }
        // seamark:* sub-tags carry per-feature detail (mooring number,
        // depth, water access) that's useful in the popup but doesn't
        // fit in a hand-curated whitelist. Walk every key for the
        // prefix and keep the lot. Cap at 8 entries so a malformed
        // OSM element with 200 seamark sub-tags can't blow up the
        // localStorage entry. The existing keys above (e.g.
        // seamark:type) won't double-add because Dictionary.set just
        // overwrites with the same value.
        int seamarkCount = 0;
        foreach (var (k, v) in tags)
        {
            if (k.StartsWith("seamark:", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(v))
            {
                if (++seamarkCount > 8) break;
                keep[k] = v;
            }
        }
        return keep;
    }

    /// <summary>
    /// Whitelist of OSM tags we surface in the popup. Stable list so
    /// the cached entries' shape stays predictable across versions;
    /// adding a key here is a localStorage-cache schema bump (a new
    /// version in <see cref="MarinePoiCache.StorageKey"/>).
    /// </summary>
    private static readonly string[] PopupTagKeys =
    [
        "name",
        "name:en",
        "operator",
        "opening_hours",
        "website",
        "contact:website",
        "phone",
        "contact:phone",
        "fee",
        "amenity",
        "leisure",
        "shop",
        "man_made",
        "harbour",
        "mooring",
        "boat",
        "fuel:diesel",
        "fuel:petrol",
        "vhf_channel",
        "capacity",
        "depth",
    ];
}

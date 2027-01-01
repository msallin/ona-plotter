using System.Globalization;
using System.Text;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Draws once what both the OSM marine services and Crow's Nest have. When in
/// doubt it shows two marks, and a hazard takes no part: it is never hidden.
/// <list type="number">
/// <item>The same OSM object (<c>openseamap-way_456</c> and <c>w456</c>): the
/// OSM POI is drawn. Both come from the same tags.</item>
/// <item>The same place from other data, a marina beside a marina or harbour, a
/// boat ramp beside a slipway: both named, the names equal and at most
/// <see cref="SameNameMeters"/> apart, or one unnamed and at most
/// <see cref="UnnamedMeters"/> apart. One to one, and the Crow's Nest mark is
/// drawn with the OSM POI as its twin. A point outside the view takes no part:
/// its mark would take the POI off the screen.</item>
/// </list>
/// </summary>
internal static class CrowsNestMerge
{
    // Measured over real data of two areas: the same name was up to 251 m
    // apart, an unnamed true match up to 20 m, a doubtful one from 58 m.
    internal const double SameNameMeters = 500;
    internal const double UnnamedMeters = 50;

    public static (MarinePoiPayload[] Osm, CrowsNestMark[] CrowsNest) Merge(MarinePoiPayload[] osm, CrowsNestPoint[] points,
        GeoBounds? view = null)
    {
        if (points.Length == 0) return (osm, []);
        if (osm.Length == 0) return (osm, Array.ConvertAll(points, static p => new CrowsNestMark(p, null)));

        var osmById = new Dictionary<string, int>(osm.Length, StringComparer.Ordinal);
        for (int i = 0; i < osm.Length; i++) osmById[osm[i].Id] = i;

        // Of the OSM POIs: taken by a point. Of the points: not drawn at all.
        var taken = new bool[osm.Length];
        var dropped = new bool[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            if (points[i].Type == CrowsNestType.Hazard || OsmIdOf(points[i].Id) is not { } id
                || !osmById.TryGetValue(id, out int same)) continue;
            taken[same] = true;
            dropped[i] = true;
        }

        var twins = new MarinePoiPayload?[points.Length];
        var paired = new bool[osm.Length];
        foreach (var (point, poi) in Pairs(osm, points, taken, dropped, view))
        {
            if (twins[point] is not null || paired[poi]) continue;
            twins[point] = osm[poi];
            paired[poi] = true;
        }

        var marks = new List<CrowsNestMark>(points.Length);
        for (int i = 0; i < points.Length; i++)
            if (!dropped[i]) marks.Add(new CrowsNestMark(points[i], twins[i]));
        var kept = Array.Exists(paired, static p => p) ? osm.Where((_, i) => !paired[i]).ToArray() : osm;
        return (kept, [.. marks]);
    }

    // Every pair that may be one place, the best first: same name, then the
    // nearest, then by id, so that the result is stable.
    private static IEnumerable<(int Point, int Poi)> Pairs(MarinePoiPayload[] osm, CrowsNestPoint[] points,
        bool[] taken, bool[] dropped, GeoBounds? view)
    {
        var candidates = new List<(double Lat, int Index, string? Name)>();
        for (int i = 0; i < osm.Length; i++)
            if (!taken[i] && osm[i].Category is MarinePoiCategory.Marina or MarinePoiCategory.Harbour or MarinePoiCategory.Slipway)
                candidates.Add((osm[i].Lat, i, Normalise(osm[i].Name)));
        candidates.Sort(static (a, b) => a.Lat.CompareTo(b.Lat));

        var pairs = new List<(bool Unnamed, double Meters, int Point, int Poi)>();
        const double reach = SameNameMeters / GeoMath.MetersPerDegree;
        for (int i = 0; i < points.Length && candidates.Count > 0; i++)
        {
            var point = points[i];
            if (dropped[i] || point.Type is not (CrowsNestType.Marina or CrowsNestType.BoatRamp)) continue;
            if (view is { } shown && !(point.Lat >= shown.South && point.Lat <= shown.North
                && ChartPosition.LongitudesOverlap(shown.West, shown.East, point.Lon, point.Lon))) continue;
            string? name = Normalise(point.Name);
            for (int c = FirstAtLeast(candidates, point.Lat - reach);
                 c < candidates.Count && candidates[c].Lat <= point.Lat + reach; c++)
            {
                var (_, index, other) = candidates[c];
                var poi = osm[index];
                bool sameKind = point.Type == CrowsNestType.BoatRamp
                    ? poi.Category == MarinePoiCategory.Slipway
                    : poi.Category is MarinePoiCategory.Marina or MarinePoiCategory.Harbour;
                if (!sameKind) continue;
                bool unnamed = name is null || other is null;
                if (!unnamed && name != other) continue;
                double meters = GeoMath.HaversineMeters(point.Lat, point.Lon, poi.Lat, poi.Lon);
                if (meters <= (unnamed ? UnnamedMeters : SameNameMeters)) pairs.Add((unnamed, meters, i, index));
            }
        }
        pairs.Sort((a, b) =>
        {
            int order = a.Unnamed.CompareTo(b.Unnamed);
            if (order == 0) order = a.Meters.CompareTo(b.Meters);
            if (order == 0) order = string.CompareOrdinal(points[a.Point].Id, points[b.Point].Id);
            return order != 0 ? order : string.CompareOrdinal(osm[a.Poi].Id, osm[b.Poi].Id);
        });
        return pairs.Select(static p => (p.Point, p.Poi));
    }

    private static int FirstAtLeast(List<(double Lat, int Index, string? Name)> sorted, double lat)
    {
        int low = 0, high = sorted.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (sorted[mid].Lat < lat) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    // "openseamap-way_456" -> "w456", as the OSM POIs are called; null for
    // what is no OSM object.
    private static string? OsmIdOf(string id)
    {
        const string prefix = "openseamap-";
        if (!id.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = id.AsSpan(prefix.Length);
        int bar = rest.IndexOf('_');
        if (bar < 0) return null;
        var type = rest[..bar];
        char? letter = type is "node" ? 'n' : type is "way" ? 'w' : type is "relation" ? 'r' : null;
        return letter is { } l ? $"{l}{rest[(bar + 1)..]}" : null;
    }

    // "St. Mary's Marina" -> "st marys"; null for a name with nothing left.
    private static string? Normalise(string? name)
    {
        if (name is null) return null;
        var text = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (c is '\'' or '\u2018' or '\u2019' or '\u02BC') continue;
            text.Append(char.IsLetterOrDigit(c) || char.IsSurrogate(c) || CharUnicodeInfo.GetUnicodeCategory(c)
                is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                ? char.ToLowerInvariant(c)
                : ' ');
        }
        var words = text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(static w => w != "marina");
        string joined = string.Join(' ', words);
        return joined.Length > 0 ? joined : null;
    }
}

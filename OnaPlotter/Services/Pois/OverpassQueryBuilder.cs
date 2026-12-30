using System.Globalization;
using System.Text;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Pois;

/// <summary>
/// Pure builder for the Overpass QL query string. Takes a bbox and a
/// set of enabled <see cref="MarinePoiCategory"/> values, emits a
/// single Overpass request that unions the matching tag filters and
/// returns each match's center + tags.
///
/// <para>No HTTP and no I/O.</para>
///
/// <para>Bbox parameter order in Overpass QL is
/// <c>(south, west, north, east)</c>, NOT <c>(west, south, east, north)</c>
/// like GeoJSON.</para>
/// </summary>
public static class OverpassQueryBuilder
{
    /// <summary>Server-side timeout in seconds: Overpass gives up at this
    /// time; <see cref="OverpassPoiService.CallTimeout"/> is longer, so that its
    /// answer still arrives.</summary>
    public const int ServerTimeoutSeconds = 25;

    /// <summary>Result-size cap (bytes). Public Overpass instances cap
    /// at 256 MB; we ask for 16 MB which is plenty for any practical
    /// chart bbox (a Greek archipelago zoomed-out worst-case is a few
    /// hundred KB).</summary>
    public const int MaxResultBytes = 16 * 1024 * 1024;

    /// <summary>Build the Overpass QL query for the given bbox and
    /// category set. Returns null when no categories are requested
    /// (caller should not fire an empty query against the public
    /// endpoint - it'd return everything that happens to match
    /// no filter, which is "nothing", but it still costs a round
    /// trip).</summary>
    /// <param name="south">South bound.</param>
    /// <param name="west">West bound.</param>
    /// <param name="north">North bound.</param>
    /// <param name="east">East bound.</param>
    /// <param name="categories">Enabled categories. Empty -> null
    /// return. Enum order, so the same set gives the same query.</param>
    public static string? Build(
        double south, double west, double north, double east,
        IReadOnlySet<MarinePoiCategory> categories)
    {
        if (categories.Count == 0) return null;

        // Overpass takes no longitude past 180; west > east is across it.
        west = ChartPosition.WithinHalfTurn(west);
        east = ChartPosition.WithinHalfTurn(east);
        var bbox = string.Create(CultureInfo.InvariantCulture,
            $"{south:F6},{west:F6},{north:F6},{east:F6}");

        var sb = new StringBuilder(2048);
        sb.Append("[out:json][timeout:");
        sb.Append(ServerTimeoutSeconds);
        sb.Append("][maxsize:");
        sb.Append(MaxResultBytes);
        sb.Append("];(");
        foreach (var category in Enum.GetValues<MarinePoiCategory>())
        {
            if (!categories.Contains(category)) continue;
            foreach (var rule in MarinePoiTagRules.InPrecedence)
            {
                if (rule.Category == category) AppendRule(sb, rule, bbox);
            }
        }
        // out center: ways/relations get a synthetic center point so the
        // chart can draw every match as a single marker.
        // tags: include the OSM tag dict on every element so the popup
        // can show name / opening_hours / etc.
        sb.Append(");out center tags;");
        return sb.ToString();
    }

    /// <summary>One statement per kind of element, such as
    /// <c>way["amenity"="fuel"]["boat"="yes"](bbox);</c>.</summary>
    private static void AppendRule(StringBuilder sb, MarinePoiTagRule rule, string bbox)
    {
        foreach (var element in rule.Elements)
        {
            sb.Append(element);
            foreach (var (key, value, isPrefix) in rule.Tags)
            {
                sb.Append("[\"").Append(key).Append(isPrefix ? "\"~\"^" : "\"=\"").Append(value).Append("\"]");
            }
            sb.Append('(').Append(bbox).Append(");");
        }
    }
}

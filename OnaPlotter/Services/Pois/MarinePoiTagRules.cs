using OnaPlotter.Models;

namespace OnaPlotter.Services.Pois;

/// <summary>A tag that an element must have: exactly <paramref name="Value"/>,
/// or one that starts with it.</summary>
internal readonly record struct MarinePoiTag(string Key, string Value, bool IsPrefix = false)
{
    public bool IsOn(IReadOnlyDictionary<string, string> tags) =>
        tags.TryGetValue(Key, out var value)
        && (IsPrefix ? value.StartsWith(Value, StringComparison.Ordinal) : value == Value);
}

/// <summary>Elements with all of <paramref name="Tags"/> are of
/// <paramref name="Category"/>.</summary>
/// <param name="Category">What the element is.</param>
/// <param name="Elements">The kinds of element to ask Overpass for:
/// <c>node</c>, <c>way</c>, <c>relation</c>.</param>
/// <param name="Tags">All of them must be on the element.</param>
internal sealed record MarinePoiTagRule(
    MarinePoiCategory Category, string[] Elements, params MarinePoiTag[] Tags)
{
    public bool Matches(IReadOnlyDictionary<string, string> tags) => Array.TrueForAll(Tags, tag => tag.IsOn(tags));
}

/// <summary>
/// Which OpenStreetMap tags make a marine POI.
/// <see cref="OverpassQueryBuilder"/> asks for exactly these and
/// <see cref="OverpassResponseParser"/> reads the answer by them, so that
/// nothing is fetched and then dropped.
/// </summary>
internal static class MarinePoiTagRules
{
    private static readonly string[] NodeAndWay = ["node", "way"];

    /// <summary>The order is the precedence of the categories where an element
    /// is of several: the rare and specific before the broad. A marina on a
    /// pier is a marina, and any park has a water tap.</summary>
    public static readonly MarinePoiTagRule[] InPrecedence =
    [
        new(MarinePoiCategory.PumpOut, NodeAndWay, new MarinePoiTag("waste_disposal", "marine")),
        new(MarinePoiCategory.PumpOut, NodeAndWay, new MarinePoiTag("pumpout", "yes")),
        // Without boat=yes every road petrol station would come back. A marine
        // dock that lacks the tag is missed instead.
        new(MarinePoiCategory.Fuel, NodeAndWay, new MarinePoiTag("amenity", "fuel"), new MarinePoiTag("boat", "yes")),
        new(MarinePoiCategory.Chandlery, NodeAndWay, new MarinePoiTag("shop", "boat")),
        new(MarinePoiCategory.Chandlery, NodeAndWay, new MarinePoiTag("shop", "ship_chandler")),
        new(MarinePoiCategory.Slipway, NodeAndWay, new MarinePoiTag("leisure", "slipway")),
        new(MarinePoiCategory.Marina, ["node", "way", "relation"], new MarinePoiTag("leisure", "marina")),
        new(MarinePoiCategory.Harbour, NodeAndWay, new MarinePoiTag("harbour", "yes")),
        new(MarinePoiCategory.Harbour, NodeAndWay, new MarinePoiTag("seamark:type", "harbour")),
        new(MarinePoiCategory.Mooring, NodeAndWay, new MarinePoiTag("mooring", "yes")),
        // mooring, mooring_buoy, mooring_anchorage, ...
        new(MarinePoiCategory.Mooring, ["node"], new MarinePoiTag("seamark:type", "mooring", IsPrefix: true)),
        new(MarinePoiCategory.Pier, NodeAndWay, new MarinePoiTag("man_made", "pier")),
        new(MarinePoiCategory.DrinkingWater, NodeAndWay, new MarinePoiTag("amenity", "drinking_water")),
    ];

    /// <summary>All categories the tags match, in precedence; empty when it is
    /// no marine POI.</summary>
    public static MarinePoiCategory[] CategoriesOf(IReadOnlyDictionary<string, string> tags) =>
        [.. InPrecedence.Where(rule => rule.Matches(tags)).Select(rule => rule.Category).Distinct()];
}

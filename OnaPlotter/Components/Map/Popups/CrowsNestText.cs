using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map.Popups;

/// <summary>What one detail of a Crow's Nest point shows.</summary>
/// <param name="Href">The address of a value that is a link.</param>
public readonly record struct CrowsNestValue(string Text, string? Href = null);

/// <summary>The words of a Crow's Nest point. All it is given is third-party
/// text.</summary>
public static class CrowsNestText
{
    public static string TypeName(CrowsNestType type) => type switch
    {
        CrowsNestType.Marina => "Marina",
        CrowsNestType.BoatRamp => "Boat ramp",
        CrowsNestType.Anchorage => "Anchorage",
        CrowsNestType.Hazard => "Hazard",
        CrowsNestType.Business => "Business",
        CrowsNestType.Bridge => "Bridge",
        CrowsNestType.Lock => "Lock",
        CrowsNestType.Dam => "Dam",
        CrowsNestType.Ferry => "Ferry",
        CrowsNestType.Inlet => "Inlet",
        CrowsNestType.LocalKnowledge => "Local knowledge",
        CrowsNestType.Airport => "Airport",
        _ => "Other",
    };

    public static string Title(CrowsNestPoint point) =>
        string.IsNullOrWhiteSpace(point.Name) ? TypeName(point.Type) : point.Name;

    public static CrowsNestValue Of(string sectionId, CrowsNestItem item, UnitSystem units)
    {
        if (item.Flag is bool flag) return new(FlagText(sectionId, item.Label, flag));
        if (item.Number is double number)
        {
            return new(item.Kind switch
            {
                CrowsNestItemKind.Measure => Measure(item.Label, number, item.Unit, units),
                CrowsNestItemKind.Count => Plain(Math.Truncate(number)),
                CrowsNestItemKind.Rating => Plain(number) + " of 5",
                _ => Plain(number),
            });
        }
        string text = item.Text ?? "";
        return item.Kind == CrowsNestItemKind.Link ? Link(text) : new(text);
    }

    // The plugin's flag of these two says that the place costs nothing.
    private static string FlagText(string sectionId, string label, bool flag) => (sectionId, label) switch
    {
        ("dockage", "Docks") or ("mooring", "Moorings") => flag ? "Free" : "Paid",
        _ => flag ? "Yes" : "No",
    };

    private static CrowsNestValue Link(string text)
    {
        if (HttpAddress.OrNull(text) is { } href) return new(text, href);
        foreach (string scheme in (ReadOnlySpan<string>)["tel:", "mailto:"])
        {
            if (text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return new(text[scheme.Length..]);
        }
        return new(text);
    }

    // Lengths are limits (clearance, beam, depth): converted ones are cut off,
    // never rounded up, and one already in the helm's unit stays as published.
    private static string Measure(string label, double number, string? unit, UnitSystem units)
    {
        if (string.IsNullOrWhiteSpace(unit)) return Plain(number) + " (unit not given)";
        Unit? from = unit.Trim().ToLowerInvariant() switch
        {
            "m" or "meter" or "meters" or "metre" or "metres" => Unit.Meters,
            "ft" or "foot" or "feet" => Unit.Feet,
            "nm" => Unit.NauticalMiles,
            "mi" => Unit.Miles,
            _ => null,
        };
        if (from is null) return Plain(number) + " " + unit;

        bool isDistance = from == Unit.NauticalMiles || from == Unit.Miles;
        Unit to = isDistance ? units.Distance
            : label.Contains("depth", StringComparison.OrdinalIgnoreCase) ? units.Depth : units.Length;
        string shown = to == from ? Plain(number)
            : isDistance ? to.Text(from.ToSi(number))
            : to.DepthText(from.ToSi(number));
        return shown + " " + to.Symbol;
    }

    private static string Plain(double number) => number.ToString(CultureInfo.InvariantCulture);
}

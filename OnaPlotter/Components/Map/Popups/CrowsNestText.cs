using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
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
        CrowsNestType.Other => "Other",
    };

    public static string Title(CrowsNestMark mark) =>
        string.IsNullOrWhiteSpace(mark.Name) ? TypeName(mark.Point.Type) : mark.Name;

    public static CrowsNestValue Of(string sectionId, CrowsNestItem item, UnitSystem units)
    {
        if (item.Flag is bool flag) return new(FlagText(sectionId, item.Label, flag));
        if (item.Number is double number)
        {
            // A number with a unit is a measure, whatever its kind says.
            if (!string.IsNullOrWhiteSpace(item.Unit) || item.Kind == CrowsNestItemKind.Measure)
                return new(Measure(item.Label, number, item.Unit, units));
            return new(item.Kind switch
            {
                CrowsNestItemKind.Count => Plain(Math.Truncate(number)),
                CrowsNestItemKind.Rating => number.ToString("0.#", CultureInfo.InvariantCulture) + " of 5",
                _ => Plain(number),
            });
        }
        string text = item.Text ?? "";
        if (item.Kind == CrowsNestItemKind.Link) return Link(text);
        return new(string.IsNullOrWhiteSpace(item.Unit) ? text : text + " " + item.Unit);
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

    // A converted length stands beside the published one: cut off, it is the
    // safe side of a clearance or a depth but not of every length.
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
        string published = Plain(number) + " " + from.Symbol;
        if (to == from) return published;
        string converted = isDistance ? to.Text(from.ToSi(number)) : to.DepthText(from.ToSi(number));
        return $"{converted} {to.Symbol} ({published})";
    }

    // At most three decimals and never more than the number, without the noise
    // of a conversion the source made: 10.668000000000001 -> "10.668".
    private static string Plain(double number)
    {
        double cut = Math.Abs(number) < 1e12 ? Math.Floor(number * 1000 + 1e-6) / 1000 : number;
        return cut.ToString(CultureInfo.InvariantCulture);
    }
}

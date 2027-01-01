using OnaPlotter.Components.Map.Popups;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary><see cref="CrowsNestText"/>: what the rows of a point's details
/// say.</summary>
public class CrowsNestTextTests
{
    private static readonly UnitSystem Feet = UnitSystem.NauticalImperialUs;

    private static CrowsNestValue Number(CrowsNestItemKind kind, double number, string? unit = null,
        string label = "Clearance", UnitSystem? units = null) =>
        CrowsNestText.Of("s", new(label, kind, null, number, null, unit), units ?? UnitSystem.NauticalMetric);

    private static CrowsNestValue Text(CrowsNestItemKind kind, string text) =>
        CrowsNestText.Of("s", new("Label", kind, text, null, null, null), UnitSystem.NauticalMetric);

    [Test]
    // 1.96 m must not read as 2.0 m.
    [Arguments(6.43045, "Foot", "1.9 m (6.43 ft)")]
    [Arguments(4.0, "metres", "4 m")]
    // 35 ft as the plugin converts it.
    [Arguments(10.668000000000001, "m", "10.668 m")]
    // Already the helm's unit: as published.
    [Arguments(1.96, "M", "1.96 m")]
    [Arguments(45.75, "m", "45.75 m")]
    [Arguments(150, "Foot", "45 m (150 ft)")]
    [Arguments(12, null, "12 (unit not given)")]
    [Arguments(12, " ", "12 (unit not given)")]
    [Arguments(30, "fathom cubits", "30 fathom cubits")]
    [Arguments(90, "s", "90 s")]
    public async Task A_Measure_Is_Shown_In_The_Helms_Unit_Or_As_Published(double number, string? unit, string shown)
    {
        await Assert.That(Number(CrowsNestItemKind.Measure, number, unit).Text).IsEqualTo(shown);
    }

    [Test]
    public async Task A_Depth_Takes_The_Depth_Unit_And_A_Distance_The_Distance_Unit()
    {
        var units = UnitSystem.NauticalMetric with { Depth = Unit.Feet };
        await Assert.That(Number(CrowsNestItemKind.Measure, 2, "m", "Approach depth", units).Text).IsEqualTo("6.5 ft (2 m)");
        await Assert.That(Number(CrowsNestItemKind.Measure, 2, "m", "Max beam", units).Text).IsEqualTo("2 m");
        await Assert.That(Number(CrowsNestItemKind.Measure, 6, "ft", "Max LOA", Feet).Text).IsEqualTo("6 ft");
        await Assert.That(Number(CrowsNestItemKind.Measure, 2, "NM", "Distance").Text).IsEqualTo("2 nm");
        await Assert.That(Number(CrowsNestItemKind.Measure, 2, "mi", "Distance").Text).IsEqualTo("1.74 nm (2 mi)");
    }

    [Test]
    public async Task Counts_Ratings_And_Flags_Read_As_Words()
    {
        await Assert.That(Number(CrowsNestItemKind.Count, 12.7).Text).IsEqualTo("12");
        await Assert.That(Number(CrowsNestItemKind.Rating, 4.5).Text).IsEqualTo("4.5 of 5");

        static string Flag(string section, string label, bool flag) => CrowsNestText.Of(section,
            new(label, CrowsNestItemKind.Flag, null, null, flag, null), UnitSystem.NauticalMetric).Text;
        await Assert.That(Flag("services", "Fuel", true)).IsEqualTo("Yes");
        await Assert.That(Flag("services", "Fuel", false)).IsEqualTo("No");
        await Assert.That(Flag("dockage", "Docks", true)).IsEqualTo("Free");
        await Assert.That(Flag("mooring", "Moorings", false)).IsEqualTo("Paid");
    }

    [Test]
    public async Task A_Unit_Is_Never_Dropped()
    {
        await Assert.That(Number(CrowsNestItemKind.Text, 12, "Foot").Text).IsEqualTo("3.6 m (12 ft)");
        await Assert.That(CrowsNestText.Of("s", new("Clearance", CrowsNestItemKind.Measure, "12", null, null, "Foot"),
            UnitSystem.NauticalMetric).Text).IsEqualTo("12 Foot");
    }

    [Test]
    public async Task Only_A_Web_Address_Is_A_Link()
    {
        await Assert.That(Text(CrowsNestItemKind.Link, "https://example.org/a").Href).IsEqualTo("https://example.org/a");
        await Assert.That(Text(CrowsNestItemKind.Link, "tel:+1 555 0100")).IsEqualTo(new CrowsNestValue("+1 555 0100"));
        await Assert.That(Text(CrowsNestItemKind.Link, "MAILTO:a@example.org")).IsEqualTo(new CrowsNestValue("a@example.org"));
        await Assert.That(Text(CrowsNestItemKind.Link, "javascript:alert(1)")).IsEqualTo(new CrowsNestValue("javascript:alert(1)"));
        await Assert.That(Text(CrowsNestItemKind.Text, "https://example.org").Href).IsNull();
    }
}

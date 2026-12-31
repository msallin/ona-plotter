using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the synthetic OSM + OpenSeaMap chart descriptors. The values
/// are persistence keys (Identifier) and licence-required strings
/// (Attribution); a refactor that drops or renames either silently
/// loses the helm's enabled-charts selection on next load OR breaks
/// the ODbL / CC-BY-SA credit requirement.
/// </summary>
public class BuiltInChartsTests
{
    // OSM stays at 19 and is not upscaled, so it goes blank past its tiles
    // rather than blur under the chart. ODbL (OSM) and CC-BY-SA (OpenSeaMap)
    // require visible credit.
    [Test]
    [Arguments("osm", "Worldwide road / coastline basemap.", "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
        1.0, "openstreetmap.org/copyright", "&copy; OpenStreetMap")]
    // 0.8 blends the seamarks over the base map.
    [Arguments("openseamap", "Seamark / nav-aid overlay (buoys, lights, harbours).", "https://tiles.openseamap.org/seamark/{z}/{x}/{y}.png",
        0.8, "openseamap.org", "&copy; OpenSeaMap")]
    public async Task A_Built_In_Chart_Comes_From_The_Internet_With_Its_Credit(
        string id, string description, string url, double opacity, string link, string credit)
    {
        var chart = BuiltInCharts.All.Single(c => c.Identifier == id);

        await Assert.That(chart.Description).IsEqualTo(description);
        await Assert.That(chart.GetTileUrl()).IsEqualTo(url);
        await Assert.That(chart.MaxZoom).IsEqualTo(19);
        await Assert.That(chart.AllowUpscale).IsFalse();
        await Assert.That(chart.Opacity).IsEqualTo(opacity);
        await Assert.That(chart.Attribution).Contains(link).And.Contains(credit);
        await Assert.That(chart.IsTrustedAttribution).IsTrue();
    }

    [Test]
    public async Task IsBuiltIn_RecognisesThemAndRejectsOthers()
    {
        await Assert.That(BuiltInCharts.IsBuiltIn(BuiltInCharts.OsmIdentifier)).IsTrue();
        await Assert.That(BuiltInCharts.IsBuiltIn(BuiltInCharts.OpenSeaMapIdentifier)).IsTrue();
        await Assert.That(BuiltInCharts.IsBuiltIn(BuiltInCharts.OsmVectorIdentifier)).IsTrue();
        await Assert.That(BuiltInCharts.IsBuiltIn("noaa-rnc")).IsFalse();
        await Assert.That(BuiltInCharts.IsBuiltIn("")).IsFalse();
        await Assert.That(BuiltInCharts.IsBuiltIn("OSM")).IsFalse()
            .Because("identifier compare is case-sensitive (matches StringComparer.Ordinal in EnabledChartIds)");
    }

    [Test]
    [Arguments("https://tiles.example/{z}/{x}/{y}.pbf")]
    [Arguments(null)]
    public async Task The_Vector_Base_Map_Is_A_Drawable_Base_Chart_With_Its_Three_Credits(string? tileUrl)
    {
        var chart = BuiltInCharts.VectorBase(tileUrl);

        await Assert.That(chart.Identifier).IsEqualTo("osm-vector");
        await Assert.That(chart.GetTileUrl()).IsEqualTo(tileUrl);
        await Assert.That(OnaPlotter.Models.ChartRenderKindText.Badge(chart, chart.RenderKind)).IsEqualTo("Vector");
        await Assert.That(chart.IsRenderable).IsTrue();
        await Assert.That(chart.IsOverlay).IsFalse();
        await Assert.That(chart.AllowUpscale).IsFalse();
        await Assert.That(chart.IsTrustedAttribution).IsTrue();
        await Assert.That(chart.Description).Contains("Reference map")
            .And.Contains("Not a nautical chart: no depths, buoys or lights");
        foreach (var source in new[] { "openfreemap.org", "openmaptiles.org", "openstreetmap.org/copyright" })
            await Assert.That(chart.Attribution).Contains(source);
    }
}

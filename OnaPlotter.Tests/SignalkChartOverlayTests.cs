using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="SignalkChart.IsOverlay"/>: seamark overlays draw above
/// the weather radar, base charts below it. A misclassified base chart
/// would be drawn over the radar (hiding it); a misclassified overlay
/// would let rain hide buoys and lights.
/// </summary>
public class SignalkChartOverlayTests
{
    [Test]
    public async Task BuiltIn_OpenSeaMap_IsOverlay_Osm_IsNot()
    {
        var osm = BuiltInCharts.All.First(c => c.Identifier == BuiltInCharts.OsmIdentifier);
        var seamap = BuiltInCharts.All.First(c => c.Identifier == BuiltInCharts.OpenSeaMapIdentifier);

        await Assert.That(seamap.IsOverlay).IsTrue();
        await Assert.That(osm.IsOverlay).IsFalse();
    }

    [Test]
    [Arguments("signalk-charts:seamarks", null, true)]
    [Arguments("SeaMark-Layer", null, true)]
    [Arguments("my-overlay", "https://tiles.openseamap.org/seamark/{z}/{x}/{y}.png", true)]
    [Arguments("osm-proxy", "/signalk/chart-tiles/SEAMARK/{z}/{x}/{y}", true)]
    [Arguments("noaa-enc", "/signalk/chart-tiles/noaa/{z}/{x}/{y}", false)]
    [Arguments("", null, false)]
    public async Task SignalkServedChart_ClassifiedFromIdAndUrl(string id, string? url, bool expected)
    {
        // Real-world shapes: a chart-server plugin re-serving OpenSeaMap
        // under its own id, and a NOAA ENC base chart.
        var chart = new SignalkChart { Identifier = id, Url = url };

        await Assert.That(chart.IsOverlay).IsEqualTo(expected);
    }

    [Test]
    [Arguments("overlay", true)]
    [Arguments("OVERLAY", true)]
    [Arguments("Overlay", true)]
    [Arguments("tilelayer", false)]
    [Arguments("baselayer", false)]
    [Arguments("overlays", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task ChartType_OverlayMarksAnOtherwisePlainChartAsOverlay(string? type, bool expected)
    {
        // Use case: a transparent USACE depth-survey tile set whose MBTiles
        // metadata says type=overlay, served under a plain id and tile path
        // that no seamark heuristic would match.
        var chart = new SignalkChart
        {
            Identifier = "usace-cwbl-2026",
            Type = type,
            Url = "/signalk/chart-tiles/usace-cwbl-2026/{z}/{x}/{y}",
        };

        await Assert.That(chart.IsOverlay).IsEqualTo(expected);
    }

    [Test]
    [Arguments("usace-surveys-overlay", true)]
    [Arguments("signalk-charts:depth_overlay", true)]
    [Arguments("Overlay", true)]
    [Arguments("overlay", true)]
    [Arguments("OVERLAY.v2", true)]
    [Arguments("overlay-usace", true)]
    [Arguments("survey--overlay", true)]
    [Arguments("overlayer", false)]
    [Arguments("overlays", false)]
    [Arguments("noaa-with-overlays", false)]
    [Arguments("usace-surveysoverlay", false)]
    [Arguments("usace surveys overlay", false)]
    [Arguments("noaa-enc", false)]
    [Arguments("-", false)]
    [Arguments("", false)]
    public async Task IdOverlayToken_MarksMbtilesChartAsOverlay(string id, bool expected)
    {
        // Use case: charts-plugin lists every .mbtiles file as type
        // "tilelayer" with the file name as id, so
        // usace-surveys-overlay.mbtiles is recognised by its id alone.
        var chart = new SignalkChart
        {
            Identifier = id,
            Type = "tilelayer",
            Url = "/signalk/chart-tiles/survey/{z}/{x}/{y}",
        };

        await Assert.That(chart.IsOverlay).IsEqualTo(expected);
    }

    [Test]
    [Arguments("tilelayer")]
    [Arguments("baselayer")]
    [Arguments(null)]
    public async Task NonOverlayType_KeepsSeamarkHeuristics(string? type)
    {
        // A seamark chart served with the default charts-plugin type (or a
        // mislabelled baselayer) is still drawn above the radar.
        var chart = new SignalkChart
        {
            Identifier = "signalk-charts:seamarks",
            Type = type,
            Url = "/signalk/chart-tiles/seamarks/{z}/{x}/{y}",
        };

        await Assert.That(chart.IsOverlay).IsTrue();
    }

    [Test]
    public async Task V1TilemapUrl_TakesPrecedenceForClassification()
    {
        var chart = new SignalkChart
        {
            Identifier = "x",
            TilemapUrl = "/signalk/v1/tiles/seamark/{z}/{x}/{y}",
            Url = "/signalk/v2/tiles/base/{z}/{x}/{y}",
        };

        await Assert.That(chart.IsOverlay).IsTrue();
    }
}

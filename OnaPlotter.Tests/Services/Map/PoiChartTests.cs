using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

public class PoiChartTests
{
    private static readonly MarinePoiPayload Slip = new("w4", MarinePoiCategory.Slipway, 40.5, -74.5, null,
        new Dictionary<string, string>());
    private static readonly CrowsNestPoint SameSlip = FakeCrowsNestNotesApi.Point("openseamap-way_4", CrowsNestType.BoatRamp);

    private static readonly GeoBounds View = new(40, -75, 41, -74);

    private sealed class Layers : IMarinePoiLayer, ICrowsNestLayer
    {
        public List<MarinePoiPayload[]> Osm { get; } = [];
        public List<CrowsNestMark[]> Marks { get; } = [];
        public bool IsOsmBroken { get; set; }
        public bool IsCrowsNestBroken { get; set; }

        public void SetMarinePois(MarinePoiPayload[] pois)
        {
            if (IsOsmBroken) throw new InvalidOperationException("layer");
            Osm.Add(pois);
        }

        public void SetMarinePoisVisible(bool visible) { }

        public void SetPoints(CrowsNestMark[] marks)
        {
            if (IsCrowsNestBroken) throw new InvalidOperationException("layer");
            Marks.Add(marks);
        }

        public PoiChart Chart => new(new FakeMapLayers(MapLayers.Silent with { MarinePoi = this, CrowsNest = this }),
            NullLogger<PoiChart>.Instance);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task What_Both_Have_Is_Drawn_Once_Until_One_Source_Is_Emptied(bool osmFirst)
    {
        var layers = new Layers();
        var chart = layers.Chart;
        if (osmFirst) chart.SetOsm([Slip], View);
        chart.SetCrowsNest([SameSlip]);
        if (!osmFirst) chart.SetOsm([Slip], View);
        await Assert.That(layers.Osm[^1]).IsEquivalentTo([Slip]);
        await Assert.That(layers.Marks[^1]).IsEmpty();

        chart.SetOsm([], View);
        await Assert.That(layers.Marks[^1].Select(m => m.Point)).IsEquivalentTo([SameSlip]);

        chart.SetOsm([Slip], View);
        chart.SetCrowsNest([]);
        await Assert.That(layers.Osm[^1]).IsEquivalentTo([Slip]);
        await Assert.That(layers.Marks[^1]).IsEmpty();
    }

    [Test]
    public async Task A_Point_Outside_The_View_Does_Not_Take_A_Poi_Off_The_Screen()
    {
        var marina = new MarinePoiPayload("w9", MarinePoiCategory.Marina, 40.5, -74.5, "Ona",
            new Dictionary<string, string>());
        var office = FakeCrowsNestNotesApi.Point("activecaptain-1", lat: 40.503, lon: -74.5, name: "Ona");
        var layers = new Layers();
        var chart = layers.Chart;
        chart.SetCrowsNest([office]);

        chart.SetOsm([marina], new GeoBounds(40.499, -74.501, 40.501, -74.499));
        await Assert.That(layers.Osm[^1]).IsEquivalentTo([marina]);

        chart.SetOsm([marina], View);
        await Assert.That(layers.Osm[^1]).IsEmpty();
        await Assert.That(layers.Marks[^1].Single().Twin).IsEqualTo(marina);
    }

    [Test]
    public async Task Without_Points_Nothing_Is_Drawn_Twice()
    {
        var layers = new Layers();
        var chart = layers.Chart;
        MarinePoiPayload[] osm = [Slip];
        chart.SetOsm(osm, View);

        chart.SetCrowsNest([]);
        chart.SetCrowsNest([]);

        await Assert.That(layers.Osm.Count).IsEqualTo(1);
        await Assert.That(layers.Marks.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Layer_That_Fails_Leaves_The_Other()
    {
        var layers = new Layers { IsCrowsNestBroken = true };
        layers.Chart.SetOsm([Slip], View);
        await Assert.That(layers.Osm.Count).IsEqualTo(1);

        layers = new Layers { IsOsmBroken = true };
        await Assert.That(() => layers.Chart.SetCrowsNest([SameSlip])).Throws<InvalidOperationException>();
        await Assert.That(layers.Marks.Count).IsEqualTo(1);
    }
}

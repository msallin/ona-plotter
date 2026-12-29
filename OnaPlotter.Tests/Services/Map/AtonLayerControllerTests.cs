using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the AtoN payload and the push coalescing. AtonStore and
/// AtonTypeCatalog have their own coverage; these tests verify the
/// wiring between them and the push to the chart.
/// </summary>
public class AtonLayerControllerTests
{
    private sealed class FakeAtonLayer : IAtonLayer
    {
        public List<AtonPayload[]> AtonPushes { get; } = [];
        public bool ThrowNext;
        public IMapLayerSource Chart { get; }

        public FakeAtonLayer() => Chart = new FakeMapLayers(MapLayers.Silent with { Aton = this });

        public void SetAtons(AtonPayload[] atons)
        {
            if (ThrowNext)
            {
                ThrowNext = false;
                throw new InvalidOperationException("simulated chart failure");
            }
            AtonPushes.Add(atons);
        }

        public void SetAtonsVisible(bool visible) { }
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static void SeedAton(AtonStore store, string ctx, double lat, double lon)
        => store.Apply(ctx, "navigation.position",
            Parse($"{{\"latitude\":{lat},\"longitude\":{lon}}}"));

    [Test]
    public async Task Empty_Store_Pushes_Empty_Array()
    {
        var store = new AtonStore();
        var chart = new FakeAtonLayer();
        var svc = new AtonLayerController(chart.Chart, store, NullLogger<AtonLayerController>.Instance);

        svc.Push();

        await Assert.That(chart.AtonPushes.Count).IsEqualTo(1);
        await Assert.That(chart.AtonPushes[0].Length).IsEqualTo(0);
    }

    [Test]
    public async Task Atons_Without_Position_Are_Filtered_Out()
    {
        var store = new AtonStore();
        store.Apply("atons.urn:mrn:imo:mmsi:1", "name", Parse("\"NO_POS\""));
        SeedAton(store, "atons.urn:mrn:imo:mmsi:2", 47.0, 8.0);
        var chart = new FakeAtonLayer();
        var svc = new AtonLayerController(chart.Chart, store, NullLogger<AtonLayerController>.Instance);

        svc.Push();

        await Assert.That(chart.AtonPushes[0].Length).IsEqualTo(1);
    }

    [Test]
    public async Task Payload_Resolves_Symbol_Side_And_Popup_Text()
    {
        var store = new AtonStore();
        SeedAton(store, "atons.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        store.Apply("atons.urn:mrn:imo:mmsi:111", "atonType",
            Parse("{\"id\":1,\"name\":\"Reference\"}"));
        var chart = new FakeAtonLayer();
        var svc = new AtonLayerController(chart.Chart, store, NullLogger<AtonLayerController>.Instance);

        svc.Push();

        var entry = chart.AtonPushes[0][0];
        var info = AtonTypeCatalog.Lookup(1);
        await Assert.That(entry.Context).IsEqualTo("atons.urn:mrn:imo:mmsi:111");
        await Assert.That(entry.Lat).IsEqualTo(47.0);
        await Assert.That(entry.Symbol).IsEqualTo(info.Symbol);
        await Assert.That(entry.Side).IsEqualTo(info.Side);
        await Assert.That(entry.Subtitle).IsEqualTo("Reference");
    }

    [Test]
    [Arguments("Buoy 4", "992111111", false, false, "Buoy 4")]
    [Arguments(null, "992111111", false, false, "992111111")]
    [Arguments("", null, false, false, "AtoN")]
    [Arguments("Wreck", null, true, false, "Wreck (virtual)")]
    [Arguments("", null, false, true, "AtoN (OFF POSITION)")]
    [Arguments("Wreck", null, true, true, "Wreck (virtual) (OFF POSITION)")]
    public async Task Title_NameThenMmsiThenAtoN(string? name, string? mmsi, bool isVirtual, bool offPosition, string expected)
    {
        await Assert.That(AtonLayerController.Title(name, mmsi, isVirtual, offPosition)).IsEqualTo(expected);
    }

    // A type code from 20 on is a mark afloat, which is no word on whether
    // there is one.
    [Test]
    [Arguments("ATON", null, false, "AtoN 1")]
    [Arguments("ATON", "false", false, "AtoN 1")]
    [Arguments("ATON", "true", true, "AtoN 1 (virtual)")]
    [Arguments("BASE", "true", false, "AtoN 1")]
    public async Task AMarkIsVirtual_OnlyWhenItSaysSo(string aisClass, string? flag, bool isVirtual, string title)
    {
        var store = new AtonStore();
        const string mark = "atons.urn:mrn:imo:mmsi:1";
        SeedAton(store, mark, 47.0, 8.0);
        store.Apply(mark, "name", Parse("\"AtoN 1\""));
        store.Apply(mark, "atonType", Parse("20"));
        store.Apply(mark, "sensors.ais.class", Parse($"\"{aisClass}\""));
        if (flag is not null) store.Apply(mark, "virtual", Parse(flag));

        var payload = AtonLayerController.BuildSnapshot(store.GetAtons()).Single();

        await Assert.That(payload.Virtual).IsEqualTo(isVirtual);
        await Assert.That(payload.Title).IsEqualTo(title);
    }

    // ITU-R M.1371 table 73: the flag counts for floating marks only. A mark
    // that has not told its type may be one.
    [Test]
    [Arguments("24", "true", "Red 3 (OFF POSITION)")]
    [Arguments("24", "false", "Red 3")]
    [Arguments("24", "null", "Red 3")]
    [Arguments("null", "true", "Red 3 (OFF POSITION)")]
    [Arguments("4", "true", "Red 3 (OFF POSITION)")]
    [Arguments("20", "true", "Red 3 (OFF POSITION)")]
    [Arguments("3", "true", "Red 3")]
    [Arguments("5", "true", "Red 3")]
    [Arguments("19", "true", "Red 3")]
    [Arguments("-1", "true", "Red 3")]
    public async Task AFloatingMarkOffItsPosition_SaysSo_InThePopupAndOnTheChart(string type, string flag, string expected)
    {
        var store = new AtonStore();
        const string mark = "atons.urn:mrn:imo:mmsi:1";
        SeedAton(store, mark, 47.0, 8.0);
        store.Apply(mark, "name", Parse("\"Red 3\""));
        store.Apply(mark, "atonType", Parse(type));
        store.Apply(mark, "offPosition", Parse(flag));

        var payload = AtonLayerController.BuildSnapshot(store.GetAtons()).Single();

        await Assert.That(payload.Title).IsEqualTo(expected);
        await Assert.That(payload.Name).IsEqualTo(expected);
    }

    [Test]
    public async Task AMarkThatDriftsOff_IsPushed_AndLabelledWithoutAName()
    {
        var store = new AtonStore();
        const string mark = "atons.urn:mrn:imo:mmsi:1";
        SeedAton(store, mark, 47.0, 8.0);
        var chart = new FakeAtonLayer();
        var svc = new AtonLayerController(chart.Chart, store, NullLogger<AtonLayerController>.Instance);
        svc.Push();

        store.Apply(mark, "offPosition", Parse("true"));
        svc.Push();

        await Assert.That(chart.AtonPushes.Select(p => p.Single().Name)).IsEquivalentTo([null, "OFF POSITION"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Detail_ShowsMmsiOnlyWhenTitleIsTheName()
    {
        var store = new AtonStore();
        SeedAton(store, "atons.urn:mrn:imo:mmsi:1", 47.0, 8.0);
        store.Apply("atons.urn:mrn:imo:mmsi:1", "name", Parse("\"Buoy\""));
        store.Apply("atons.urn:mrn:imo:mmsi:1", "mmsi", Parse("\"992000001\""));
        SeedAton(store, "atons.urn:mrn:imo:mmsi:2", 47.1, 8.1);

        var snap = AtonLayerController.BuildSnapshot(store.GetAtons());
        var named = snap.First(a => a.Context.EndsWith(":1"));
        var bare = snap.First(a => a.Context.EndsWith(":2"));

        await Assert.That(named.Detail).IsEqualTo("MMSI 992000001");
        await Assert.That(bare.Detail).IsNull();
        await Assert.That(bare.Subtitle).IsNull();
    }

    [Test]
    public async Task A_ChangedMark_IsBuiltAnew_BesideTheUnchangedOnes()
    {
        var store = new AtonStore();
        const string renamed = "atons.urn:mrn:imo:mmsi:1";
        SeedAton(store, renamed, 47.0, 8.0);
        SeedAton(store, "atons.urn:mrn:imo:mmsi:2", 47.1, 8.1);
        var chart = new FakeAtonLayer();
        var svc = new AtonLayerController(chart.Chart, store, NullLogger<AtonLayerController>.Instance);
        svc.Push();

        store.Apply(renamed, "name", Parse("\"Buoy 9\""));
        svc.Push();

        var after = chart.AtonPushes[1];
        await Assert.That(after.First(a => a.Context == renamed).Title).IsEqualTo("Buoy 9");
        await Assert.That(after.First(a => a.Context != renamed))
            .IsEqualTo(chart.AtonPushes[0].First(a => a.Context != renamed));
    }

    [Test]
    public async Task AReconnectBurst_IsOnePush_AndAnUnchangedStoreNone()
    {
        var store = new AtonStore();
        var chart = new FakeAtonLayer();
        var svc = new AtonLayerController(chart.Chart, store, NullLogger<AtonLayerController>.Instance);

        for (int i = 0; i < 50; i++) SeedAton(store, $"atons.urn:mrn:imo:mmsi:{i}", 47 + i * 0.001, 8.0);
        svc.Push();
        svc.Push();

        await Assert.That(chart.AtonPushes.Count).IsEqualTo(1);
        await Assert.That(chart.AtonPushes[0].Length).IsEqualTo(50);
    }

    // The mark goes though no delta comes.
    [Test]
    public async Task AMarkThatWasPruned_LeavesTheChartWithTheNextTick()
    {
        var time = TestClock.New();
        var store = new AtonStore(time);
        SeedAton(store, "atons.urn:mrn:imo:mmsi:1", 47.0, 8.0);
        var chart = new FakeAtonLayer();
        var svc = new AtonLayerController(chart.Chart, store, NullLogger<AtonLayerController>.Instance);
        svc.Push();

        time.Advance(TimeSpan.FromHours(25));
        svc.Push();

        await Assert.That(chart.AtonPushes.Last()).IsEmpty();
    }

    [Test]
    public async Task FailedPush_IsTriedAgain()
    {
        var store = new AtonStore();
        SeedAton(store, "atons.urn:mrn:imo:mmsi:1", 47.0, 8.0);
        var chart = new FakeAtonLayer { ThrowNext = true };
        var svc = new AtonLayerController(chart.Chart, store, NullLogger<AtonLayerController>.Instance);

        svc.Push();
        svc.Push();

        await Assert.That(chart.AtonPushes.Count).IsEqualTo(1);
    }
}

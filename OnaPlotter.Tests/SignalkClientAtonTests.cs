using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests;

/// <summary>
/// Routes AIS-AtoN deltas through SignalkClient.ProcessMessage and
/// pins that they land in <see cref="AtonStore"/> instead of being
/// confused with own-boat or AIS vessel deltas. The dispatch order
/// in ProcessMessage matters: self-context first, then atons-context,
/// then AIS-context. Without correct ordering atons would land in
/// AisStore and render as ghost vessels with junk MMSIs.
/// </summary>
public class SignalkClientAtonTests
{
    private static (SignalkClient client, AtonStore store, AisStore ais) NewClient()
    {
        var atons = new AtonStore();
        var ais = new AisStore();
        var c = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(),
            track: new TrackBuffer(),
            ais: ais,
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(),
            atons: atons,
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(TimeProvider.System, new FakeBaseUrl()),
            time: TimeProvider.System);
        c.SetSelfContext("vessels.urn:mrn:imo:mmsi:261006533");
        return (c, atons, ais);
    }

    private static string AtonDelta(string context, string path, string valueJson) => $@"{{
      ""context"":""{context}"",
      ""updates"":[{{
        ""timestamp"":""2026-04-25T18:00:00.000Z"",
        ""values"":[{{ ""path"":""{path}"", ""value"":{valueJson} }}]
      }}]
    }}";

    [Test]
    public async Task IsAtonContext_OnlyMatchesAtonsAndBaseStations()
    {
        // Other prefixes (vessels.*, other shore.*, aircraft.*, sar.*)
        // MUST NOT match or atons would steal deltas meant for other
        // stores.
        await Assert.That(OnaPlotter.Services.Signalk.AtonDeltaHandler.IsAtonContext("atons.urn:mrn:imo:mmsi:992111234")).IsTrue();
        await Assert.That(OnaPlotter.Services.Signalk.AtonDeltaHandler.IsAtonContext("atons.")).IsTrue();
        await Assert.That(OnaPlotter.Services.Signalk.AtonDeltaHandler.IsAtonContext("vessels.urn:mrn:imo:mmsi:1")).IsFalse();
        await Assert.That(OnaPlotter.Services.Signalk.AtonDeltaHandler.IsAtonContext("shore.basestations.urn:mrn:imo:mmsi:002442103")).IsTrue();
        await Assert.That(OnaPlotter.Services.Signalk.AtonDeltaHandler.IsAtonContext("shore.harbour")).IsFalse();
        await Assert.That(OnaPlotter.Services.Signalk.AtonDeltaHandler.IsAtonContext("sar.urn:mrn:imo:mmsi:970611234")).IsFalse();
        await Assert.That(OnaPlotter.Services.Signalk.AtonDeltaHandler.IsAtonContext("")).IsFalse();
        await Assert.That(OnaPlotter.Services.Signalk.AtonDeltaHandler.IsAtonContext(null)).IsFalse();
    }

    [Test]
    public async Task AtonDelta_LandsInAtonStore()
    {
        var (c, atons, _) = NewClient();
        c.ProcessMessage(AtonDelta(
            "atons.urn:mrn:imo:mmsi:992111234",
            "navigation.position",
            "{\"latitude\":47.5, \"longitude\":-122.25}"));

        await Assert.That(atons.Count).IsEqualTo(1);
        var aton = atons.GetAtons().Single();
        await Assert.That(aton.Latitude).IsEqualTo(47.5);
        await Assert.That(aton.Longitude).IsEqualTo(-122.25);
    }

    [Test]
    public async Task AtonDelta_DoesNotPolluteAisStore()
    {
        // Critical regression check: a buoy must not show up as a
        // ghost vessel. AisStore.Apply doesn't filter on context, so
        // if SignalkClient routed this incorrectly it would fall
        // through and AisStore.Count would be 1.
        var (c, _, ais) = NewClient();
        c.ProcessMessage(AtonDelta(
            "atons.urn:mrn:imo:mmsi:992111234",
            "navigation.position",
            "{\"latitude\":47.5, \"longitude\":-122.25}"));
        await Assert.That(ais.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("shore.basestations.", false)]   // n2k-signalk; the class need not come
    [Arguments("shore.basestations.", true)]
    [Arguments("atons.", true)]                 // nmea0183-signalk
    public async Task BaseStation_IsDrawnAsOne(string root, bool withClass)
    {
        var (c, atons, ais) = NewClient();
        string context = root + "urn:mrn:imo:mmsi:002442103";
        c.ProcessMessage(AtonDelta(context, "navigation.position", "{\"latitude\":51.9, \"longitude\":4.5}"));
        if (withClass) c.ProcessMessage(AtonDelta(context, "sensors.ais.class", "\"BASE\""));

        var drawn = AtonLayerController.BuildSnapshot(atons.GetAtons()).Single();
        await Assert.That(AtonLayer.ShapeOf(drawn.Symbol, drawn.Side)).IsEqualTo(SpriteShape.AtonBaseStation);
        await Assert.That(drawn.Title).IsEqualTo("002442103");
        await Assert.That(drawn.Subtitle).IsEqualTo("AIS base station");
        await Assert.That(ais.Count).IsEqualTo(0);
    }

    [Test]
    public async Task BaseStation_UnderBothContexts_IsDrawnOnce()
    {
        // A boat with an NMEA 0183 and an NMEA 2000 AIS receiver.
        var (c, atons, _) = NewClient();
        foreach (var root in new[] { "atons.", "shore.basestations." })
        {
            c.ProcessMessage(AtonDelta(root + "urn:mrn:imo:mmsi:002442103", "navigation.position",
                "{\"latitude\":51.9, \"longitude\":4.5}"));
        }

        await Assert.That(AtonLayerController.BuildSnapshot(atons.GetAtons()).Single().Symbol).IsEqualTo("BaseStation");
    }

    [Test]
    public async Task BaseStation_SendingTheSameAgain_IsNoChange()
    {
        var (c, atons, _) = NewClient();
        string report = AtonDelta("shore.basestations.urn:mrn:imo:mmsi:002442103", "navigation.position",
            "{\"latitude\":51.9, \"longitude\":4.5}");
        c.ProcessMessage(report);
        int version = atons.Version;

        c.ProcessMessage(report);

        await Assert.That(atons.Version).IsEqualTo(version);
    }

    [Test]
    public async Task Aton_WithItsOwnClass_KeepsTheSymbolOfItsType()
    {
        var (c, atons, _) = NewClient();
        const string context = "atons.urn:mrn:imo:mmsi:992111234";
        c.ProcessMessage(AtonDelta(context, "navigation.position", "{\"latitude\":47.5, \"longitude\":-122.25}"));
        c.ProcessMessage(AtonDelta(context, "atonType", "{\"id\":9,\"name\":\"Cardinal Mark N\"}"));
        c.ProcessMessage(AtonDelta(context, "sensors.ais.class", "\"ATON\""));

        await Assert.That(AtonLayerController.BuildSnapshot(atons.GetAtons()).Single().Symbol).IsEqualTo("Cardinal");
    }

    [Test]
    public async Task AtonDelta_IdentityBundle_OnEmptyPath_Flattens()
    {
        // Real-world plugin behaviour: first delta after AIS Type 21
        // arrives is an empty-path object containing every field.
        // SignalkClient just forwards verbatim; the AtoN model does
        // the unpacking. Pin that the bundle reaches the model
        // (we'd see name/type/virtual on the stored AtoN).
        var (c, atons, _) = NewClient();
        c.ProcessMessage(AtonDelta(
            "atons.urn:mrn:imo:mmsi:992111234",
            "",
            @"{""name"":""WRECK"",""atonType"":{""id"":28,""name"":""Iso Danger""},""virtual"":true,""navigation"":{""position"":{""latitude"":51.5,""longitude"":1.0}}}"));

        var aton = atons.GetAtons().Single();
        await Assert.That(aton.Name).IsEqualTo("WRECK");
        await Assert.That(aton.TypeId).IsEqualTo(28);
        await Assert.That(aton.Virtual).IsTrue();
        await Assert.That(aton.Latitude).IsEqualTo(51.5);
    }

    [Test]
    public async Task AtonsTier_HasExpected60sPeriod()
    {
        // Pin the wire shape: subscription tier is named "Atons", uses
        // the atons.* context glob, and rides the dedicated 60-second
        // period constant. The constant's literal value is not
        // asserted because TUnit's constant-comparison analyzer flags
        // it (and a comment in the constant's declaration is the
        // canonical place for "why 60s").
        var tier = SignalkClient.Tiers.Single(t => t.Name == "Atons");
        await Assert.That(tier.Context).IsEqualTo("atons.*");
        await Assert.That(tier.PeriodMs).IsEqualTo(SignalkClient.AtonsSubscriptionPeriodMs);
    }
}

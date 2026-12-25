using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// A distress beacon from the Signal K frame (or the REST snapshot) to the
/// alarm and the chart. Servers put the MMSIs 97xxxxxxx under <c>sar.*</c>
/// or, the older ones, under <c>vessels.*</c>: the helm must not see a
/// difference. SAR aircraft share <c>sar.*</c> and are neither beacons nor
/// ships; AIS base stations are never collision targets.
/// </summary>
public class DistressBeaconPipelineTests
{
    private const string Vessels = "vessels.urn:mrn:imo:mmsi:";
    private const string Sar = "sar.urn:mrn:imo:mmsi:";
    private const string Shore = "shore.basestations.urn:mrn:imo:mmsi:";
    private const string Atons = "atons.urn:mrn:imo:mmsi:";

    private sealed class Rig
    {
        private readonly FakeSettings _settings = new();
        private readonly AlarmManager _manager;
        private readonly AisLayerController _chart;
        private readonly FakeAisLayer _layer = new();

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public AisStore Ais { get; }
        public AtonStore Stations { get; }
        public SignalkClient Client { get; }

        public Rig()
        {
            Ais = new AisStore(Time);
            Stations = new AtonStore(Time);
            Client = new SignalkClient(
                baseUrl: new FakeBaseUrl(),
                loggerFactory: NullLoggerFactory.Instance,
                data: new NavigationData(Time),
                track: new TrackBuffer(Time),
                ais: Ais,
                http: new HttpClient(),
                settings: _settings,
                serverNotifs: new ServerNotificationStore(Time),
                atons: Stations,
                radarState: new RadarStateStore(Time, new FakeBaseUrl()),
                time: Time);
            Client.SetSelfContext("vessels.urn:mrn:imo:mmsi:261006533");
            _manager = AlarmManagerFactory.Create(
                [new AisSartAlarmRule(), TestCpaRule.Create(FakeCollisionAlertSource.None)], Time, _settings);
            var tracker = new MooredVesselTracker();
            _chart = new AisLayerController(_layer.Chart, Ais, tracker, new CpaThreatEvaluator(tracker), _settings,
                FakeCollisionAlertSource.None, new ServerNotificationStore(Time), FakeSnoozeLedger.None, Time,
                NullLogger<AisLayerController>.Instance);
        }

        /// <summary>A position report as the parsers send it: position,
        /// course and speed, and the MMSI on the empty path.</summary>
        public void Hears(string context, double latitude = 47.01, double sog = 0.2) =>
            Client.ProcessMessage($$"""
                {"context":"{{context}}","updates":[{"timestamp":"{{Time.GetUtcNow():yyyy-MM-ddTHH:mm:ss.fffZ}}","values":[
                  {"path":"navigation.position","value":{"latitude":{{FormattableString.Invariant($"{latitude}")}},"longitude":8.5} },
                  {"path":"navigation.speedOverGround","value":{{FormattableString.Invariant($"{sog}")}} },
                  {"path":"navigation.courseOverGroundTrue","value":3.14159},
                  {"path":"","value":{"mmsi":"{{context[(context.LastIndexOf(':') + 1)..]}}"} }]}]}
                """);

        /// <summary>Own ship at 47.0 N, heading north at 5 m/s.</summary>
        public IReadOnlyList<AlarmInfo> Alarms()
        {
            Time.Advance(TimeSpan.FromSeconds(2));
            Client.Data.ApplyPosition(47.0, 8.5);
            Client.Data.Apply("navigation.courseOverGroundTrue", 0.0);
            Client.Data.Apply("navigation.speedOverGround", 5.0);
            _manager.Evaluate(Client.Data, Ais.GetVessels());
            return _manager.AllActiveAlarms;
        }

        public AisVesselPayload[] Drawn()
        {
            _chart.Push(Client.Data);
            return _layer.V(_layer.Updates.Count - 1);
        }
    }

    [Test]
    [Arguments("970611234", "SART")]
    [Arguments("972611234", "MOB")]
    [Arguments("974611234", "EPIRB")]
    public async Task ABeacon_RaisesTheSameAlarmAndLooksTheSame_UnderEitherContext(string mmsi, string category)
    {
        var old = new Rig();
        var now = new Rig();
        old.Hears(Vessels + mmsi);
        now.Hears(Sar + mmsi);

        var alarms = now.Alarms();
        var alarm = alarms.Single(a => a.RuleId == AlarmRuleId.Sart);
        await Assert.That(alarm.Title).IsEqualTo(category);
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(alarm.Message).Contains(mmsi);
        await Assert.That(alarms).IsEquivalentTo(old.Alarms());

        var drawn = now.Drawn().Single();
        await Assert.That(drawn.Static!.SartCategory).IsEqualTo(category);
        await Assert.That(drawn.Label).IsEqualTo(AisLabel.Always);
        await Assert.That(JsonSerializer.Serialize(drawn)).IsEqualTo(JsonSerializer.Serialize(old.Drawn().Single()));
    }

    [Test]
    [Arguments(Vessels, Sar)]
    [Arguments(Sar, Vessels)]
    public async Task ABeaconUnderBothContexts_IsOneTargetAndOneAlarm_AtItsLatestPosition(string first, string second)
    {
        var rig = new Rig();
        rig.Hears(first + "972611234", latitude: 47.01);
        string? key = rig.Alarms().Single(a => a.RuleId == AlarmRuleId.Sart).TargetKey;
        rig.Hears(second + "972611234", latitude: 47.02);

        await Assert.That(rig.Drawn().Single().Lat).IsEqualTo(47.02);
        // The same key: what the helm did to the alarm still holds.
        await Assert.That(rig.Alarms().Single(a => a.RuleId == AlarmRuleId.Sart).TargetKey).IsEqualTo(key);
    }

    [Test]
    [Arguments("111232001")]
    [Arguments("338254261")]   // a helicopter sending a ship's number
    [Arguments("000970123")]
    public async Task ASarAircraft_RaisesNoAlarmAndIsNoShip(string mmsi)
    {
        var rig = new Rig();
        rig.Hears(Sar + mmsi, latitude: 47.005, sog: 60);

        await Assert.That(rig.Alarms()).IsEmpty();
        await Assert.That(rig.Drawn()).IsEmpty();
        await Assert.That(rig.Ais.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ASarDeviceOfAnUnassignedKind_StaysOnTheChartWithoutADistressAlarm()
    {
        // The server moves every 97xxxxxxx; 979 has no assigned meaning.
        var rig = new Rig();
        rig.Hears(Sar + "979611234", latitude: 47.5);

        await Assert.That(rig.Drawn().Length).IsEqualTo(1);
        await Assert.That(rig.Alarms().Any(a => a.RuleId == AlarmRuleId.Sart)).IsFalse();
    }

    [Test]
    [Arguments(Shore)]
    [Arguments(Atons)]
    public async Task ABaseStationDeadAhead_IsNoCollisionTarget(string root)
    {
        var rig = new Rig();
        // The control: a ship there does raise CPA.
        rig.Hears(Vessels + "211234567", latitude: 47.005, sog: 5);
        await Assert.That(rig.Alarms().Any(a => a.RuleId == AlarmRuleId.Cpa)).IsTrue();

        var station = new Rig();
        station.Hears(root + "002442103", latitude: 47.005, sog: 5);

        await Assert.That(station.Alarms()).IsEmpty();
        await Assert.That(station.Drawn()).IsEmpty();
        await Assert.That(station.Stations.GetAtons().Length).IsEqualTo(1);
    }

    [Test]
    public async Task ABaseStationAnOldServerCallsAVessel_RaisesNoCollisionAlarm()
    {
        // AIS message 4 has no speed or course, and a target without a
        // speed is not judged.
        var rig = new Rig();
        rig.Client.ProcessMessage("""
            {"context":"vessels.urn:mrn:imo:mmsi:003669702","updates":[{"timestamp":"2025-01-01T12:00:00Z","values":[
              {"path":"navigation.position","value":{"latitude":47.002,"longitude":8.5} },
              {"path":"","value":{"mmsi":"003669702"} }]}]}
            """);

        await Assert.That(rig.Ais.Count).IsEqualTo(1);
        await Assert.That(rig.Alarms()).IsEmpty();
        await Assert.That(rig.Alarms()).IsEmpty();
    }

    // --- REST snapshot ---------------------------------------------------

    private static string Snapshot(string mmsi, double latitude, string time) => $$"""
        {"urn:mrn:imo:mmsi:{{mmsi}}":{"mmsi":"{{mmsi}}","navigation":{"position":
          {"value":{"latitude":{{FormattableString.Invariant($"{latitude}")}},"longitude":8.5},"timestamp":"{{time}}"} } } }
        """;

    private static async Task<bool?> SeedAsync(Rig rig, string? vessels, string? sar)
    {
        var http = ApiTestHelpers.MockClient(request =>
        {
            string? body = request.RequestUri!.AbsolutePath switch
            {
                "/signalk/v1/api/vessels" => vessels,
                "/signalk/v1/api/sar" => sar,
                _ => null,
            };
            return body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        return await new SignalkVesselNamesSeeder(http, new FakeBaseUrl(), rig.Ais,
            NullLogger<SignalkVesselNamesSeeder>.Instance).SeedAsync(CancellationToken.None);
    }

    [Test]
    public async Task ABeaconInTheSarSnapshot_RaisesTheAlarm_AlsoWhenTheVesselsCannotBeRead()
    {
        var rig = new Rig();
        await SeedAsync(rig, vessels: null, Snapshot("974611234", 47.01, "2025-01-01T11:59:30Z"));

        await Assert.That(rig.Alarms().Single().Title).IsEqualTo("EPIRB");
    }

    [Test]
    public async Task ABeaconInBothSnapshots_IsOneTarget_AtTheNewerPosition()
    {
        var rig = new Rig();
        await SeedAsync(rig, Snapshot("970611234", 47.01, "2025-01-01T11:55:00Z"),
            Snapshot("970611234", 47.02, "2025-01-01T11:59:30Z"));

        await Assert.That(rig.Ais.GetVessels().Single().Latitude).IsEqualTo(47.02);
    }

    [Test]
    public async Task AnAircraftInTheSarSnapshot_IsLeftOut()
    {
        var rig = new Rig();
        await SeedAsync(rig, "{}", Snapshot("111232001", 47.01, "2025-01-01T11:59:30Z"));

        await Assert.That(rig.Ais.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ABeaconLongSilent_IsNotBroughtBackByTheSarSnapshot()
    {
        var rig = new Rig();
        await SeedAsync(rig, "{}", Snapshot("970611234", 47.01, "2025-01-01T09:00:00Z"));

        await Assert.That(rig.Alarms()).IsEmpty();
    }

    [Test]
    public async Task AServerWithoutASarTree_StillAnswersForTheNames()
    {
        var rig = new Rig();
        rig.Hears(Vessels + "211234567");

        await Assert.That(await SeedAsync(rig, "{}", sar: null)).IsFalse();
        await Assert.That(await SeedAsync(rig,
            """{"urn:mrn:imo:mmsi:211234567":{"name":"Salty Breeze"} }""", sar: null)).IsTrue();
        await Assert.That(await SeedAsync(rig, vessels: null, sar: "{}")).IsNull();
    }
}

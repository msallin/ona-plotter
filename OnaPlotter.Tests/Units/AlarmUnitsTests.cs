using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary>The helm's units and the alarms: they are in the text of an alarm,
/// and in nothing that decides it.</summary>
public class AlarmUnitsTests
{
    private const string Beacon = "vessels.urn:mrn:imo:mmsi:970012345";

    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static IAlarmRule[] Rules() =>
    [
        new ShallowAlarmRule(), new AnchorDragAlarmRule(), new AnchorTideAlarmRule(TestClock.New()), new WindShiftAlarmRule(),
        new AisSartAlarmRule(), TestCpaRule.Create(),
    ];

    private static AisVessel Vessel(string context, string? name, double lat, double lon, double cogDeg, double sogMs)
    {
        var v = TestAis.Vessel(context).With(v => v.Name = name);
        v.Latitude = lat;
        v.Longitude = lon;
        v.CourseOverGround = cogDeg * GeoMath.DegToRad;
        v.SpeedOverGround = sogMs;
        v.LastAisSeen = Now;
        return v;
    }

    [Test]
    public async Task ABoatInFeetAndMiles_IsAlarmedAsOneInMetres()
    {
        int raised = 0;
        for (int seed = 0; seed < 40; seed++)
        {
            var rng = new Random(seed);
            double In(double min, double max) => min + rng.NextDouble() * (max - min);
            var time = new FakeTimeProvider(Now);
            var settings = new FakeSettings
            {
                // Entered in feet: between two tenths of a metre.
                DepthAlarmThreshold = Unit.Feet.ToSi(rng.Next(5, 20)),
                AnchorTideSafetyMargin = Unit.Feet.ToSi(rng.Next(0, 5)),
                CpaSailingArea = CpaSailingArea.Custom,
                CpaAlarmNm = In(0.05, 0.5),
                CpaWarnNm = In(0.5, 1),
                WindShiftLookbackMinutes = 1,
            };
            var units = new FakeUnitPreferences();
            var metres = AlarmManagerFactory.Create(Rules(), time, settings);
            var feet = AlarmManagerFactory.Create(Rules(), time, settings, units: units);
            UnitSystem[] systems = [.. Enum.GetValues<UnitChoice>().Select(c => c.Units()).OfType<UnitSystem>()];
            for (int step = 0; step < 30; step++)
            {
                time.Advance(TimeSpan.FromSeconds(10));
                units.Set(systems[rng.Next(systems.Length)]);
                var nav = new NavigationData(time);
                nav.ApplyPosition(47, -3);
                nav.Apply("navigation.speedOverGround", In(0, 6));
                nav.Apply("navigation.courseOverGroundTrue", In(0, 6.28));
                nav.Apply("environment.depth.belowKeel", In(0.5, 8));
                nav.Apply("environment.wind.speedTrue", In(0, 12));
                nav.Apply("environment.wind.directionTrue", In(0, 6.28));
                nav.Apply("environment.tide.heightNow", In(1, 5));
                nav.Apply("environment.tide.heightLow", In(0, 1));
                nav.ApplyString("environment.tide.timeLow", time.GetUtcNow().AddHours(In(1, 9)).UtcDateTime.ToString("o"));
                if (rng.Next(2) == 0)
                {
                    nav.ApplyAnchorPosition(47, -3);
                    nav.Apply("navigation.anchor.maxRadius", 30);
                    nav.Apply("navigation.anchor.currentRadius", In(10, 60));
                }
                AisVessel[] vessels =
                [
                    Vessel("vessels.a", "ALPHA", 47 + In(-0.02, 0.02), -3 + In(-0.02, 0.02), In(0, 360), In(0, 8)),
                    Vessel(Beacon, null, 47.01, -3, 0, 0),
                ];
                metres.Evaluate(nav, () => vessels);
                feet.Evaluate(nav, () => vessels);
                raised += metres.AllActiveAlarms.Count;

                await Assert.That(feet.AllActiveAlarms.Select(Verdict)).IsEquivalentTo(metres.AllActiveAlarms.Select(Verdict),
                    TUnit.Assertions.Enums.CollectionOrdering.Matching).Because($"seed {seed}, step {step}");
            }
        }
        await Assert.That(raised).IsGreaterThan(2000).Because("the scenarios must alarm");
    }

    private static string Verdict(AlarmInfo a) => $"{a.RuleId} {a.TargetKey} {a.Severity} {a.TimeToEventMinutes} {a.Audible}";

    private static AlarmEvaluationContext In(UnitSystem units, NavigationData nav, FakeSettings? settings = null,
        params AisVessel[] vessels) =>
        new(nav, vessels, settings ?? new FakeSettings(), Now, _ => false) { Units = units };

    [Test]
    public async Task Shallow_AndDragging_InFeet()
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("environment.depth.belowKeel", 2.3);
        nav.ApplyAnchorPosition(47, -3);
        nav.Apply("navigation.anchor.maxRadius", 30);
        nav.Apply("navigation.anchor.currentRadius", 42);
        var ctx = In(UnitSystem.NauticalImperialUs, nav, new FakeSettings { DepthAlarmThreshold = 3 });

        await Assert.That(new ShallowAlarmRule().Check(ctx)!.Message).IsEqualTo("Depth 7.5 ft < 9.8 ft");
        await Assert.That(new AnchorDragAlarmRule().Check(ctx)!.Message).IsEqualTo("Dragging: 138 ft / 98 ft radius");
    }

    [Test]
    public async Task AnchorTide_InFeet_WithAFarStationInMiles()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyAnchorPosition(47, -3);
        nav.Apply("environment.depth.belowKeel", 2.0);
        nav.Apply("environment.tide.heightNow", 3.0);
        nav.Apply("environment.tide.heightLow", 0.5);
        nav.ApplyString("environment.tide.timeLow", Now.AddHours(3).ToString("o"));
        nav.Apply("environment.tide.stationDistance", 80_000);

        string message = new AnchorTideAlarmRule(TestClock.New()).Check(In(UnitSystem.ImperialUs, nav))!.Message;

        await Assert.That(message).Contains("(1.6 ft short)");
        await Assert.That(message).Contains("tide station 50 mi away");
    }

    [Test]
    public async Task DistancesToOthers_AreInTheHelmsDistances()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(47, -3);
        string beacon = new AisSartAlarmRule().Only(In(UnitSystem.Metric, nav, null, Vessel(Beacon, "RAFT", 47.01, -3, 0, 0)))!.Message;
        await Assert.That(beacon).IsEqualTo("RAFT 1.11 km");
        await Assert.That(CpaAlarmFormat.Message("ALPHA", 463, 5.4, "", UnitSystem.Metric)).IsEqualTo("ALPHA: CPA 0.46 km T -5′");
        await Assert.That(CpaAlarmFormat.Message("ALPHA", 463, -1, "", UnitSystem.ImperialUk)).IsEqualTo("ALPHA: CPA 0.29 mi passing");
    }

    [Test]
    public async Task AServerPluginsAlarm_ReadsInTheHelmsUnits_Too()
    {
        const string key = "urn:mrn:imo:mmsi:235009802";
        var store = new ServerNotificationStore(new FakeTimeProvider(Now));
        store.Apply(CollisionAlertPaths.Prefix + key, "alarm", "Collision risk with BRAVO",
            collision: new CollisionAlertData("vessels." + key, "ais", 926, 360, 4100, Math.PI, 5));
        var rule = new CollisionAlertsAlarmRule(store, NoopNotificationsApi.Instance, TestNotificationMonitor.Create(),
            new CpaThreatEvaluator(new MooredVesselTracker()));

        await Assert.That(rule.CheckMany(In(UnitSystem.Metric, new NavigationData(TestClock.New()))).Single().Message).Contains("CPA 0.93 km T -6′");
    }

    [Test]
    public async Task Approach_InFeet()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCourseNextPointPosition(47, -3);
        nav.Apply("navigation.course.arrivalCircle", 50);
        nav.Apply("navigation.course.calcValues.distance", 40);

        var alarm = new WaypointApproachAlarmRule(new ServerNotificationStore(new FakeTimeProvider(Now)))
            .Check(In(UnitSystem.NauticalImperialUk, nav, new FakeSettings { ServerSideApproachAlarms = false }));

        await Assert.That(alarm!.Message).IsEqualTo("131 ft to waypoint");
    }

    [Test]
    public async Task AChangeOfUnits_WritesAStandingAlarmAgain_AndSoundsNoneNew()
    {
        var time = new FakeTimeProvider(Now);
        var units = new FakeUnitPreferences();
        var manager = AlarmManagerFactory.Create([new ShallowAlarmRule()], time, new FakeSettings { DepthAlarmThreshold = 3 }, units: units);
        int sounded = 0;
        manager.OnAlarmChanged += _ => sounded++;
        var nav = new NavigationData(time);
        nav.Apply("environment.depth.belowKeel", 2.3);
        manager.Evaluate(nav, () => []);
        await Assert.That(manager.ActiveAlarms.Single().Message).IsEqualTo("Depth 2.3 m < 3.0 m");

        units.Set(UnitSystem.NauticalImperialUs);
        time.Advance(TimeSpan.FromSeconds(2));
        manager.Evaluate(nav, () => []);

        await Assert.That(manager.ActiveAlarms.Single().Message).IsEqualTo("Depth 7.5 ft < 9.8 ft");
        await Assert.That(sounded).IsEqualTo(1);
    }

    [Test]
    public async Task TheReadinessLine_TellsTheDepthInTheHelmsUnit()
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("environment.depth.belowKeel", 5);
        var line = AlarmReadiness.For(AlarmRuleId.Shallow, new FakeSettings(), nav, new OnaPlotter.Services.Weather.WeatherForecastStore(),
            Now, UnitSystem.NauticalImperialUs);
        await Assert.That(line!.Value.Text).IsEqualTo("Measured below the keel: now 16.4 ft.");
    }
}

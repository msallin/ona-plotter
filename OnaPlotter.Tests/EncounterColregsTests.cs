using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="EncounterColregs"/>: the duty the banner, the popup and the
/// vessel list name for a target. Own ship at 47N 8E, heading north at 5 m/s
/// where nothing else is said; the plain geometry is in
/// <see cref="ColregsTests"/>.
/// </summary>
public class EncounterColregsTests
{
    private const double OwnLat = 47.0, OwnLon = 8.0;
    private static readonly double MPerDegLon = 111_320.0 * Math.Cos(OwnLat * Math.PI / 180.0);
    private static readonly DateTime T0 = TestClock.FixedUtcNow;

    private static NavigationData Own(double? cogDeg = 0, double? sogMs = 5)
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        if (cogDeg is { } cog) nav.Apply("navigation.courseOverGroundTrue", cog * Math.PI / 180);
        if (sogMs is { } sog) nav.Apply("navigation.speedOverGround", sog);
        return nav;
    }

    private static AisVessel Target(double northM, double eastM, double? cogDeg, double? sogMs, string? state = null)
        => TestAis.Vessel("vessels.urn:mrn:imo:mmsi:211000001").With(v =>
        {
            v.Latitude = OwnLat + northM / 111_320.0;
            v.Longitude = OwnLon + eastM / MPerDegLon;
            v.CourseOverGround = cogDeg * Math.PI / 180;
            v.SpeedOverGround = sogMs;
            v.PositionUpdatedUtc = T0;
            v.NavigationState = state;
        });

    private static CpaThreatEvaluator NewEvaluator() => new(new MooredVesselTracker());

    /// <summary>The label at <see cref="T0"/> plus <paramref name="seconds"/>.
    /// Without an evaluator that judged the target before, it is the geometry
    /// of the moment.</summary>
    private static string Read(NavigationData own, AisVessel target, Colregs.VesselType ownType = Colregs.VesselType.Power,
        CpaThreatEvaluator? evaluator = null, double seconds = 0)
    {
        var now = T0.AddSeconds(seconds);
        var at = AisDeadReckoning.PositionAt(target, now)!.Value;
        return EncounterColregs.Of(evaluator ?? NewEvaluator(), own,
            new FakeSettings { OwnVesselType = ownType }, target, at, now) is { } r
            ? $"{r.Category} {r.Role}"
            : "none";
    }

    private static string Role(Colregs.VesselType ownType, string? state, double northM, double eastM, double cogDeg, double sogMs)
    {
        string[] read = Read(Own(), Target(northM, eastM, cogDeg, sogMs, state), ownType).Split(' ');
        return read[^1];
    }

    [Test]
    //         own      reported by the target        head-on    crossing S crossing P
    [Arguments(Colregs.VesselType.Power, null, "GiveWay", "GiveWay", "StandOn")]
    [Arguments(Colregs.VesselType.Sail, null, "StandOn", "StandOn", "StandOn")]
    [Arguments(Colregs.VesselType.Power, "motoring", "GiveWay", "GiveWay", "StandOn")]
    [Arguments(Colregs.VesselType.Power, "not under command", "GiveWay", "GiveWay", "GiveWay")]
    [Arguments(Colregs.VesselType.Sail, "not under command", "GiveWay", "GiveWay", "GiveWay")]
    [Arguments(Colregs.VesselType.Power, "restricted manouverability", "GiveWay", "GiveWay", "GiveWay")]
    [Arguments(Colregs.VesselType.Sail, "restricted manouverability", "GiveWay", "GiveWay", "GiveWay")]
    [Arguments(Colregs.VesselType.Power, "fishing", "GiveWay", "GiveWay", "GiveWay")]
    [Arguments(Colregs.VesselType.Sail, "trawling", "GiveWay", "GiveWay", "GiveWay")]
    [Arguments(Colregs.VesselType.Power, "constrained by draft", "GiveWay", "GiveWay", "None")]
    [Arguments(Colregs.VesselType.Sail, "constrained by draft", "None", "None", "None")]
    public async Task TheReportedStateAndTheOwnTypeDecideTheRole(
        Colregs.VesselType ownType, string? state, string headOn, string crossingS, string crossingP)
    {
        await Assert.That(Role(ownType, state, 1000, 0, 180, 5)).IsEqualTo(headOn);
        await Assert.That(Role(ownType, state, 1000, 1000, 270, 5)).IsEqualTo(crossingS);
        await Assert.That(Role(ownType, state, 1000, -1000, 90, 5)).IsEqualTo(crossingP);
        // Whoever overtakes gives way, whatever either vessel is.
        await Assert.That(Role(ownType, state, 500, 0, 0, 2)).IsEqualTo("GiveWay");
        await Assert.That(Role(ownType, state, -500, 0, 0, 9)).IsEqualTo("StandOn");
    }

    [Test]
    public async Task WithoutADuty_TheCategoryStays()
    {
        await Assert.That(Read(Own(), Target(1000, -1000, 90, 5, "constrained by draft")))
            .IsEqualTo("CrossingFromPort None");
    }

    [Test]
    public async Task TheShipType_GivesNoPriorityToAFishingVesselThatIsNotFishing()
    {
        var trawler = Target(1000, -1000, 90, 5);
        trawler.ShipType = "Fishing";
        await Assert.That(Read(Own(), trawler)).IsEqualTo("CrossingFromPort StandOn");
    }

    [Test]
    public async Task ASailingTarget_HasPriorityOverPower()
    {
        var sailing = Target(1000, -1000, 90, 5);
        sailing.ShipType = "Sailing";
        await Assert.That(Read(Own(), sailing)).IsEqualTo("CrossingFromPort GiveWay");
    }

    [Test]
    [Arguments("moored")]
    [Arguments("anchored")]
    [Arguments("aground")]
    public async Task ATargetAtRest_HasNoDuties_UnlessItsSpeedSaysItLeft(string state)
    {
        await Assert.That(Read(Own(), Target(1000, 1000, 270, 0.9, state))).IsEqualTo("none");
        await Assert.That(Read(Own(), Target(1000, 1000, 270, 5, state))).IsEqualTo("CrossingFromStarboard GiveWay");
    }

    [Test]
    public async Task OwnShipAtAnchor_HasNoDuties()
    {
        // 0.4 m/s is a boat sheering about its anchor, and without an anchor
        // one that ghosts along.
        var own = Own(sogMs: 0.4);
        var ferry = Target(1000, 0, 180, 8);
        await Assert.That(Read(own, ferry)).IsEqualTo("HeadOn GiveWay");

        own.ApplyAnchorPosition(OwnLat, OwnLon);
        own.Apply("navigation.anchor.maxRadius", 40.0);
        await Assert.That(Read(own, ferry)).IsEqualTo("none");
    }

    [Test]
    public async Task WithoutTheMotionOfBoth_NoDuty()
    {
        var target = Target(1000, 0, 180, 5);
        await Assert.That(Read(Own(cogDeg: null), target)).IsEqualTo("none");
        await Assert.That(Read(Own(sogMs: null), target)).IsEqualTo("none");
        await Assert.That(Read(new NavigationData(), target)).IsEqualTo("none");
        await Assert.That(Read(Own(), Target(1000, 0, null, 5))).IsEqualTo("none");
        await Assert.That(Read(Own(), Target(1000, 0, 180, null))).IsEqualTo("none");
    }

    [Test]
    public async Task WhereNoRuleFits_NoDuty()
    {
        // Abreast on the same course, a little faster and drawing apart astern.
        await Assert.That(Read(Own(), Target(-500, 200, 0, 3))).IsEqualTo("none");
    }

    // --- an overtaking lasts until past and clear ----------------------------

    // A boat on 000 at 8 kn passes 35 m ahead of one on 030 at 5 kn. The slower
    // boat's motion as the faster one sees it, m/s.
    private const double Fast = 8 * 0.514444, Slow = 5 * 0.514444;
    private static readonly double DriftNorth = Slow * Math.Cos(Math.PI / 6) - Fast;
    private static readonly double DriftEast = Slow * Math.Sin(Math.PI / 6);

    /// <summary>The slower boat, seen from the faster one,
    /// <paramref name="seconds"/> from the closest approach.</summary>
    private static (double North, double East) SlowFromFast(double seconds)
    {
        double drift = Math.Sqrt(DriftNorth * DriftNorth + DriftEast * DriftEast);
        return (-35 * DriftEast / drift + DriftNorth * seconds, 35 * DriftNorth / drift + DriftEast * seconds);
    }

    private static AisVessel Reported(AisVessel v, double seconds)
    {
        v.PositionUpdatedUtc = T0.AddSeconds(seconds);
        return v;
    }

    /// <summary>The labels of one pass, judged every 10 s from 400 s before the
    /// closest approach on.</summary>
    private static HashSet<string> LabelsOfAPass(bool weAreFaster, Colregs.VesselType ownType, CpaThreatEvaluator? shared)
    {
        var own = weAreFaster ? Own(0, Fast) : Own(30, Slow);
        var judged = CpaOwnState.From(own, CpaZones.Coastal)!.Value;
        var labels = new HashSet<string>();
        for (int s = -400; s <= 0; s += 10)
        {
            var (north, east) = SlowFromFast(s);
            var target = Reported(weAreFaster ? Target(north, east, 30, Slow) : Target(-north, -east, 0, Fast), s);
            shared?.Assess(target, judged, T0.AddSeconds(s));
            labels.Add(Read(own, target, ownType, shared, s));
        }
        return labels;
    }

    [Test]
    [Arguments(true, Colregs.VesselType.Power, "Overtaking GiveWay", "CrossingFromPort StandOn")]
    [Arguments(true, Colregs.VesselType.Sail, "Overtaking GiveWay", "CrossingFromPort StandOn")]
    [Arguments(false, Colregs.VesselType.Power, "BeingOvertaken StandOn", "CrossingFromStarboard GiveWay")]
    public async Task AnOvertaking_StaysOne_WhateverTheBearingBecomes(
        bool weAreFaster, Colregs.VesselType ownType, string expected, string byBearingAlone)
    {
        await Assert.That(LabelsOfAPass(weAreFaster, ownType, NewEvaluator())).IsEquivalentTo([expected]);
        await Assert.That(LabelsOfAPass(weAreFaster, ownType, null)).Contains(byBearingAlone);
    }

    [Test]
    public async Task EverySurface_NamesTheDutyOfTheOvertaking()
    {
        // 100 s before the closest approach the bearing reads as a crossing
        // from port, which would say "Stand on".
        var time = new FakeTimeProvider(new DateTimeOffset(T0));
        var tracker = new MooredVesselTracker();
        var evaluator = new CpaThreatEvaluator(tracker);
        var settings = new FakeSettings();
        var own = new NavigationData(time);
        var store = TestAis.Store(time);
        const string context = "vessels.urn:mrn:imo:mmsi:211000001";
        var notifications = new ServerNotificationStore(time);
        var layer = new FakeAisLayer();
        var rule = TestCpaRule.Create(tracker: tracker, evaluator: evaluator);
        var pluginRule = new CollisionAlertsAlarmRule(notifications, NoopNotificationsApi.Instance,
            TestNotificationMonitor.Create(), evaluator);
        var threats = TestTargetThreats.Create(evaluator, notifications: notifications);
        var chart = new AisLayerController(layer.Chart, store, tracker, threats, settings, new FakeUnitPreferences(), time,
            NullLogger<AisLayerController>.Instance);
        var list = new VesselListBuilder(threats);
        AlarmInfo? banner = null;
        AlarmEvaluationContext ctx = default;
        for (int s = -300; s <= -100; s += 10)
        {
            var now = T0.AddSeconds(300 + s);
            time.SetUtcNow(new DateTimeOffset(now));
            own.ApplyPosition(OwnLat, OwnLon);
            own.Apply("navigation.courseOverGroundTrue", 0.0);
            own.Apply("navigation.speedOverGround", Fast);
            var (north, east) = SlowFromFast(s);
            store.Apply(context, "navigation.courseOverGroundTrue", Math.PI / 6);
            store.Apply(context, "navigation.speedOverGround", Slow);
            store.Apply(context, "navigation.position", JsonSerializer.SerializeToElement(new
            {
                latitude = OwnLat + north / 111_320.0,
                longitude = OwnLon + east / MPerDegLon,
            }));
            ctx = new AlarmEvaluationContext(own, store.GetVessels(), settings, now, _ => false);
            banner = rule.Only(ctx);
        }
        chart.Push(own);
        var row = list.Get(store, own, settings, ctx.Now).Single();
        notifications.Apply(CollisionAlertPaths.Prefix + "urn:mrn:imo:mmsi:211000001", "alarm", "m",
            collision: new CollisionAlertData(context, "ais", 35, 100, 230, 0, 5));

        await Assert.That(banner!.Message).EndsWith(" - Overtaking, Give way");
        await Assert.That(pluginRule.Only(ctx)!.Message).EndsWith(" - Overtaking, Give way");
        await Assert.That(layer.V(0)[0].ColregsLabel).IsEqualTo("Overtaking");
        await Assert.That(layer.V(0)[0].ColregsRole).IsEqualTo("Give way");
        await Assert.That(row.ColregsLabel).IsEqualTo("Overtaking");
        await Assert.That(row.ColregsRole).IsEqualTo(Colregs.Role.GiveWay);
    }
}

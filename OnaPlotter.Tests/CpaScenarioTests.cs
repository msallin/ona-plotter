using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The own CPA alarm end to end, in the encounters a helm meets: real
/// <see cref="AisStore"/> and <see cref="NavigationData"/>, the shared
/// <see cref="CpaThreatEvaluator"/>, <see cref="CpaAlarmRule"/> through
/// <see cref="AlarmManager"/> (the banner) and <see cref="AisLayerController"/>
/// (the chart chip), on a <see cref="FakeTimeProvider"/>. Boats move on
/// straight tracks from their start positions (metres north / east of an
/// origin in the English Channel); speeds in knots. Coastal limits unless
/// stated: warning 0.5 nm / 12 min, alarm 0.25 nm / 6 min, passing 50 m.
/// The settings migration matrix lives in <see cref="CpaSettingsTests"/>.
/// </summary>
public class CpaScenarioTests
{
    private const double Kn = 0.514444;
    private const double OriginLat = 50.0, OriginLon = -1.0;
    private static readonly double MPerDegLon = 111_320.0 * Math.Cos(OriginLat * Math.PI / 180.0);

    private sealed class Boat(string context, string name, double north, double east, double cogDeg, double kn)
    {
        public string Context { get; } = context;
        public string Name { get; } = name;
        public double North { get; set; } = north;
        public double East { get; set; } = east;
        public double CogDeg { get; set; } = cogDeg;
        public double Kn { get; set; } = kn;
        /// <summary>False: the boat sends no position this step (its last
        /// fix is dead reckoned).</summary>
        public bool Reports { get; set; } = true;
        /// <summary>False: the transponder sends no COG (common at rest).</summary>
        public bool SendsCog { get; set; } = true;
        public string? NavState { get; set; }
    }

    private sealed class ChartJs : IMapAisJs
    {
        public Dictionary<string, AisVesselPayload> Latest { get; } = new(StringComparer.Ordinal);
        public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update)
        {
            foreach (var v in update.Vessels) Latest[v.Context] = v;
            return Task.FromResult(true);
        }
        public Task SetAtonsAsync(AtonPayload[] atons) => Task.CompletedTask;
        public Task SetAtonsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetAisLabelsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetOwnMmsiAsync(string mmsi) => Task.CompletedTask;
        public Task SetOwnCallsignAsync(string callsign) => Task.CompletedTask;
        public Task SetHarborModeAsync(bool enabled) => Task.CompletedTask;
        public Task<bool> FocusVesselAsync(string context) => Task.FromResult(false);
    }

    private sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public FakeSettings Settings { get; } = new();
        public InMemoryKeyValueStore Kv { get; } = new();
        public NavigationData Own { get; }
        public AisStore Ais { get; }
        public FakeCollisionAlertSource Source { get; } = new();
        public AlarmManager Manager { get; private set; }
        public AisLayerController Chart { get; private set; }
        public ChartJs Js { get; } = new();
        public List<Boat> Boats { get; } = [];
        /// <summary>Every change of the sounding alarm, as "Severity:target".</summary>
        public List<string> Sounded { get; } = [];
        /// <summary>False: own GPS sends no position (fix goes stale).</summary>
        public bool OwnReports { get; set; } = true;

        private readonly DateTime _t0 = TestClock.FixedUtcNow;
        private readonly double _ownCogDeg, _ownKn;
        private double _ownNorth, _ownEast, _lastT;

        public Rig(double ownKn = 6, double ownCogDeg = 0)
        {
            _ownKn = ownKn;
            _ownCogDeg = ownCogDeg;
            Own = new NavigationData(Time);
            Ais = new AisStore(Time);
            (Manager, Chart) = Build();
        }

        private (AlarmManager, AisLayerController) Build()
        {
            var tracker = new MooredVesselTracker();
            var evaluator = new CpaThreatEvaluator(tracker);
            var manager = AlarmManagerFactory.Create(
                [TestCpaRule.Create(Source, tracker, evaluator)], Time, Settings, Kv);
            manager.OnAlarmChanged += a => { if (a is not null) Sounded.Add($"{a.Severity}:{a.TargetKey}"); };
            var chart = new AisLayerController(Js, Ais, tracker, evaluator, Settings, Source,
                new ServerNotificationStore(Time), manager, Time);
            return (manager, chart);
        }

        /// <summary>A page reload: new manager, evaluator and chart on the
        /// same storage.</summary>
        public async Task Reload()
        {
            (Manager, Chart) = Build();
            await Manager.InitializeAsync();
        }

        public void Anchor(double radiusM)
        {
            Own.ApplyAnchorPosition(OriginLat, OriginLon);
            Own.Apply("navigation.anchor.maxRadius", radiusM);
        }

        public Boat Boat(string name, double north, double east, double cogDeg, double kn)
        {
            var b = new Boat($"vessels.urn:mrn:imo:mmsi:23500{Boats.Count:D4}", name, north, east, cogDeg, kn);
            Boats.Add(b);
            return b;
        }

        /// <summary>Moves everyone to <paramref name="seconds"/> after the
        /// start, sends the reports and runs one alarm evaluation.</summary>
        public void At(double seconds)
        {
            double dt = seconds - _lastT;
            _lastT = seconds;
            Time.SetUtcNow(new DateTimeOffset(_t0.AddSeconds(seconds)));
            double oc = _ownCogDeg * Math.PI / 180;
            _ownNorth += Math.Cos(oc) * _ownKn * Kn * dt;
            _ownEast += Math.Sin(oc) * _ownKn * Kn * dt;
            if (OwnReports)
                Own.ApplyPosition(OriginLat + _ownNorth / 111_320.0, OriginLon + _ownEast / MPerDegLon);
            Own.Apply("navigation.courseOverGroundTrue", oc);
            Own.Apply("navigation.speedOverGround", _ownKn * Kn);
            foreach (var b in Boats)
            {
                double c = b.CogDeg * Math.PI / 180;
                b.North += Math.Cos(c) * b.Kn * Kn * dt;
                b.East += Math.Sin(c) * b.Kn * Kn * dt;
                Ais.Apply(b.Context, "name", b.Name);
                if (b.SendsCog) Ais.Apply(b.Context, "navigation.courseOverGroundTrue", c);
                Ais.Apply(b.Context, "navigation.speedOverGround", b.Kn * Kn);
                if (b.NavState is not null)
                    Ais.Apply(b.Context, "navigation.state", b.NavState);
                if (b.Reports)
                    Ais.Apply(b.Context, "navigation.position", JsonSerializer.SerializeToElement(new
                    {
                        latitude = OriginLat + b.North / 111_320.0,
                        longitude = OriginLon + b.East / MPerDegLon,
                    }));
            }
            Manager.Evaluate(Own, Ais.GetVessels());
        }

        /// <summary>The boat's banner: "alarm", "warn" or "none".</summary>
        public string Banner(Boat b)
        {
            var a = Manager.AllActiveAlarms.FirstOrDefault(x => x.TargetKey == b.Context);
            return a is null ? "none" : a.Severity == AlarmSeverity.Danger ? "alarm" : "warn";
        }

        public AlarmInfo? Alarm(Boat b) => Manager.AllActiveAlarms.FirstOrDefault(x => x.TargetKey == b.Context);

        /// <summary>The boat's chart chip after a push.</summary>
        public async Task<AisVesselPayload> Chip(Boat b)
        {
            await Chart.PushAsync(Own);
            return Js.Latest[b.Context];
        }
    }

    /// <summary>A boat heading west at <paramref name="kn"/> that crosses
    /// the course line of own ship (north at <paramref name="ownKn"/>)
    /// <paramref name="aheadM"/> ahead of the bow in <paramref name="inS"/>
    /// seconds; negative ahead is astern.</summary>
    private static Boat Crosser(Rig r, double aheadM, double inS, double kn = 6, double ownKn = 6)
        => r.Boat("CROSSER", aheadM + ownKn * Kn * inS, kn * Kn * inS, 270, kn);

    // --- crossings ----------------------------------------------------------

    [Test]
    public async Task CrossingAhead_200m_In4Min_Alarm_Chip_Agrees()
    {
        var r = new Rig();
        var b = Crosser(r, 200, 240);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
        await Assert.That(r.Alarm(b)!.Audible).IsTrue();
        var chip = await r.Chip(b);
        await Assert.That(chip.CpaThreat).IsEqualTo("alarm");
        await Assert.That(chip.Pulse).IsTrue();
    }

    [Test]
    public async Task CrossingAhead_600m_In8Min_SilentWarning()
    {
        var r = new Rig();
        var b = Crosser(r, 600, 480);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        await Assert.That(r.Alarm(b)!.Audible).IsFalse();
        await Assert.That(r.Sounded).IsEmpty();
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("warn");
    }

    [Test]
    public async Task CrossingAhead_600m_WarningSoundOn_Beeps()
    {
        var r = new Rig();
        r.Settings.CpaWarnAudible = true;
        var b = Crosser(r, 600, 480);
        r.At(0);
        await Assert.That(r.Alarm(b)!.Audible).IsTrue();
        await Assert.That(r.Sounded).IsEquivalentTo(new[] { $"Warn:{b.Context}" });
    }

    [Test]
    public async Task SameCrossing_200mAstern_Quiet()
    {
        var r = new Rig();
        var b = Crosser(r, -200, 240);
        for (int t = 0; t <= 240; t += 10)
        {
            r.At(t);
            await Assert.That(r.Banner(b)).IsEqualTo("none").Because($"t={t}s");
        }
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("none");
    }

    [Test]
    public async Task WakeCrosser_OneMinuteBehind_Quiet()
    {
        // Crosses our track a minute after we passed: 185 m astern at 6 kn.
        var r = new Rig();
        var b = Crosser(r, -6 * Kn * 60, 180);
        for (int t = 0; t <= 200; t += 10)
        {
            r.At(t);
            await Assert.That(r.Banner(b)).IsEqualTo("none").Because($"t={t}s");
        }
    }

    // --- head-on, overtaking, parallel ----------------------------------------

    [Test]
    public async Task HeadOn_Passing30m_Alarm()
    {
        // 6 kn each, 5 min apart.
        var r = new Rig();
        var b = r.Boat("HEADON", 12 * Kn * 300, 30, 180, 6);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    [Test]
    public async Task HeadOn_Passing80m_QuietAlongTheCoast_WarningOffshore()
    {
        var coastal = new Rig();
        var c = coastal.Boat("HEADON", 12 * Kn * 300, 80, 180, 6);
        for (int t = 0; t <= 320; t += 20)
        {
            coastal.At(t);
            await Assert.That(coastal.Banner(c)).IsEqualTo("none").Because($"t={t}s");
        }

        // Offshore passing distance 100 m: 15 min out it warns.
        var offshore = new Rig();
        offshore.Settings.CpaSailingArea = CpaSailingArea.Offshore;
        var o = offshore.Boat("HEADON", 12 * Kn * 900, 80, 180, 6);
        offshore.At(0);
        await Assert.That(offshore.Banner(o)).IsEqualTo("warn");
    }

    [Test]
    public async Task OvertakenFromAstern_Passing40m_WarnsThenAlarmsInsideSixMinutes()
    {
        // A boat 1 kn faster, 200 m astern, 40 m to starboard: 6.5 min to
        // the closest approach. Warning now; the alarm once inside 6 min.
        var r = new Rig();
        var b = r.Boat("OVERTAKER", -1 * Kn * 390, 40, 0, 7);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        r.At(20);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        r.At(31);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    [Test]
    public async Task OvertakenFromAstern_Passing70m_Quiet()
    {
        var r = new Rig();
        var b = r.Boat("OVERTAKER", -1 * Kn * 300, 70, 0, 7);
        for (int t = 0; t <= 400; t += 20)
        {
            r.At(t);
            await Assert.That(r.Banner(b)).IsEqualTo("none").Because($"t={t}s");
        }
    }

    [Test]
    public async Task ParallelInAChannel_80m_SameSpeed_Quiet()
    {
        var r = new Rig();
        var b = r.Boat("PARALLEL", 0, 80, 0, 6);
        r.At(0);
        r.At(10);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("none");
    }

    // --- stopped and moored targets -------------------------------------------

    [Test]
    public async Task StoppedBoatDeadAhead_At6Kn_AlarmsAboutTwoMinutesOut()
    {
        // Harbour limits for a stopped boat: warning from 5 min, alarm
        // from 2 min (370 m at 6 kn).
        var r = new Rig();
        var b = r.Boat("STOPPED", 6 * Kn * 150, 0, 0, 0);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        r.At(25);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        r.At(32);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    [Test]
    public async Task StoppedBoat40mOffOurTrack_SilentWarningNeverAlarm()
    {
        // Outside the 15 m harbour alarm passing distance; inside the
        // coastal 50 m the warning keeps.
        var r = new Rig();
        var b = r.Boat("STOPPED", 6 * Kn * 150, 40, 0, 0);
        for (int t = 0; t <= 160; t += 10)
        {
            r.At(t);
            await Assert.That(r.Banner(b)).IsNotEqualTo("alarm").Because($"t={t}s");
        }
        await Assert.That(r.Sounded).IsEmpty();
    }

    [Test]
    public async Task StoppedBoat80mOffOurTrack_Quiet()
    {
        var r = new Rig();
        var b = r.Boat("STOPPED", 6 * Kn * 150, 80, 0, 0);
        for (int t = 0; t <= 160; t += 10)
        {
            r.At(t);
            await Assert.That(r.Banner(b)).IsEqualTo("none").Because($"t={t}s");
        }
    }

    [Test]
    public async Task Marina_MooredHull30mDeadAhead_Alarm()
    {
        var r = new Rig(ownKn: 1.5);
        var b = r.Boat("BERTH", 30, 0, 0, 0);
        b.NavState = "moored";
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    [Test]
    public async Task Marina_MooredHull120mAhead_SilentWarningOnly()
    {
        // 155 s out at 1.5 kn: inside the harbour warning time, not the
        // alarm's 2 min. No sound.
        var r = new Rig(ownKn: 1.5);
        var b = r.Boat("BERTH", 120, 0, 0, 0);
        b.NavState = "moored";
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        await Assert.That(r.Sounded).IsEmpty();
    }

    [Test]
    public async Task Marina_MooredHullBesideOurTrack_SilentWarning()
    {
        var r = new Rig(ownKn: 1.5);
        var b = r.Boat("BERTH", 30, 20, 0, 0);
        b.NavState = "moored";
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        await Assert.That(r.Sounded).IsEmpty();
    }

    [Test]
    public async Task NotUnderCommand_Drifting_NeverHarbourLimits()
    {
        // 800 m dead ahead at 6 kn: 259 s. Harbour limits would only warn
        // (alarm from 2 min); a NUC boat keeps the coastal alarm (6 min).
        var nuc = new Rig();
        var n = nuc.Boat("NUC", 800, 0, 90, 0.3);
        n.NavState = "not under command";
        nuc.At(0);
        await Assert.That(nuc.Banner(n)).IsEqualTo("alarm");

        var plain = new Rig();
        var p = plain.Boat("DRIFTER", 800, 0, 90, 0.3);
        plain.At(0);
        await Assert.That(plain.Banner(p)).IsEqualTo("warn");
    }

    // --- at anchor ----------------------------------------------------------

    [Test]
    public async Task AtAnchor_Swing60m_Passer55m_Alarm()
    {
        var r = new Rig(ownKn: 0);
        r.Anchor(60);
        var b = r.Boat("PASSER", -2 * Kn * 90, 55, 0, 2);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    [Test]
    public async Task AtAnchor_Swing60m_Passer70m_Quiet()
    {
        var r = new Rig(ownKn: 0);
        r.Anchor(60);
        var b = r.Boat("PASSER", -2 * Kn * 150, 70, 0, 2);
        for (int t = 0; t <= 170; t += 10)
        {
            r.At(t);
            await Assert.That(r.Banner(b)).IsEqualTo("none").Because($"t={t}s");
        }
    }

    [Test]
    public async Task AtAnchor_FastFerryPassing300m_WarnsNeverSounds()
    {
        // 8 kn keeps the coastal limits: inside the warning distance it
        // warns, all the way past; only the swing circle could sound.
        var r = new Rig(ownKn: 0);
        r.Anchor(60);
        var b = r.Boat("FERRY", -8 * Kn * 780, 300, 0, 8);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("none")
            .Because("13 min out: beyond the warning time");
        for (int t = 90; t <= 800; t += 20)
        {
            r.At(t);
            await Assert.That(r.Banner(b)).IsEqualTo("warn").Because($"t={t}s");
        }
        await Assert.That(r.Sounded).IsEmpty();
    }

    // --- class B slow targets -------------------------------------------------

    [Test]
    public async Task ClassBSlowTarget_WaitsForAReportInside()
    {
        // Own drifting; a dinghy heading west at 1 kn, 10 m north of us,
        // reported 62.5 m east (125 s out: outside the 2 min alarm).
        var r = new Rig(ownKn: 0.1);
        var b = r.Boat("DINGHY", 10, 62.5, 270, 0.5 / Kn);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        b.Reports = false;
        r.At(10);
        await Assert.That(r.Banner(b)).IsEqualTo("warn")
            .Because("dead reckoned inside, reported outside: no klaxon on a guess");
        r.At(20);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        b.Reports = true;
        r.At(30);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    [Test]
    public async Task ClassBSlowTarget_ReportFortyFiveSecondsOld_DeadReckoningRaises()
    {
        var r = new Rig(ownKn: 0.1);
        var b = r.Boat("DINGHY", 10, 62.5, 270, 0.5 / Kn);
        r.At(0);
        b.Reports = false;
        r.At(45);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    // --- hysteresis -----------------------------------------------------------

    [Test]
    public async Task Flicker_RaisesOnce_ClearsOnlyPastReleaseDistance()
    {
        // COG noise moves the bow crossing 0.24 / 0.26 / 0.24 / 0.29 nm:
        // one klaxon; 0.31 nm drops it to a warning.
        var r = new Rig();
        var b = Crosser(r, 0.24 * 1852, 240);
        r.At(0);
        double[] wander = [0.26, 0.24, 0.29];
        for (int i = 0; i < wander.Length; i++)
        {
            b.North += (wander[i] - (i == 0 ? 0.24 : wander[i - 1])) * 1852;
            r.At(2 * (i + 1));
            await Assert.That(r.Banner(b)).IsEqualTo("alarm").Because($"{wander[i]} nm");
        }
        await Assert.That(r.Sounded).IsEquivalentTo(new[] { $"Danger:{b.Context}" });
        b.North += (0.31 - 0.29) * 1852;
        r.At(8);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
    }

    [Test]
    public async Task HeadOn_HeldThirtySecondsPastTheClosestApproach()
    {
        // Passing 20 m at 12 kn closing, closest approach at t = 60 s.
        var r = new Rig();
        var b = r.Boat("HEADON", 12 * Kn * 60, 20, 180, 6);
        for (int t = 0; t <= 88; t += 4)
        {
            r.At(t);
            await Assert.That(r.Banner(b)).IsEqualTo("alarm").Because($"t={t}s");
        }
        r.At(92);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
        await Assert.That(r.Sounded).IsEquivalentTo(new[] { $"Danger:{b.Context}" });
    }

    [Test]
    public async Task AsternFlipFromCogNoise_HoldsTheAlarm_NoReRaise()
    {
        // A crossing 100 m ahead (closest approach 70 m, beyond the passing
        // distance) wobbles to 100 m astern and back.
        var r = new Rig();
        var b = Crosser(r, 100, 120);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
        b.North -= 200;
        r.At(2);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
        b.North += 200;
        r.At(4);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
        await Assert.That(r.Sounded).IsEquivalentTo(new[] { $"Danger:{b.Context}" });
    }

    // --- own ship stopped (drifting, not anchored) ------------------------------

    [Test]
    public async Task Drifting_FourKnotBoatPassing30mInTwoMinutes_Alarm()
    {
        // Own drifting at 0.3 kn (engine off, waiting): it can't get out of
        // the way, so the passing distance is at least 50 m.
        var r = new Rig(ownKn: 0.3);
        var b = r.Boat("RIB", -4 * Kn * 110, 30, 0, 4);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("alarm");
    }

    [Test]
    public async Task Drifting_SixKnotBoatPassing20mInTwoMinutes_Alarm()
    {
        var r = new Rig(ownKn: 0.3);
        var b = r.Boat("LAUNCH", -5.9 * Kn * 110, 20, 0, 5.9);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    [Test]
    public async Task Drifting_ShipPassing100mInThreeMinutes_Alarm()
    {
        // 8 kn keeps the coastal limits; a drifting boat alarms on the
        // alarm distance itself (0.25 nm), not just the passing distance.
        var r = new Rig(ownKn: 0.3);
        var b = r.Boat("SHIP", -8 * Kn * 180, 100, 0, 8);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    // --- per-tier passing on harbour / cut limits -------------------------------

    [Test]
    [Arguments(20.0, CpaSailingArea.Coastal)]
    [Arguments(40.0, CpaSailingArea.Coastal)]
    [Arguments(20.0, CpaSailingArea.Offshore)]
    [Arguments(40.0, CpaSailingArea.Offshore)]
    public async Task Overtaking_SlowerBoatCloseAbeam_AtLeastWarns(double offM, CpaSailingArea area)
    {
        // Own 6 kn overtaking a 3 kn boat: cut limits (alarm only within the
        // harbour 15 m), but the warning keeps the area's passing distance.
        var r = new Rig();
        r.Settings.CpaSailingArea = area;
        var b = r.Boat("SLOWER", 3 * Kn * 240, offM, 0, 3);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        await Assert.That(r.Sounded).IsEmpty();
    }

    [Test]
    public async Task SlowHeadOn_Passing30m_HeldThroughTheSwitchToHarbourLimits()
    {
        // 2.5 kn vs 2.9 kn head-on, passing 30 m, 200 s apart. The first
        // 30 s on the chosen limits (alarm); then harbour limits, where
        // 30 m only warns: the alarm already raised holds until it would
        // also be released on the coastal limits.
        var r = new Rig(ownKn: 2.5);
        var b = r.Boat("DAYSAILER", 5.4 * Kn * 200, 30, 180, 2.9);
        var seen = new List<string>();
        for (int t = 0; t <= 200; t += 5)
        {
            r.At(t);
            seen.Add(r.Banner(b));
        }
        await Assert.That(seen).DoesNotContain("none");
        await Assert.That(seen[0]).IsEqualTo("alarm");
        await Assert.That(seen.Take(30).Distinct().ToArray()).IsEquivalentTo(new[] { "alarm" })
            .Because("held across the switch to harbour limits at 30 s");
        await Assert.That(r.Sounded).IsEquivalentTo(new[] { $"Danger:{b.Context}" });
    }

    [Test]
    public async Task CrossingSlowingFrom32To29Kn_KeepsItsAlarm()
    {
        // Both boats slow from 3.2 to 2.9 kn while a crossing is 100 m ahead:
        // no one-report swap to harbour limits that would drop the alarm.
        var r = new Rig(ownKn: 3.2);
        var b = Crosser(r, 100, 150, kn: 3.2, ownKn: 3.2);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
        b.Kn = 2.9;
        r.At(2);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    // --- anchor alarm armed while under way --------------------------------------

    [Test]
    public async Task AnchorAlarmArmed_Making5Kn_JudgedUnderWay()
    {
        // The anchor alarm left on after weighing: at 5 kn own ship is under
        // way, so a boat crossing 100 m ahead in 2 min is an alarm.
        var r = new Rig(ownKn: 5);
        r.Anchor(60);
        var b = Crosser(r, 100, 120, ownKn: 5);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    // --- targets without COG -------------------------------------------------------

    [Test]
    public async Task StoppedHullWithoutCog_DeadAhead_Alarm()
    {
        var r = new Rig();
        var b = r.Boat("HULL", 300, 0, 0, 0);
        b.SendsCog = false;
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("alarm");
    }

    [Test]
    public async Task MovingBoatWithoutCog_NoProjection()
    {
        var r = new Rig();
        var b = r.Boat("NOCOG", 300, 0, 180, 6);
        b.SendsCog = false;
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
    }

    // --- banner text ---------------------------------------------------------------

    [Test]
    public async Task HeldPastTheClosestApproach_BannerSaysPassing()
    {
        var r = new Rig();
        var b = r.Boat("HEADON", 12 * Kn * 60, 20, 180, 6);
        r.At(0);
        await Assert.That(r.Alarm(b)!.Message).Contains("T -1′");
        for (int t = 10; t <= 70; t += 10) r.At(t);
        await Assert.That(r.Alarm(b)!.Message).StartsWith("HEADON: CPA 0.01nm passing");
    }

    // --- local judgement off ---------------------------------------------------------

    [Test]
    public async Task CpaSwitchOff_ChipNone()
    {
        var r = new Rig();
        r.Settings.DisabledAlarmRulesSet.Add("CPA");
        var b = r.Boat("HEADON", 12 * Kn * 300, 20, 180, 6);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("none");
    }

    [Test]
    public async Task OwnFixLost_ChipNone()
    {
        var r = new Rig();
        var b = r.Boat("HEADON", 12 * Kn * 600, 20, 180, 6);
        r.At(0);
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("warn");
        r.OwnReports = false;
        r.At(31);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("none")
            .Because("own position is 31 s old: no local judgement on where the boat was");
    }

    // --- snooze, plugin cover, Harbor mode --------------------------------------

    [Test]
    public async Task Snooze_DropsBannerAndCapsChip_SurvivesReload_FiresAfterExpiry()
    {
        var r = new Rig();
        var b = r.Boat("HEADON", 12 * Kn * 300, 20, 180, 6);
        r.At(0);
        await r.Manager.SnoozeAsync(r.Alarm(b)!);
        r.At(2);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
        var chip = await r.Chip(b);
        await Assert.That(chip.CpaThreat).IsEqualTo("warn");
        await Assert.That(chip.Pulse).IsFalse();
        await Assert.That(chip.Snoozable).IsFalse();
        await Assert.That(chip.SnoozedUntil).IsNotNull();

        await r.Reload();
        r.At(4);
        await Assert.That(r.Banner(b)).IsEqualTo("none").Because("the snooze is persisted");
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("warn");

        // The snooze (10 min) outlasts this encounter: put the boat 5 min
        // ahead again just after the expiry.
        const int expired = 10 * 60 + 1;
        b.North = 6 * Kn * expired + 12 * Kn * 300 + 6 * Kn * (expired - 4);
        r.At(expired);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
        var refired = await r.Chip(b);
        await Assert.That(refired.CpaThreat).IsEqualTo("alarm");
        await Assert.That(refired.Snoozable).IsTrue();
    }

    [Test]
    public async Task CoveredByThePlugin_LocalSilent_ChipCapped()
    {
        var r = new Rig();
        var b = r.Boat("HEADON", 12 * Kn * 300, 20, 180, 6);
        r.Source.Covered.Add(b.Context);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("warn");

        // Handed back: the local rule raises at once.
        r.Source.Covered.Clear();
        r.At(2);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }

    [Test]
    public async Task HarborMode_RuleSilent_ChipNone()
    {
        var r = new Rig();
        r.Settings.HarborMode = true;
        var b = r.Boat("HEADON", 12 * Kn * 300, 20, 180, 6);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
        await Assert.That((await r.Chip(b)).CpaThreat).IsEqualTo("none");
    }

    [Test]
    public async Task DismissedWarning_EscalationToAlarmBreaksThrough()
    {
        // The helm dismisses the warning; the boat closes into the alarm
        // tier: the dismiss cooldown must not hide the worse condition.
        var r = new Rig();
        var b = Crosser(r, 300, 400);
        r.At(0);
        await Assert.That(r.Banner(b)).IsEqualTo("warn");
        await r.Manager.DismissAsync(r.Alarm(b)!);
        r.At(2);
        await Assert.That(r.Banner(b)).IsEqualTo("none");
        r.At(60);
        await Assert.That(r.Banner(b)).IsEqualTo("alarm");
    }
}

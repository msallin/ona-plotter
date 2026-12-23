using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using static OnaPlotter.Tests.Engine.Map.LabelTestSupport;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// Scenes from the A4a verification, kept as regressions: targets on
/// screen at low zoom on a turned map (world copies), a MOB raised in a
/// crowd of alarms, an atlas rebuild, and Danger labels holding still while
/// the chart turns and zooms; plus the moved-box, shared-symbol and
/// Distress-first rules they led to.
/// </summary>
public class LabelPlacerRegressionTests
{
    private static (LabelPlacer Placer, FakeLabelSource Source) Single(MapCamera camera, params LabelCandidate[] candidates)
    {
        var source = new FakeLabelSource(candidates);
        var placer = Placer(camera, budgetMs: 1e9);
        placer.AddSource(source);
        return (placer, source);
    }

    private static bool Overlap((double L, double T, double R, double B) a, (double L, double T, double R, double B) b) =>
        a.L < b.R && b.L < a.R && a.T < b.B && b.T < a.B;

    [Test]
    [Arguments(2.0, 30.0)]
    [Arguments(2.0, 45.0)]
    [Arguments(2.0, 60.0)]
    [Arguments(2.5, 30.0)]
    [Arguments(2.5, 45.0)]
    [Arguments(2.5, 60.0)]
    public async Task P10_EveryTargetOnScreen_HasItsDangerLabel_AtLowZoomTurned(double zoom, double bearing)
    {
        // Zoomed out and turned, the viewport reaches more than half a world
        // from its centre along X: a target is on screen in a copy that is
        // not the nearest on X. Each one on screen, in any copy, is labelled.
        var camera = new MapCamera(ViewportWidth, ViewportHeight, 2);
        camera.JumpTo(new WorldPoint(0.5, 0.5), zoom, bearing);
        var rng = new Random(1);
        int lost = 0, visible = 0;
        for (int i = 0; i < 1500; i++)
        {
            var p = new WorldPoint(rng.NextDouble(), 0.02 + rng.NextDouble() * 0.96);
            bool onScreen = false;
            for (int k = -4; k <= 4; k++)
            {
                var s = camera.WorldToScreen(p with { X = p.X + k });
                onScreen |= s.X >= 0 && s.X <= ViewportWidth && s.Y >= 0 && s.Y <= ViewportHeight;
            }
            if (!onScreen) continue;
            visible++;
            var (placer, _) = Single(camera, new LabelCandidate(1, p, 0, 0, LabelAlign.Center, LabelPriority.Danger,
                LabelLook.CpaDanger, FakeLabelMetrics.Text(1, 60, 14), 20));
            placer.Tick(0);
            if (placer.Placed.Length == 0) lost++;
        }
        await Assert.That(visible).IsGreaterThan(100);
        await Assert.That(lost).IsEqualTo(0).Because($"{lost} of {visible} on-screen targets had no label");
    }

    [Test]
    public async Task P11_MobRaisedInACrowdOfAlarms_IsPlacedFirst_AndNoDistressSymbolIsCovered()
    {
        // 120 alarm targets crowded together, well past the search cap; then
        // a MOB among them. The MOB (Distress) is placed first, clear of the
        // crowd's labels, and no label lies over its marker.
        var camera = Camera();
        var rng = new Random(5);
        var crowd = Enumerable.Range(0, 120).Select(i =>
            At(camera, i, LabelPriority.Danger, 560 + rng.NextDouble() * 120, 380 + rng.NextDouble() * 80, w: 120, h: 30, dx: 16, symbol: 28)).ToArray();
        var mob = At(camera, 5000, LabelPriority.Distress, 620, 420, w: 90, h: 30, dx: 16, symbol: 30);
        var (placer, _) = Single(camera, crowd);
        placer.Tick(0);
        var mobSource = new FakeLabelSource(mob);
        placer.AddSource(mobSource);
        placer.Tick(0);

        var placed = placer.Placed.ToArray();
        await Assert.That(placed.Length).IsEqualTo(121);
        await Assert.That(placed[0].Key).IsEqualTo(5000L);
        var mobBox = Box(camera, placed[0]);
        await Assert.That(placed.Skip(1).Any(p => Overlap(mobBox, Box(camera, p)))).IsFalse();
        var s = camera.WorldToScreen(mob.Anchor);
        var mobSymbol = (s.X - 15, s.Y - 15, s.X + 15, s.Y + 15);
        await Assert.That(placed.Any(p => p.Key != 5000 && Overlap(mobSymbol, Box(camera, p)))).IsFalse();

        // Deterministic: the same scene on a fresh placer places the same.
        var (again, _) = Single(camera, crowd);
        again.Tick(0);
        again.AddSource(mobSource);
        again.Tick(0);
        await Assert.That(again.Placed.ToArray().Select(p => (p.Key, p.OffsetX, p.OffsetY)))
            .IsEquivalentTo(placed.Select(p => (p.Key, p.OffsetX, p.OffsetY)), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task P11_FallbackPlacesKeepOffProtectedSymbols()
    {
        // A 100 x 80 viewport, one column, filled by three 20 px labels on
        // one spot; the next has no clear place, but a place clear of the
        // protected symbol (a MOB beside the stack) still exists over the
        // labels: it takes that rather than its own place on the MOB.
        var camera = Camera(width: 100, height: 80);
        var mob = LabelCandidate.SymbolOnly(99, camera.ScreenToWorld(new ScreenPoint(30, 10)), LabelPriority.Distress, 20);
        var stack = Enumerable.Range(1, 4).Select(i => At(camera, i, LabelPriority.Danger, 10, 2, w: 80, h: 20)).ToArray();
        var (placer, _) = Single(camera, [mob, .. stack]);
        placer.Tick(0);
        var symbol = (20.0, 0.0, 40.0, 20.0);
        foreach (var p in placer.Placed.ToArray())
            await Assert.That(Overlap(Box(camera, p), symbol)).IsFalse().Because($"label {p.Key}");
    }

    [Test]
    public async Task P15_AtlasRebuild_EveryDangerLabelKept()
    {
        var camera = Camera();
        var metrics = new SwitchableMetrics();
        var placer = new LabelPlacer(camera, metrics, budgetMs: 1e9, minPassInterval: TimeSpan.Zero);
        placer.AddSource(new FakeLabelSource(
            At(camera, 1, LabelPriority.Danger, 600, 400, symbol: 20),
            At(camera, 2, LabelPriority.Danger, 610, 405, symbol: 20)));
        placer.AddSource(new FakeLabelSource(Grid(camera, 30, LabelPriority.Poi, 100)));
        RunToCompletion(placer);
        int before = placer.Placed.Length;
        metrics.Off = true;
        metrics.MetricsVersion++;
        long passes = placer.PassesCompleted;
        while (placer.PassesCompleted == passes) placer.Tick(0);
        // The pass after the metrics went keeps every label, pending, at its size.
        await Assert.That(placer.Placed.ToArray().Count(p => p.Priority == LabelPriority.Danger)).IsEqualTo(2);
        await Assert.That(placer.Placed.Length).IsEqualTo(before);
        await Assert.That(placer.Placed.ToArray().All(p => p.IsPending)).IsTrue();
        await Assert.That(placer.UnmeasuredDanger).IsEqualTo(2);

        // A lower label still unmeasured a pass later was left out of the
        // atlas: it goes, while every Danger label stays.
        RunToCompletion(placer);
        await Assert.That(placer.Placed.ToArray().Count(p => p.Priority == LabelPriority.Danger)).IsEqualTo(2);
        await Assert.That(placer.Placed.Length).IsEqualTo(2);
        metrics.Off = false;
        metrics.MetricsVersion++;
        RunToCompletion(placer);
        await Assert.That(placer.Placed.Length).IsEqualTo(before);
    }

    private sealed class SwitchableMetrics : ILabelMetrics
    {
        public bool Off { get; set; }

        public long MetricsVersion { get; set; } = 1;

        public LabelLookMetrics LookMetrics(LabelLook look) => FakeLabelMetrics.Look;

        public bool TryMeasure(string text, LabelLook look, out float widthPx, out float heightPx)
        {
            widthPx = heightPx = 0;
            return !Off && Metrics.TryMeasure(text, look, out widthPx, out heightPx);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task P16_MovedDangerLabels_HoldStill_WhileTheChartTurnsOrZooms(bool turn)
    {
        // Twelve alarm targets in a tight group, most of their labels moved;
        // 240 frames of a slow zoom or a course-up turn. A moved label keeps
        // its offset from its target where it still fits, so labels jump
        // (more than 12 px from one frame to the next) only a few times,
        // not every frame.
        var camera = Camera();
        var clock = new FrameClock();
        var rng = new Random(9);
        var dangers = Enumerable.Range(0, 12).Select(i =>
            At(camera, i, LabelPriority.Danger, 600 + rng.NextDouble() * 60, 400 + rng.NextDouble() * 40, w: 110, h: 30, dx: 16, symbol: 28)).ToArray();
        var placer = new LabelPlacer(camera, Metrics, clock);
        placer.AddSource(new FakeLabelSource(dangers));
        placer.AddSource(new FakeLabelSource(Grid(camera, 140, LabelPriority.Poi, 100, top: 300)));
        double t = 0;
        for (int i = 0; i < 30; i++)
        {
            clock.Ticks += TimeSpan.FromMilliseconds(16.7).Ticks;
            placer.Tick(t += 16.7);
        }
        var last = new Dictionary<long, (float X, float Y)>();
        int jumps = 0;
        for (int f = 0; f < 240; f++)
        {
            clock.Ticks += TimeSpan.FromMilliseconds(16.7).Ticks;
            if (turn) camera.SetBearing(f * 0.5);
            else camera.ZoomAround(camera.ViewportCenter, 15 + 0.003 * f);
            placer.Tick(t += 16.7);
            foreach (var p in placer.Placed)
            {
                if (p.Priority != LabelPriority.Danger) continue;
                if (last.TryGetValue(p.Key, out var o) && (Math.Abs(o.X - p.OffsetX) > 12 || Math.Abs(o.Y - p.OffsetY) > 12)) jumps++;
                last[p.Key] = (p.OffsetX, p.OffsetY);
            }
        }
        await Assert.That(jumps).IsLessThan(24).Because($"{jumps} jumps over 240 frames of {(turn ? "turning" : "zooming")}");
    }

    private sealed class FrameClock : TimeProvider
    {
        public long Ticks { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Ticks;
    }

    [Test]
    public async Task LeaderOnlyWhenTheBoxMoved()
    {
        // A label searched because its asked place is taken, whose search
        // ends in the very same box (the obstacle was its own pile, capped)
        // draws no leader; one moved down does.
        var camera = Camera();
        int n = DangerLabels.MaxSearchesPerRun + 3;
        var (placer, _) = Single(camera, Enumerable.Range(0, n).Select(i => At(camera, i, LabelPriority.Danger, 400, 300)).ToArray());
        placer.Tick(0);
        var placed = placer.Placed.ToArray();
        await Assert.That(placed[1].HasLeader).IsTrue();
        await Assert.That(placed[^1].HasLeader).IsFalse();
        await Assert.That(Box(camera, placed[^1]).Top).IsEqualTo(300.0).Within(1e-4);
    }

    [Test]
    public async Task SharedSymbol_TwoTargetsOnOneSpot_NeitherLabelMayCoverIt()
    {
        // Two alarm targets exactly on one spot, each label laid over its own
        // marker: a label may cover its own symbol, not another target's, and
        // here each symbol is also the other's. Both labels move off it.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 300, w: 40, dx: -5, dy: -5, symbol: 20),
            At(camera, 2, LabelPriority.Danger, 400, 300, w: 40, dx: -5, dy: -5, symbol: 20));
        placer.Tick(0);
        var symbol = (390.0, 290.0, 410.0, 310.0);
        foreach (var p in placer.Placed.ToArray())
            await Assert.That(Overlap(Box(camera, p), symbol)).IsFalse().Because($"label {p.Key}");
    }

    [Test]
    public async Task Distress_IsPlacedBeforeDanger_WhateverTheSourceOrder()
    {
        // A MOB and an alarm target on one spot, the alarm listed first: the
        // MOB keeps its asked place, the alarm moves.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 300),
            At(camera, 2, LabelPriority.Distress, 400, 300));
        placer.Tick(0);
        var placed = placer.Placed.ToArray();
        await Assert.That(placed[0].Key).IsEqualTo(2L);
        await Assert.That(placed[0].HasLeader).IsFalse();
        await Assert.That(placed[1].HasLeader).IsTrue();
    }
}

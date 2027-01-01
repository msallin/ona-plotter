using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Map.LabelTestSupport;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// <see cref="LabelPlacer"/> as a whole: priority order and collisions,
/// protected symbols, culling and validation, the schedule (what starts a
/// pass, the interval, a pass that always publishes), composition after
/// camera moves, rotation and pixel ratio, the budget and its
/// deterministic deferral. The Danger rule is in
/// <c>DangerLabelsTests</c>.
/// </summary>
public class LabelPlacerTests
{
    private const double Gap = LabelPlacer.GapPx;

    // A placer whose budget never runs out: the tests that use it place in
    // one tick whatever the load on the runner; the budget has its own tests.
    private const double Unbounded = 1e9;

    private static (LabelPlacer Placer, FakeLabelSource Source) Single(MapCamera camera, params LabelCandidate[] candidates)
    {
        var source = new FakeLabelSource(candidates);
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(source);
        return (placer, source);
    }

    private static int[] Keys(LabelPlacer placer) => placer.Placed.ToArray().Select(p => checked((int)p.Key)).ToArray();

    private static SteppingTimeProvider Stepping(double ms) => new(TimeSpan.FromMilliseconds(ms));

    // One 60 Hz frame of frame time, ms.
    private const double FrameMs = 1000.0 / 60;

    // Ticks frames FrameMs apart, frame n at n * FrameMs, until a pass beyond
    // `passes` completes; returns the frames that took (bounded, so a starved
    // placer fails by count, not by hanging).
    private static int FramesUntilPublished(LabelPlacer placer, long passes, Action<int>? everyFrame = null, int limit = 2000)
    {
        for (int frame = 1; frame <= limit; frame++)
        {
            everyFrame?.Invoke(frame);
            placer.Tick(frame * FrameMs);
            if (placer.PassesCompleted > passes) return frame;
        }
        return int.MaxValue;
    }

    // ---- Name obstacles ----

    // A hazard 40 px right of the anchor, inside the label's box.
    [Test]
    [Arguments(LabelPriority.Poi, LabelLook.Name, false)]
    [Arguments(LabelPriority.NamedVessel, LabelLook.Name, false)]
    [Arguments(LabelPriority.Aton, LabelLook.Name, false)]
    [Arguments(LabelPriority.Warn, LabelLook.Name, false)]
    [Arguments(LabelPriority.Danger, LabelLook.Name, true)]
    [Arguments(LabelPriority.Distress, LabelLook.Name, true)]
    [Arguments(LabelPriority.Warn, LabelLook.CpaWarn, true)]
    [Arguments(LabelPriority.OwnShip, LabelLook.Measure, true)]
    [Arguments(LabelPriority.Poi, LabelLook.RangeRing, true)]
    public async Task NameObstacles_KeepNamesOffThem_AndNoOtherLabel(LabelPriority priority, LabelLook look, bool shown)
    {
        var camera = Camera();
        var (placer, _) = Single(camera, At(camera, 1, priority, 250, 200) with { Look = look });
        placer.NameObstacles = new BoxObstacle(camera, 290, 200);

        placer.Tick(0);

        await Assert.That(Keys(placer)).IsEquivalentTo(shown ? [1] : Array.Empty<int>());
    }

    [Test]
    public async Task NameObstacles_ThatChange_AreGoneAroundInOnePass_AfterTheInterval()
    {
        var camera = Camera();
        var placer = Placer(camera, budgetMs: Unbounded, minPassInterval: LabelPlacer.DefaultMinPassInterval);
        placer.AddSource(new FakeLabelSource(At(camera, 1, LabelPriority.Poi, 250, 200)));
        var hazard = new BoxObstacle(camera, 290, 200) { IsGone = true };
        placer.NameObstacles = hazard;
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        await Assert.That(placer.NextWorkMs(0)).IsNull();

        hazard.IsGone = false;
        hazard.ObstacleVersion++;
        placer.Tick(100);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        await Assert.That(placer.NextWorkMs(100)).IsEqualTo(200.0);
        placer.Tick(200);
        await Assert.That(Keys(placer)).IsEmpty();
        await Assert.That(placer.NextWorkMs(200)).IsNull();

        // A new version with the same boxes: a pass, and nothing to redraw.
        long version = placer.Version, passes = placer.PassesCompleted;
        hazard.ObstacleVersion++;
        placer.Tick(400);
        await Assert.That(placer.PassesCompleted).IsEqualTo(passes + 1);
        await Assert.That(placer.Version).IsEqualTo(version);

        hazard.IsGone = true;
        hazard.ObstacleVersion++;
        placer.Tick(600);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
    }

    // ---- Construction and lifecycle ----

    [Test]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task Constructor_RejectsABudgetThatIsNotPositiveAndFinite(double budget)
    {
        await Assert.That(() => Placer(Camera(), budgetMs: budget)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Constructor_RejectsANegativePassInterval_AcceptsZero()
    {
        await Assert.That(() => Placer(Camera(), minPassInterval: TimeSpan.FromTicks(-1))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(Placer(Camera(), minPassInterval: TimeSpan.Zero).PassesCompleted).IsEqualTo(0L);
        await Assert.That(LabelPlacer.DefaultMinPassInterval).IsEqualTo(TimeSpan.FromMilliseconds(200));
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    public async Task Tick_RejectsAFrameTimeThatIsNotFinite(double t)
    {
        var placer = Placer(Camera());
        await Assert.That(() => placer.Tick(t)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task TheInterval_RunsOnFrameTime_NotOnTheBudgetClock()
    {
        // A budget clock that leaps a minute per read cannot start a pass;
        // only frame time does. Frames at 0 and 199 ms: one pass; at 200 ms:
        // the next.
        var camera = Camera();
        var placer = Placer(camera, Stepping(60_000), budgetMs: 1e12, minPassInterval: LabelPlacer.DefaultMinPassInterval);
        placer.AddSource(new FakeLabelSource(At(camera, 1, LabelPriority.Poi, 300, 300)));
        placer.Tick(0);
        camera.PanByScreen(1, 0);
        placer.Tick(199);
        await Assert.That(placer.PassesCompleted).IsEqualTo(1L);
        placer.Tick(200);
        await Assert.That(placer.PassesCompleted).IsEqualTo(2L);
    }

    [Test]
    public async Task Constructor_RejectsANullCameraOrMetrics()
    {
        await Assert.That(() => new LabelPlacer(null!, Metrics)).Throws<ArgumentNullException>();
        await Assert.That(() => new LabelPlacer(Camera(), null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task NoSources_OnePassOfNothing_ThenIdles()
    {
        var placer = Placer(Camera(), budgetMs: Unbounded);
        await Assert.That(placer.IsComplete).IsFalse();
        await Assert.That(placer.Tick(0)).IsFalse();
        await Assert.That(placer.IsComplete).IsTrue();
        await Assert.That(placer.PassesCompleted).IsEqualTo(1L);
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        await Assert.That(placer.Version).IsEqualTo(0L);
        await Assert.That(placer.Tick(0)).IsFalse();
        await Assert.That(placer.PassesCompleted).IsEqualTo(1L);
    }

    [Test]
    public async Task AddSource_Twice_Throws_RemoveUnknown_ReturnsFalse()
    {
        var camera = Camera();
        var (placer, source) = Single(camera);
        await Assert.That(() => placer.AddSource(source)).Throws<InvalidOperationException>();
        await Assert.That(placer.RemoveSource(new FakeLabelSource())).IsFalse();
        await Assert.That(() => placer.AddSource(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task RemoveSource_DropsItsLabelsAtTheNextTick()
    {
        var camera = Camera();
        var a = new FakeLabelSource(At(camera, 1, LabelPriority.Aton, 100, 100), At(camera, 3, LabelPriority.Danger, 100, 500));
        var b = new FakeLabelSource(At(camera, 2, LabelPriority.Aton, 100, 300));
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(a);
        placer.AddSource(b);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1, 2, 3]);
        await Assert.That(placer.RemoveSource(a)).IsTrue();
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(Keys(placer)).IsEquivalentTo([2]);
        await Assert.That(placer.Placed[0].Source).IsSameReferenceAs(b);
    }

    [Test]
    public async Task Dispose_UnsubscribesFromTheCamera_AndTickThrows()
    {
        var camera = Camera();
        var (placer, _) = Single(camera, At(camera, 1, LabelPriority.Poi, 100, 100));
        placer.Tick(0);
        placer.Dispose();
        placer.Dispose();
        camera.PanByScreen(10, 0);
        camera.Settle();
        await Assert.That(() => placer.Tick(0)).Throws<ObjectDisposedException>();
    }

    // ---- Priority and collisions ----

    [Test]
    public async Task Collision_HigherPriorityKeepsItsPlace_WhicheverComesFirst()
    {
        // Every priority but the never-dropped ones on one spot, listed lowest first: only
        // the highest is kept, and the order of the list does not matter.
        var camera = Camera();
        var all = Enum.GetValues<LabelPriority>().Where(p => !p.IsNeverDropped())
            .Select((p, i) => At(camera, i, p, 200, 200)).ToArray();
        var (placer, _) = Single(camera, all);
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(1);
        await Assert.That(placer.Placed[0].Priority).IsEqualTo(LabelPriority.Warn);
        await Assert.That(placer.DroppedCount).IsEqualTo(all.Length - 1);
    }

    [Test]
    [Arguments(LabelPriority.OwnShip, true)]
    [Arguments(LabelPriority.Warn, true)]
    [Arguments(LabelPriority.Aton, false)]
    [Arguments(LabelPriority.NamedVessel, false)]
    [Arguments(LabelPriority.Poi, false)]
    public async Task AMarksSymbol_KeepsOnlyItsOwnRankAndLowerOffIt(LabelPriority priority, bool shown)
    {
        var camera = Camera();
        var mark = LabelCandidate.SymbolOnly(1, camera.ScreenToWorld(new ScreenPoint(300, 200)), LabelPriority.Aton, 28);
        var (placer, _) = Single(camera, At(camera, 2, priority, 250, 200), mark);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo(shown ? new[] { 2 } : []);
    }

    [Test]
    public async Task Order_IsPriorityThenSourceThenSourceOrder()
    {
        var camera = Camera();
        var first = new FakeLabelSource(
            At(camera, 10, LabelPriority.Poi, 100, 100),
            At(camera, 11, LabelPriority.Warn, 100, 200),
            At(camera, 12, LabelPriority.Poi, 100, 300));
        var second = new FakeLabelSource(
            At(camera, 20, LabelPriority.Warn, 100, 400),
            At(camera, 21, LabelPriority.Danger, 100, 500));
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(first);
        placer.AddSource(second);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([21, 11, 20, 10, 12], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task SamePriority_EarlierCandidateWins_AndEarlierSourceWins()
    {
        var camera = Camera();
        var first = new FakeLabelSource(At(camera, 1, LabelPriority.NamedVessel, 200, 200), At(camera, 2, LabelPriority.NamedVessel, 210, 205));
        var second = new FakeLabelSource(At(camera, 3, LabelPriority.NamedVessel, 205, 200));
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(first);
        placer.AddSource(second);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
    }

    [Test]
    [Arguments(1.0, false)]      // apart, but inside the gap
    [Arguments(1.99, false)]
    [Arguments(2.01, true)]      // just over the gap
    public async Task Gap_LabelsCloserThanTheGapCollide(double space, bool bothKept)
    {
        // Two labels in one row; the second starts `space` px after the
        // first ends. The cases assume the 2 px gap (exactly the gap,
        // padded boxes that touch, is pinned in LabelGridTests: screen
        // points here carry the rounding of a world round trip).
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Poi, 100, 100, w: 80),
            At(camera, 2, LabelPriority.Poi, 180 + space, 100, w: 80));
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(bothKept ? 2 : 1);
    }

    [Test]
    public async Task Placed_KeepsTheCandidatesLookTextOffsetsSizeAndAnchor()
    {
        var camera = Camera();
        var c = At(camera, 7, LabelPriority.Aton, 300, 400, w: 61.5f, h: 13.25f, dx: 9, dy: -6.625f) with { Look = LabelLook.CpaWarn };
        var (placer, source) = Single(camera, c);
        placer.Tick(0);
        await Assert.That(placer.Placed[0]).IsEqualTo(
            new PlacedLabel(source, 7, LabelPriority.Aton, LabelLook.CpaWarn, c.Text, c.Anchor, 9, -6.625f, 61.5f, 13.25f, false, false));
    }

    [Test]
    [Arguments(LabelAlign.Right, 18f, 0f, 18f, -7f)]       // a name right of a 28 px icon
    [Arguments(LabelAlign.Center, 0f, 0f, -40f, -7f)]
    [Arguments(LabelAlign.Above, 0f, -6f, -40f, -20f)]     // a compact CPA chip
    [Arguments(LabelAlign.Right, -5f, 3f, -5f, -4f)]
    public async Task Align_PlacesTheBoxAboutTheShiftedAnchor(LabelAlign align, float ox, float oy, float left, float top)
    {
        var camera = Camera();
        var c = new LabelCandidate(1, camera.ScreenToWorld(new ScreenPoint(500, 500)), ox, oy, align,
            LabelPriority.Warn, LabelLook.Name, FakeLabelMetrics.Text(1, 80, 14), 0);
        var (placer, _) = Single(camera, c);
        placer.Tick(0);
        await Assert.That(placer.Placed[0].OffsetX).IsEqualTo(left);
        await Assert.That(placer.Placed[0].OffsetY).IsEqualTo(top);
        await Assert.That(PreferredBox(camera, c).Left).IsEqualTo(500.0 + left).Within(1e-6);
    }

    [Test]
    public async Task InvalidCandidate_IsSkippedAndCounted_TheRestStillPlaced()
    {
        // One broken record (a bug in its source) must not take the MOB
        // label down with it.
        var camera = Camera();
        var good = At(camera, 1, LabelPriority.Poi, 100, 100);
        var mob = At(camera, 2, LabelPriority.Danger, 600, 600, symbol: 20);
        LabelCandidate[] bad =
        [
            good with { Priority = (LabelPriority)LabelPriorities.Count },
            good with { Align = (LabelAlign)3 },
            good with { Look = (LabelLook)LabelLookSet.Count },
            good with { Anchor = new WorldPoint(double.NaN, 0.3) },
            good with { Anchor = new WorldPoint(0.5, double.PositiveInfinity) },
            good with { OffsetXPx = float.NaN },
            good with { OffsetYPx = float.NegativeInfinity },
            good with { Text = null! },
            good with { Text = "" },
            good with { SymbolSizePx = -1 },
            good with { SymbolSizePx = float.NaN },
        ];
        foreach (var c in bad)
        {
            var (placer, _) = Single(camera, c, mob);
            placer.Tick(0);
            await Assert.That(placer.InvalidCount).IsEqualTo(1).Because($"{c}");
            await Assert.That(Keys(placer)).IsEquivalentTo([2]);
        }
    }

    [Test]
    public async Task TheDangerStage_ReadsOnlyThePrefix_ADangerLabelAfterItIsCountedInvalid()
    {
        // A source whose prefix is too short: the Danger label after it is
        // never placed (the stage does not read it), and the pass reports
        // it as invalid rather than placing it as a lower label.
        var camera = Camera();
        var source = new FakeLabelSource(
            At(camera, 1, LabelPriority.Danger, 100, 100),
            At(camera, 2, LabelPriority.Poi, 300, 300),
            At(camera, 3, LabelPriority.Danger, 500, 500))
        { DangerCountOverride = 1 };
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(source);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1, 2], CollectionOrdering.Any);
        await Assert.That(placer.InvalidCount).IsEqualTo(1);
    }

    [Test]
    public async Task AProtectedSymbolAfterThePrefix_IsNotReserved()
    {
        // The own boat's symbol must be in the prefix to keep names off it.
        var camera = Camera();
        var own = LabelCandidate.SymbolOnly(1, camera.ScreenToWorld(new ScreenPoint(400, 400)), LabelPriority.OwnShip, 60);
        var name = At(camera, 2, LabelPriority.Poi, 380, 400);
        foreach (var (prefix, shown, invalid) in new[] { (1, Array.Empty<int>(), 0), (0, new[] { 2 }, 1) })
        {
            var source = new FakeLabelSource(own, name) { DangerCountOverride = prefix };
            var placer = Placer(camera, budgetMs: Unbounded);
            placer.AddSource(source);
            placer.Tick(0);
            await Assert.That(Keys(placer)).IsEquivalentTo(shown, CollectionOrdering.Matching).Because($"prefix {prefix}");
            await Assert.That(placer.InvalidCount).IsEqualTo(invalid).Because($"prefix {prefix}");
        }
    }

    [Test]
    public async Task APrefixLongerThanTheCandidates_IsClamped()
    {
        var camera = Camera();
        var source = new FakeLabelSource(At(camera, 1, LabelPriority.Danger, 100, 100)) { DangerCountOverride = 99 };
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(source);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        await Assert.That(placer.InvalidCount).IsEqualTo(0);
    }

    // ---- Metrics ----

    [Test]
    public async Task UnmeasuredLowerLabel_IsLeftOut_UntilTheMetricsHaveIt()
    {
        var camera = Camera();
        var metrics = new FakeLabelMetrics();
        var name = At(camera, 1, LabelPriority.NamedVessel, 400, 300) with { Text = "Freya" };
        var source = new FakeLabelSource(name);
        var placer = new LabelPlacer(camera, metrics, minPassInterval: TimeSpan.Zero);
        placer.AddSource(source);
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(1);
        await Assert.That(placer.UnmeasuredDanger).IsEqualTo(0);
        source.Set(name with { Text = FakeLabelMetrics.Text(1, 40, 14) });
        metrics.MetricsVersion++;
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(placer.Placed.Length).IsEqualTo(1);
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(0f, 14f)]
    [Arguments(80f, 0f)]
    [Arguments(-1f, 14f)]
    [Arguments(float.PositiveInfinity, 14f)]
    [Arguments(80f, float.NaN)]
    public async Task MeasurementWithNoArea_LeavesTheLowerLabelOut(float w, float h)
    {
        var camera = Camera();
        var c = new LabelCandidate(1, camera.ScreenToWorld(new ScreenPoint(100, 100)), 0, 0, LabelAlign.Right,
            LabelPriority.Poi, LabelLook.Name, FakeLabelMetrics.Text(1, w, h), 0);
        var (placer, _) = Single(camera, c);
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(1);
    }

    [Test]
    public async Task Measure_IsAskedByTextAndLook()
    {
        // "Freya" as a name pill and as a chip title are two atlas entries.
        var camera = Camera();
        var metrics = new LookAwareMetrics();
        var placer = new LabelPlacer(camera, metrics, minPassInterval: TimeSpan.Zero);
        placer.AddSource(new FakeLabelSource(
            new LabelCandidate(1, camera.ScreenToWorld(new ScreenPoint(100, 100)), 0, 0, LabelAlign.Right, LabelPriority.Poi, LabelLook.Name, "Freya", 0),
            new LabelCandidate(2, camera.ScreenToWorld(new ScreenPoint(100, 300)), 0, 0, LabelAlign.Right, LabelPriority.Poi, LabelLook.CpaWarn, "Freya", 0)));
        placer.Tick(0);
        var widths = placer.Placed.ToArray().OrderBy(p => p.Key).Select(p => p.Width).ToArray();
        await Assert.That(widths).IsEquivalentTo([40f, 60f], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    private sealed class LookAwareMetrics : ILabelMetrics
    {
        public long MetricsVersion => 1;

        public LabelLookMetrics LookMetrics(LabelLook look) => FakeLabelMetrics.Look;

        public bool TryMeasure(string text, LabelLook look, out float widthPx, out float heightPx)
        {
            (widthPx, heightPx) = look == LabelLook.Name ? (40f, 14f) : (60f, 28f);
            return true;
        }
    }

    // ---- Protected symbols ----

    [Test]
    public async Task DangerSymbol_IsKeptClearOfLowerLabels()
    {
        // A MOB symbol (30 px) at (400, 300) and a POI label laid right
        // across it: the POI label is dropped, though no label collides.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 300, w: 60, dx: 20, dy: -7, symbol: 30),
            At(camera, 2, LabelPriority.Poi, 380, 296, w: 30));
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        await Assert.That(placer.DroppedCount).IsEqualTo(1);
    }

    [Test]
    public async Task OwnShipSymbol_IsProtected_WarnSymbolIsNot_AndTheOwnShipLabelMayTouchItsOwn()
    {
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.OwnShip, 400, 300, dx: 10, symbol: 40),   // overlaps its own symbol
            At(camera, 2, LabelPriority.Warn, 800, 300, dx: 30, symbol: 40),
            At(camera, 3, LabelPriority.Poi, 390, 310, w: 10),   // on the own boat, left of its label
            At(camera, 4, LabelPriority.Poi, 790, 300, w: 10));  // on the Warn target
        placer.Tick(0);
        await Assert.That(Keys(placer).Order().ToArray()).IsEquivalentTo([1, 2, 4]);
        // Recomposed after a pan, the own-boat label still ignores its own symbol.
        camera.PanByScreen(3, 0);
        placer.Tick(0);
        await Assert.That(Keys(placer).Order().ToArray()).IsEquivalentTo([1, 2, 4]);
    }

    [Test]
    public async Task SymbolOnly_ReservesTheSymbol_NothingElse()
    {
        // The own boat with no label of its own still keeps others off its
        // icon, and is neither placed nor counted unmeasured.
        var camera = Camera();
        var own = LabelCandidate.SymbolOnly(1, camera.ScreenToWorld(new ScreenPoint(400, 300)), LabelPriority.OwnShip, 40);
        var (placer, _) = Single(camera,
            own,
            At(camera, 2, LabelPriority.NamedVessel, 390, 300, w: 30),
            At(camera, 3, LabelPriority.NamedVessel, 500, 300, w: 30));
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([3]);
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(0);
        await Assert.That(placer.UnmeasuredDanger).IsEqualTo(0);
        await Assert.That(placer.InvalidCount).IsEqualTo(0);
    }

    [Test]
    public async Task SymbolOnly_OfALowerPriority_ReservesNothing()
    {
        var camera = Camera();
        var poi = LabelCandidate.SymbolOnly(1, camera.ScreenToWorld(new ScreenPoint(400, 300)), LabelPriority.Poi, 40);
        var (placer, _) = Single(camera, poi, At(camera, 2, LabelPriority.NamedVessel, 390, 300, w: 30));
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([2]);
    }

    // ---- Culling ----

    [Test]
    [Arguments(-80.5, 100.0, false)]   // ends left of the viewport
    [Arguments(-79.5, 100.0, true)]    // half a px still on screen
    [Arguments(1366.5, 100.0, false)]  // starts past the right edge
    [Arguments(1365.5, 100.0, true)]
    [Arguments(100.0, -14.5, false)]   // ends above the top edge
    [Arguments(100.0, 1023.5, true)]   // half a px row on screen
    public async Task Culling_LowerLabelsByTheirBox(double x, double y, bool placed)
    {
        var camera = Camera();
        var (placer, _) = Single(camera, At(camera, 1, LabelPriority.Poi, x, y, w: 80));
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(placed ? 1 : 0);
        await Assert.That(placer.OffscreenCount).IsEqualTo(placed ? 0 : 1);
    }

    [Test]
    public async Task Culling_ALongNameFromFarOutside_IsShownWhereItReachesTheView()
    {
        // A 2000 px name right of an anchor 1990 px left of the view ends
        // 10 px inside it; one 20 px farther left ends outside.
        var camera = Camera(bearingDeg: 40);
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Poi, -1990, 100, w: 2000),
            At(camera, 2, LabelPriority.Poi, -2010, 200, w: 2000));
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        await Assert.That(placer.OffscreenCount).IsEqualTo(1);
    }

    [Test]
    public async Task Culling_AnUnmeasuredLabelFarOutside_CountsOffScreen()
    {
        var camera = Camera();
        var far = camera.ScreenToWorld(new ScreenPoint(-5000, 100));
        var (placer, _) = Single(camera,
            new LabelCandidate(1, far, 0, 0, LabelAlign.Right, LabelPriority.Poi, LabelLook.Name, "no size", 0));
        placer.Tick(0);
        await Assert.That(placer.OffscreenCount).IsEqualTo(1);
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(0);
    }

    [Test]
    public async Task Culling_LabelsFarOutside_LeaveEveryMarkItsOwnSymbol()
    {
        // A mark's name may lie on its own symbol and on no other's, also
        // with labels skipped before and between them.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Aton, -5000, 100),
            At(camera, 2, LabelPriority.Aton, 300, 300, dx: -10, dy: -7, symbol: 20),
            At(camera, 3, LabelPriority.Aton, 9000, 100),
            At(camera, 4, LabelPriority.Poi, 230, 300));
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([2]);
        await Assert.That(placer.DroppedCount).IsEqualTo(1);
        await Assert.That(placer.OffscreenCount).IsEqualTo(2);
    }

    [Test]
    [Arguments(0.0, 60.0)]
    [Arguments(0.0, 900.0)]
    [Arguments(215.0, 60.0)]
    [Arguments(215.0, 900.0)]
    public async Task Culling_ALabelPannedIntoView_ComesWithTheFirstPassItTouchesTheView(double bearing, double panPx)
    {
        // A drag of 60 px a frame and a fling of 900 px a frame, from
        // 8000 px outside: shown in the first frame whose view its box meets.
        var camera = Camera(bearing);
        var label = At(camera, 1, LabelPriority.Poi, ViewportWidth + 8000, 500);
        var (placer, _) = Single(camera, label);
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        int frames = 0;
        while (PreferredBox(camera, label).Left >= ViewportWidth)
        {
            await Assert.That(placer.Placed.Length).IsEqualTo(0);
            camera.PanByScreen(-panPx, 0);
            placer.Tick(++frames * FrameMs);
        }
        await Assert.That(frames).IsGreaterThan(5);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
    }

    [Test]
    [Arguments(700.0)]    // outside the view by less than the skip's margin
    [Arguments(5000.0)]
    public async Task Culling_ALabelThatLeftAndCameBack_IsPlacedInSourceOrder(double panPx)
    {
        // Of two colliding names the one shown keeps its place when the
        // source reorders, but only while it stays in view.
        var camera = Camera();
        var a = At(camera, 1, LabelPriority.Poi, 600, 500);
        var b = At(camera, 2, LabelPriority.Poi, 610, 500);
        var (placer, source) = Single(camera, a, b);
        placer.Tick(0);
        source.Set(b, a);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        camera.PanByScreen(-panPx, 0);
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        camera.PanByScreen(panPx, 0);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([2]);
    }

    // ---- What starts a pass, and when ----

    [Test]
    public async Task CameraMove_RePlaces_WithoutSettle()
    {
        // The placer follows the camera's version itself: a zoom with no
        // settle (a programmatic move) re-places once the interval allows.
        var camera = Camera();
        var (placer, _) = Single(camera, At(camera, 1, LabelPriority.Poi, 100, 100));
        placer.Tick(0);
        long passes = placer.PassesCompleted;
        camera.ZoomAround(new ScreenPoint(0, 0), camera.Zoom + 1);
        placer.Tick(0);
        await Assert.That(placer.PassesCompleted).IsEqualTo(passes + 1);
        await Assert.That(Box(camera, placer.Placed[0]).Left).IsEqualTo(200).Within(1e-6);
    }

    [Test]
    public async Task CourseUpTurn_RePlacesLowerLabels_WithoutSettle()
    {
        // Two vessels 30 px apart east-west with 80 px labels: north-up they
        // collide; a course-up turn to east-up (a SetBearing per heading
        // update, never a settle) separates them, and both are placed.
        var camera = Camera();
        var west = camera.ScreenToWorld(new ScreenPoint(600, 500));
        var east = camera.ScreenToWorld(new ScreenPoint(630, 500));
        var (placer, _) = Single(camera,
            new LabelCandidate(1, west, 10, 0, LabelAlign.Right, LabelPriority.NamedVessel, LabelLook.Name, FakeLabelMetrics.Text(1, 80, 14), 0),
            new LabelCandidate(2, east, 10, 0, LabelAlign.Right, LabelPriority.NamedVessel, LabelLook.Name, FakeLabelMetrics.Text(2, 80, 14), 0));
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(1);
        for (int deg = 10; deg <= 90; deg += 10)
        {
            camera.SetBearing(deg);
            placer.Tick(0);
        }
        await Assert.That(placer.Placed.Length).IsEqualTo(2);
    }

    [Test]
    public async Task ReportBounds_StartsAPass_EvenWithTheCameraUnchanged()
    {
        var camera = Camera();
        var (placer, _) = Single(camera);
        placer.Tick(0);
        long passes = placer.PassesCompleted;
        camera.ReportBounds();
        placer.Tick(0);
        await Assert.That(placer.PassesCompleted).IsEqualTo(passes + 1);
    }

    [Test]
    public async Task SourceVersion_StartsAPass_WithTheNewCandidates()
    {
        var camera = Camera();
        var (placer, source) = Single(camera, At(camera, 1, LabelPriority.Poi, 100, 100));
        placer.Tick(0);
        await Assert.That(placer.Tick(0)).IsFalse();
        source.Set(At(camera, 2, LabelPriority.Poi, 100, 100));
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(Keys(placer)).IsEquivalentTo([2]);
    }

    [Test]
    public async Task Resize_RePlaces_AndCullsToTheNewSize()
    {
        var camera = Camera();
        var (placer, _) = Single(camera, At(camera, 1, LabelPriority.Poi, 1300, 100));
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(1);
        // Shrinking to a 200 px strip about the centre puts the anchor at
        // 1300 - 683 + 100 = 717, past the new right edge.
        camera.SetViewport(200, 1024, 2);
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
    }

    [Test]
    public async Task HiddenCamera_PlacesNothing_UntilVisibleAgain()
    {
        var camera = Camera();
        var (placer, source) = Single(camera, At(camera, 1, LabelPriority.Poi, 100, 100), At(camera, 2, LabelPriority.Danger, 300, 300));
        placer.Tick(0);
        camera.SetViewport(0, 0, 2);
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        await Assert.That(placer.IsComplete).IsTrue();
        source.Touch();
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        camera.SetViewport(ViewportWidth, ViewportHeight, 2);
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(placer.Placed.Length).IsEqualTo(2);
    }

    [Test]
    public async Task Interval_PassesStartAtMostEveryInterval_WhileTheCameraMovesEveryFrame()
    {
        // Frames 10 ms apart, the camera panning every frame for one
        // second: passes start at 0, 200, 400, 600 and 800 ms of frame time
        // with the default interval, every frame with none. The budget
        // clock plays no part.
        foreach (var (interval, expected) in new[] { (LabelPlacer.DefaultMinPassInterval, 5L), (TimeSpan.Zero, 100L) })
        {
            var camera = Camera();
            var placer = Placer(camera, Stepping(1000), minPassInterval: interval);
            placer.AddSource(new FakeLabelSource(At(camera, 1, LabelPriority.Poi, 300, 300)));
            for (int frame = 0; frame < 100; frame++)
            {
                camera.PanByScreen(1, 0);
                placer.Tick(frame * 10);
            }
            await Assert.That(placer.PassesCompleted).IsEqualTo(expected).Because($"interval {interval}");
        }
    }

    [Test]
    public async Task SettleEverySixFrames_APassStillPublishesOnTime()
    {
        // 400 labels at 32 per frame need 13 frames. A course-up settle
        // every 6 frames does not restart the pass: the first publishes in
        // frame 13, and passes keep completing after it: a pass takes 13
        // frames (217 ms at 60 Hz), more than the 200 ms interval, so they
        // run back to back, 46 in 600 frames.
        var camera = Camera();
        var placer = Placer(camera, Stepping(1), minPassInterval: LabelPlacer.DefaultMinPassInterval);
        placer.AddSource(new FakeLabelSource(Grid(camera, 400, LabelPriority.Poi)));
        void Settle(int frame)
        {
            if (frame % 6 != 0) return;
            camera.SetBearing(camera.BearingDeg + 0.5);
            camera.Settle();
        }
        await Assert.That(FramesUntilPublished(placer, 0, Settle)).IsEqualTo(13);
        for (int frame = 14; frame <= 600; frame++)
        {
            Settle(frame);
            placer.Tick(frame * FrameMs);
        }
        await Assert.That(placer.PassesCompleted).IsEqualTo(46L);
    }

    [Test]
    public async Task ViewportChangingEveryFrame_APassStillPublishesOnTime()
    {
        var camera = Camera();
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(new FakeLabelSource(Grid(camera, 400, LabelPriority.Poi)));
        int frames = FramesUntilPublished(placer, 0, frame => camera.SetViewport(frame % 2 == 0 ? 1366 : 1360, 1024, 2));
        await Assert.That(frames).IsEqualTo(13);
    }

    [Test]
    public async Task AddSourceMidPass_DoesNotRestart_ItsLabelsComeWithTheNextPass()
    {
        var camera = Camera();
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(new FakeLabelSource(Grid(camera, 400, LabelPriority.Poi)));
        var later = new FakeLabelSource(At(camera, 9000, LabelPriority.Aton, 1300, 1000));
        int frames = FramesUntilPublished(placer, 0, frame => { if (frame == 3) placer.AddSource(later); });
        await Assert.That(frames).IsEqualTo(13);
        await Assert.That(Keys(placer)).DoesNotContain(9000);
        FramesUntilPublished(placer, placer.PassesCompleted);
        await Assert.That(Keys(placer)).Contains(9000);
    }

    [Test]
    public async Task RemoveSourceMidPass_DoesNotRestart_ItsLabelsAreNotPublished()
    {
        var camera = Camera();
        var gone = new FakeLabelSource(Grid(camera, 400, LabelPriority.Poi));
        var stays = new FakeLabelSource(At(camera, 9000, LabelPriority.Aton, 1300, 1000));
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(gone);
        placer.AddSource(stays);
        int frames = FramesUntilPublished(placer, 0, frame => { if (frame == 3) placer.RemoveSource(gone); });
        await Assert.That(frames).IsEqualTo(13);
        await Assert.That(Keys(placer)).IsEquivalentTo([9000]);
    }

    [Test]
    public async Task DataChangeMidPass_RunsNext_TheRunningPassFinishes()
    {
        var camera = Camera();
        var source = new FakeLabelSource(Grid(camera, 100, LabelPriority.Poi));
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(source);
        placer.Tick(0);
        placer.Tick(0);
        source.Set(Grid(camera, 10, LabelPriority.Aton, keyBase: 500));
        placer.Tick(0);
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(Keys(placer)).IsEquivalentTo(Enumerable.Range(0, 100).ToArray());
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(Keys(placer)).IsEquivalentTo(Enumerable.Range(500, 10).ToArray());
        await Assert.That(placer.IsComplete).IsTrue();
    }

    [Test]
    public async Task SourceChangingEveryFrame_StillCompletesPasses()
    {
        // An AIS layer under a busy feed bumps its version every frame; a
        // pass that needs several slices must still finish and publish.
        var camera = Camera();
        var source = new FakeLabelSource(Grid(camera, 100, LabelPriority.Poi));
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(source);
        for (int frame = 0; frame < 20; frame++)
        {
            source.Touch();
            placer.Tick(0);
        }
        await Assert.That(placer.PassesCompleted).IsGreaterThanOrEqualTo(4L);
        await Assert.That(placer.Placed.Length).IsEqualTo(100);
    }

    [Test]
    public async Task PreviousLabelsStay_WhileTheNextPassRuns()
    {
        // After a move the helm keeps seeing the last labels (riding on
        // their anchors) until the new pass is complete: no blank frames.
        var camera = Camera();
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(new FakeLabelSource(Grid(camera, 100, LabelPriority.Poi)));
        RunToCompletion(placer);
        var before = placer.Placed.ToArray();
        camera.PanByScreen(5, 0);
        placer.Tick(0);
        await Assert.That(placer.DeferredCount).IsGreaterThan(0);
        await Assert.That(FirstDifference(placer.Placed.ToArray(), before)).IsEqualTo(-1);
        RunToCompletion(placer);
        await Assert.That(placer.Placed.Length).IsEqualTo(100);
    }

    [Test]
    public async Task ShownLabels_KeepTheirPlace_WhenTheSourceReorders()
    {
        // Two vessels' names collide. The one shown keeps its place when the
        // source lists the other first (sorted by range, say), so the chart
        // does not flip between them at every update.
        var camera = Camera();
        var a = At(camera, 1, LabelPriority.NamedVessel, 200, 200);
        var b = At(camera, 2, LabelPriority.NamedVessel, 210, 202);
        var (placer, source) = Single(camera, a, b);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        source.Set(b, a);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        // A higher priority still wins over a shown label.
        source.Set(b with { Priority = LabelPriority.Warn }, a);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([2]);
    }

    [Test]
    public async Task WorldRebased_AnchorsAreRecomposedNextToTheCamera()
    {
        // A long pan east carries the centre more than two worlds out; the
        // settle re-bases it. Every placed anchor is then next to the new
        // centre, and the labels stay where they were on screen.
        var camera = Camera(width: 1000, height: 800);
        camera.JumpTo(zoom: 2);
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Poi, 300, 300),
            At(camera, 2, LabelPriority.Danger, 600, 500));
        placer.Tick(0);
        camera.PanByScreen(-2.5 * MapCamera.TileSizePx * 4, 0);
        placer.Tick(0);
        var before = placer.Placed.ToArray().Select(p => Box(camera, p)).ToArray();
        camera.Settle();
        await Assert.That(Math.Abs(camera.Center.X)).IsLessThan(2.0);
        placer.Tick(0);
        var placed = placer.Placed.ToArray();
        await Assert.That(placed.All(p => Math.Abs(p.Anchor.X - camera.Center.X) <= 0.5)).IsTrue();
        var after = placed.Select(p => Box(camera, p)).ToArray();
        for (int i = 0; i < after.Length; i++)
            await Assert.That(after[i].Left).IsEqualTo(before[i].Left).Within(1e-6);
    }

    // ---- Rotation, world copies and pixel ratio ----

    [Test]
    public async Task Rotation_MovesAnchors_BoxesStayScreenAligned()
    {
        // Two vessels 30 px apart east-west with 80 px labels to the right.
        // North-up they share a row and collide; with east up (bearing 90)
        // the eastern one is 30 px above the other and both fit.
        foreach (var (bearing, expected) in new[] { (0.0, 1), (90.0, 2), (180.0, 1), (270.0, 2) })
        {
            var camera = Camera(bearingDeg: 0);
            var west = camera.ScreenToWorld(new ScreenPoint(600, 500));
            var east = camera.ScreenToWorld(new ScreenPoint(630, 500));
            camera.SetBearing(bearing);
            var (placer, _) = Single(camera,
                new LabelCandidate(1, west, 10, 0, LabelAlign.Right, LabelPriority.NamedVessel, LabelLook.Name, FakeLabelMetrics.Text(1, 80, 14), 0),
                new LabelCandidate(2, east, 10, 0, LabelAlign.Right, LabelPriority.NamedVessel, LabelLook.Name, FakeLabelMetrics.Text(2, 80, 14), 0));
            placer.Tick(0);
            await Assert.That(placer.Placed.Length).IsEqualTo(expected).Because($"bearing {bearing}");
            foreach (var p in placer.Placed.ToArray())
            {
                await Assert.That(p.OffsetX).IsEqualTo(10f);
                await Assert.That(p.OffsetY).IsEqualTo(-7f);
            }
        }
    }

    [Test]
    public async Task Antimeridian_AnchorInAnotherWorldCopy_IsUnwrappedNearTheCamera()
    {
        var camera = new MapCamera(ViewportWidth, ViewportHeight, 2);
        camera.JumpTo(Projection.ToWorld(-17, 179.99), 12);
        var near = camera.ScreenToWorld(new ScreenPoint(700, 500));
        var (placer, _) = Single(camera,
            new LabelCandidate(1, near with { X = near.X - 1 }, 0, 0, LabelAlign.Right, LabelPriority.Aton, LabelLook.Name, FakeLabelMetrics.Text(1, 50, 14), 0),
            new LabelCandidate(2, near with { X = near.X + 1, Y = near.Y + 1e-4 }, 0, 0, LabelAlign.Right, LabelPriority.Danger, LabelLook.Name, FakeLabelMetrics.Text(2, 50, 14), 0));
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(2);
        foreach (var p in placer.Placed.ToArray())
            await Assert.That(Math.Abs(p.Anchor.X - near.X)).IsLessThan(0.01);
    }

    // Zoomed out, a point is on screen in two copies.
    [Test]
    [Arguments(LabelPriority.OwnShip)]
    [Arguments(LabelPriority.Danger)]
    public async Task AnAnchorItsSourcePlaced_StaysInItsCopy_AndCollidesThere(LabelPriority priority)
    {
        var camera = new MapCamera(1600, ViewportHeight, 2);
        camera.JumpTo(new WorldPoint(0.5, 0.5), 1);
        var left = camera.ScreenToWorld(new ScreenPoint(600, 500));
        var right = left with { X = left.X + 1 };
        var (placer, _) = Single(camera,
            new LabelCandidate(1, right, 0, 0, LabelAlign.Right, priority, LabelLook.Name, FakeLabelMetrics.Text(1, 50, 14), 0) { AnchorIsPlaced = true },
            new LabelCandidate(2, left, 0, 0, LabelAlign.Right, LabelPriority.Poi, LabelLook.Name, FakeLabelMetrics.Text(2, 50, 14), 0),
            new LabelCandidate(3, right, 0, 0, LabelAlign.Right, LabelPriority.Poi, LabelLook.Name, FakeLabelMetrics.Text(3, 50, 14), 0) { AnchorIsPlaced = true });

        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1, 2]);
        await Assert.That(placer.Placed.ToArray().Single(p => p.Key == 1).Anchor).IsEqualTo(right);

        // Composed again for a moved camera, too.
        camera.PanByScreen(5, 0);
        placer.Tick(0);
        await Assert.That(placer.Placed.ToArray().Single(p => p.Key == 1).Anchor).IsEqualTo(right);
    }

    [Test]
    public async Task PixelRatioChange_RePlacesThroughTheMetrics_WithTheSamePlacement()
    {
        // A new ratio changes nothing in CSS pixels by itself; the atlas
        // rebuilds at it and bumps the metrics, which re-places. For
        // unchanged sizes the result is the same.
        var camera = Camera(devicePixelRatio: 1);
        var metrics = new FakeLabelMetrics();
        var rng = new Random(7);
        var candidates = Enumerable.Range(0, 200).Select(i => At(camera, i, (LabelPriority)rng.Next(6),
            rng.NextDouble() * ViewportWidth, rng.NextDouble() * ViewportHeight, w: 40 + rng.Next(80))).ToArray();
        var placer = new LabelPlacer(camera, metrics, budgetMs: Unbounded, minPassInterval: TimeSpan.Zero);
        placer.AddSource(new FakeLabelSource(candidates));
        placer.Tick(0);
        var atOne = placer.Placed.ToArray();
        foreach (double dpr in new[] { 1.5, 2, 3 })
        {
            long passes = placer.PassesCompleted;
            camera.SetViewport(ViewportWidth, ViewportHeight, dpr);
            await Assert.That(placer.Tick(0)).IsFalse();
            await Assert.That(placer.PassesCompleted).IsEqualTo(passes);
            metrics.MetricsVersion++;
            placer.Tick(0);
            await Assert.That(placer.PassesCompleted).IsEqualTo(passes + 1);
            await Assert.That(FirstDifference(placer.Placed.ToArray(), atOne)).IsEqualTo(-1);
        }
    }

    // ---- Budget ----

    [Test]
    public async Task Budget_DefersTheRest_AndPublishesWhenComplete()
    {
        // The clock moves 1 ms per read and is read every 8 labels, so a
        // 4 ms budget places 32 labels per tick. Placed changes once, when
        // the pass is done.
        var camera = Camera();
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(new FakeLabelSource(Grid(camera, 100, LabelPriority.Poi)));
        await Assert.That(placer.Tick(0)).IsFalse();
        await Assert.That(placer.DeferredCount).IsEqualTo(100 - 4 * LabelPass.ClockCheckInterval);
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        await Assert.That(placer.IsComplete).IsFalse();
        await Assert.That(placer.Tick(0)).IsFalse();
        await Assert.That(placer.DeferredCount).IsEqualTo(100 - 64);
        await Assert.That(placer.Tick(0)).IsFalse();
        long version = placer.Version;
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(placer.Version).IsEqualTo(version + 1);
        await Assert.That(placer.IsComplete).IsTrue();
        await Assert.That(placer.DeferredCount).IsEqualTo(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(100);
        await Assert.That(placer.Tick(0)).IsFalse();
    }

    [Test]
    public async Task Budget_DangerStageIsNotCut_ItsLabelsShowInTheFirstTick()
    {
        // A clock that has run out before the first label: every Danger
        // label still shows in the first tick, and the lower labels follow
        // one clock interval at a time.
        var camera = Camera();
        var labels = Grid(camera, 60, LabelPriority.Poi).Concat(Grid(camera, 30, LabelPriority.Danger, keyBase: 1000, top: 600)).ToArray();
        var placer = Placer(camera, Stepping(1000));
        placer.AddSource(new FakeLabelSource(labels));
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(placer.Placed.Length).IsEqualTo(30);
        await Assert.That(placer.DeferredCount).IsEqualTo(60 - LabelPass.ClockCheckInterval);
        // 52 POI labels left, 8 per tick: 7 more ticks.
        int ticks = RunToCompletion(placer);
        await Assert.That(ticks).IsEqualTo(7);
        await Assert.That(placer.Placed.Length).IsEqualTo(90);
        await Assert.That(placer.Placed.ToArray().Take(30).All(p => p.Priority == LabelPriority.Danger)).IsTrue();
    }

    [Test]
    public async Task Budget_DeferralIsDeterministic_AndMatchesOneUnboundedPass()
    {
        // The same crowded scene placed in one pass, and in slices of
        // several sizes: the final placement is identical, and two runs
        // with the same clock slice identically.
        var camera = Camera(bearingDeg: 33);
        // One source for every placer: placements name it by reference.
        var source = new FakeLabelSource(LabelPlacerFuzzTests.RandomScene(new Random(0x5EED), camera, 500));
        var unbounded = Placer(camera, budgetMs: Unbounded);
        unbounded.AddSource(source);
        unbounded.Tick(0);
        await Assert.That(unbounded.IsComplete).IsTrue();
        var expected = unbounded.Placed.ToArray();

        foreach (double stepMs in new[] { 0.3, 1, 2.5, 5 })
        {
            List<int>[] runs = [[], []];
            foreach (var slices in runs)
            {
                var placer = Placer(camera, Stepping(stepMs));
                placer.AddSource(source);
                do
                {
                    placer.Tick(0);
                    slices.Add(placer.DeferredCount);
                }
                while (!placer.IsComplete);
                await Assert.That(FirstDifference(placer.Placed.ToArray(), expected)).IsEqualTo(-1).Because($"step {stepMs} ms");
            }
            await Assert.That(runs[0]).IsEquivalentTo(runs[1], TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(runs[0].Count).IsGreaterThan(1);
        }
    }

    [Test]
    public async Task Budget_CameraMovesMidPass_ThePassPublishesForTheCameraItStartedWith()
    {
        // The pass projected its candidates at its start: a zoom between
        // slices does not mix two cameras into one placement.
        var camera = Camera();
        var source = new FakeLabelSource(Grid(camera, 100, LabelPriority.Poi));
        var reference = Placer(camera, budgetMs: Unbounded);
        reference.AddSource(source);
        reference.Tick(0);

        var placer = Placer(camera, Stepping(1));
        placer.AddSource(source);
        placer.Tick(0);
        camera.ZoomAround(new ScreenPoint(0, 0), camera.Zoom + 0.5);
        FramesUntilPublished(placer, 0);
        await Assert.That(FirstDifference(placer.Placed.ToArray(), reference.Placed.ToArray())).IsEqualTo(-1);
    }

    [Test]
    public async Task NextWork_IsNowForAMovedCamera_AndTheIntervalsEndForAPassHeldBack()
    {
        var camera = Camera();
        var source = new FakeLabelSource(At(camera, 1, LabelPriority.Poi, 100, 100));
        var placer = Placer(camera, budgetMs: Unbounded, minPassInterval: TimeSpan.FromMilliseconds(200));
        placer.AddSource(source);
        placer.Tick(0);
        camera.PanByScreen(10, 0);
        await Assert.That(placer.NextWorkMs(10)).IsEqualTo(10);
        placer.Tick(10);
        await Assert.That(placer.NextWorkMs(20)).IsEqualTo(200);
    }

    [Test]
    public async Task ANewDangerMidPass_StartsThePassOver_WithoutWaitingForTheInterval()
    {
        var camera = Camera();
        var lower = Grid(camera, 100, LabelPriority.Poi);
        var source = new FakeLabelSource(lower);
        var placer = Placer(camera, Stepping(1), minPassInterval: TimeSpan.FromMilliseconds(200));
        placer.AddSource(source);
        placer.Tick(0);
        source.Set([At(camera, 500, LabelPriority.Danger, 700, 900), .. lower]);
        placer.Tick(10);
        await Assert.That(placer.DeferredCount).IsEqualTo(100 - 4 * LabelPass.ClockCheckInterval);
    }

    // ---- Exception safety ----

    [Test]
    public async Task SourceThatThrows_LeavesNoHalfBuiltState()
    {
        // A source whose getter throws while it is read: Tick throws,
        // nothing half-read is placed later, and placing starts over once
        // the source reads again.
        var camera = Camera();
        var good = new FakeLabelSource(At(camera, 1, LabelPriority.Poi, 100, 100), At(camera, 2, LabelPriority.Danger, 100, 200));
        var flaky = new ThrowingLabelSource(At(camera, 3, LabelPriority.Aton, 100, 300));
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(good);
        placer.AddSource(flaky);
        flaky.Throws = true;
        await Assert.That(() => placer.Tick(0)).Throws<InvalidOperationException>();
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        await Assert.That(placer.IsComplete).IsFalse();
        flaky.Throws = false;
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(Keys(placer)).IsEquivalentTo([1, 2, 3]);
    }

    [Test]
    public async Task AChangeThatCouldNotBeRead_IsReadAgain()
    {
        var camera = Camera();
        var source = new ThrowingLabelSource(At(camera, 1, LabelPriority.Danger, 100, 100));
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(source);
        placer.Tick(0);
        source.Candidates = [At(camera, 2, LabelPriority.Danger, 100, 100)];
        source.LabelVersion++;
        source.Throws = true;
        await Assert.That(() => placer.Tick(1)).Throws<InvalidOperationException>();
        source.Throws = false;
        placer.Tick(2);
        await Assert.That(Keys(placer)).IsEquivalentTo([2]);
    }

    private sealed class ThrowingLabelSource(params LabelCandidate[] candidates) : ILabelSource
    {
        public bool Throws { get; set; }

        public long LabelVersion { get; set; } = 1;

        public LabelCandidate[] Candidates { get; set; } = candidates;

        public ReadOnlySpan<LabelCandidate> LabelCandidates =>
            Throws ? throw new InvalidOperationException("the layer failed") : Candidates;

        public int DangerCount => FakeLabelSource.DangerPrefixOf(Candidates);
    }
}

using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using static OnaPlotter.Tests.Engine.Map.LabelTestSupport;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// The Danger stage of <see cref="LabelPlacer"/> (<see cref="DangerLabels"/>):
/// never dropped while its label, symbol or anchor is on screen; moved into
/// the viewport; the first clear place down, else up, else a column beside,
/// else the bottom edge; never over its own symbol once moved; leaders kept
/// clear as thin lines; unmeasured texts kept at their last size or an
/// estimate; placed for every camera change in the same frame; and a new
/// MOB labelled at once.
/// </summary>
public class DangerLabelsTests
{
    private const float H = 14;
    private const double Gap = LabelPlacer.GapPx;
    private const double Unbounded = 1e9;

    private static (LabelPlacer Placer, FakeLabelSource Source) Single(MapCamera camera, params LabelCandidate[] candidates)
    {
        var source = new FakeLabelSource(candidates);
        var placer = Placer(camera, budgetMs: Unbounded);
        placer.AddSource(source);
        return (placer, source);
    }

    private static int[] Keys(LabelPlacer placer) => placer.Placed.ToArray().Select(p => checked((int)p.Key)).ToArray();

    private static PlacedLabel Label(LabelPlacer placer, long key) => placer.Placed.ToArray().Single(p => p.Key == key);

    private static bool Inside((double Left, double Top, double Right, double Bottom) b, MapCamera camera) =>
        b.Left >= -1e-4 && b.Top >= -1e-4 && b.Right <= camera.ViewportWidth + 1e-4 && b.Bottom <= camera.ViewportHeight + 1e-4;

    private static bool Overlap((double Left, double Top, double Right, double Bottom) a, (double Left, double Top, double Right, double Bottom) b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    // ---- Collisions between Danger labels ----

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FourHundredDangerLabels_OnOneSpotOrCrowded_AreAllPlaced(bool oneSpot)
    {
        var camera = Camera();
        var scene = oneSpot ? CrowdLabelScenes.OneSpot(camera) : CrowdLabelScenes.AlarmCrowd(camera);
        var placer = new LabelPlacer(camera, CrowdLabelScenes.Metrics, budgetMs: Unbounded, minPassInterval: TimeSpan.Zero);
        placer.AddSource(new FakeLabelSource(scene));

        placer.Tick(0);

        await Assert.That(scene.Length).IsEqualTo(400);
        await Assert.That(Keys(placer)).IsEquivalentTo(scene.Select(c => (int)c.Key));
    }

    [Test]
    public async Task CrowdedScenes_AreTheSameEveryTime()
    {
        var camera = Camera();
        var crowd = CrowdLabelScenes.AlarmCrowd(camera);
        await Assert.That(crowd.SequenceEqual(CrowdLabelScenes.AlarmCrowd(camera))).IsTrue();
        await Assert.That(crowd.All(c => c.Priority == LabelPriority.Danger)).IsTrue();
        await Assert.That(CrowdLabelScenes.OneSpot(camera).Select(c => c.Anchor).Distinct().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task TwoOnOneSpot_BothPlaced_TheSecondBelowWithALeader()
    {
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 300, dx: 12, dy: -7),
            At(camera, 2, LabelPriority.Danger, 400, 300, dx: 12, dy: -7));
        placer.Tick(0);
        var first = placer.Placed[0];
        var second = placer.Placed[1];
        await Assert.That(first.HasLeader).IsFalse();
        await Assert.That(first.OffsetY).IsEqualTo(-7f);
        await Assert.That(second.HasLeader).IsTrue();
        await Assert.That(second.OffsetX).IsEqualTo(12f);
        // Exactly one gap below the first label.
        await Assert.That((double)second.OffsetY).IsEqualTo(-7 + H + Gap).Within(1e-4);
        // The leader runs from the anchor to the box's nearest point: its
        // left edge, at the anchor's height clamped into the box.
        await Assert.That(second.LeaderEnd).IsEqualTo(new ScreenPoint(12, second.OffsetY));
    }

    [Test]
    public async Task Stack_LandsOnTheFirstClearPlaceBelow()
    {
        // A 30 px tall label at 300, then three 14 px ones on the same spot.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 300, h: 30),
            At(camera, 2, LabelPriority.Danger, 400, 300),
            At(camera, 3, LabelPriority.Danger, 400, 300),
            At(camera, 4, LabelPriority.Danger, 400, 300));
        placer.Tick(0);
        var tops = placer.Placed.ToArray().Select(p => Box(camera, p).Top - 300).ToArray();
        await Assert.That(tops[0]).IsEqualTo(0).Within(1e-4);
        await Assert.That(tops[1]).IsEqualTo(30 + Gap).Within(1e-4);
        await Assert.That(tops[2]).IsEqualTo(30 + Gap + H + Gap).Within(1e-4);
        await Assert.That(tops[3]).IsEqualTo(30 + 3 * Gap + 2 * H).Within(1e-4);
    }

    [Test]
    public async Task SkipsAGapTooSmall_ToTheFirstThatFits()
    {
        // Labels at 100 and 119 leave a 5 px gap, too small for a 14 px
        // label: a third aimed at 100 lands below the second.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 100),
            At(camera, 2, LabelPriority.Danger, 400, 119),
            At(camera, 3, LabelPriority.Danger, 400, 100));
        placer.Tick(0);
        await Assert.That(Box(camera, placer.Placed[2]).Top).IsEqualTo(119 + H + Gap).Within(1e-4);
    }

    [Test]
    public async Task FirstClearPlaceBelow_IsPastTheLowestOfEveryOverlap()
    {
        // Two protected symbols under the label: 410..430 x 290..310 and
        // 430..490 x 270..330. The label must clear both, so it starts one
        // gap below 330, whichever of them is found first.
        var camera = Camera();
        foreach (bool bigFirst in new[] { false, true })
        {
            var small = LabelCandidate.SymbolOnly(10, camera.ScreenToWorld(new ScreenPoint(420, 300)), LabelPriority.Danger, 20);
            var big = LabelCandidate.SymbolOnly(11, camera.ScreenToWorld(new ScreenPoint(460, 300)), LabelPriority.Danger, 60);
            var label = At(camera, 1, LabelPriority.Danger, 400, 295, w: 100, dy: 0);
            var (placer, _) = Single(camera, bigFirst ? [big, small, label] : [small, big, label]);
            placer.Tick(0);
            await Assert.That(Box(camera, Label(placer, 1)).Top).IsEqualTo(330 + Gap).Within(1e-4).Because($"big first {bigFirst}");
        }
    }

    [Test]
    public async Task AtTheBottomEdge_MovesUpInstead()
    {
        var camera = Camera();
        double y = ViewportHeight - H;
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, y),
            At(camera, 2, LabelPriority.Danger, 400, y));
        placer.Tick(0);
        await Assert.That(Box(camera, placer.Placed[1]).Bottom).IsEqualTo(y - Gap).Within(1e-4);
        await Assert.That(placer.Placed[1].HasLeader).IsTrue();
    }

    [Test]
    public async Task NoRoomUpOrDown_TakesTheColumnBeside()
    {
        // A 40 px tall viewport holds two 14 px labels a column: the third
        // goes one label width plus the gap to the right, at its own height.
        var camera = Camera(height: 40);
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 2),
            At(camera, 2, LabelPriority.Danger, 400, 2),
            At(camera, 3, LabelPriority.Danger, 400, 2));
        placer.Tick(0);
        await Assert.That(Box(camera, placer.Placed[1]).Top).IsEqualTo(2 + H + Gap).Within(1e-4);
        var third = Box(camera, placer.Placed[2]);
        await Assert.That(third.Left).IsEqualTo(400 + 80 + Gap).Within(1e-4);
        await Assert.That(third.Top).IsEqualTo(2.0).Within(1e-4);
        await Assert.That(placer.Placed[2].HasLeader).IsTrue();
    }

    [Test]
    public async Task Columns_RightBeforeLeft_NearestFirst()
    {
        // Right of the stack is the viewport edge, so the third label goes left.
        var camera = Camera(height: 40);
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 1286, 2),
            At(camera, 2, LabelPriority.Danger, 1286, 2),
            At(camera, 3, LabelPriority.Danger, 1286, 2));
        placer.Tick(0);
        await Assert.That(Box(camera, placer.Placed[2]).Left).IsEqualTo(1286 - 80 - Gap).Within(1e-4);
    }

    [Test]
    public async Task Columns_AreCapped_ThenItsOwnPlace()
    {
        // Two rows a column in a 40 px tall viewport: the own column and
        // three each side hold 14 labels. The 15th stays at its own place,
        // over the first, although columns further out are free.
        var camera = Camera(height: 40);
        int fit = 2 * (1 + 2 * DangerLabels.MaxSideColumns);
        var labels = Enumerable.Range(0, fit + 1).Select(i => At(camera, i, LabelPriority.Danger, 643, 2)).ToArray();
        var (placer, _) = Single(camera, labels);
        placer.Tick(0);
        var boxes = placer.Placed.ToArray().Select(p => Box(camera, p)).ToArray();
        await Assert.That(boxes.Max(b => b.Left)).IsEqualTo(643 + DangerLabels.MaxSideColumns * (80 + Gap)).Within(1e-4);
        var last = boxes[^1];
        await Assert.That(last.Left).IsEqualTo(643.0).Within(1e-4);
        await Assert.That(last.Top).IsEqualTo(2.0).Within(1e-4);
        for (int i = 0; i < fit; i++)
        {
            for (int j = i + 1; j < fit; j++)
                await Assert.That(Overlap(boxes[i], boxes[j])).IsFalse();
        }
    }

    [Test]
    public async Task ColumnSearch_ReachesMaxShift_ThenTheColumnBeside()
    {
        // Labels on one spot at y 100 of a 1024 px viewport: the own column
        // takes the ones within reach (6 above, 16 below the start); the next
        // goes beside, not further down the screen, so every label stays
        // within MaxShiftPx of its target.
        var camera = Camera();
        var labels = Enumerable.Range(0, 30).Select(i => At(camera, i, LabelPriority.Danger, 400, 100)).ToArray();
        var (placer, _) = Single(camera, labels);
        placer.Tick(0);
        var boxes = placer.Placed.ToArray().Select(p => Box(camera, p)).ToArray();
        await Assert.That(boxes.All(b => Math.Abs(b.Top - 100) <= DangerLabels.MaxShiftPx + 1e-4)).IsTrue();
        await Assert.That(boxes.Count(b => Math.Abs(b.Left - 400) < 1e-4)).IsLessThan(30);
        await Assert.That(boxes.Any(b => Math.Abs(b.Left - (400 + 80 + Gap)) < 1e-4)).IsTrue();
    }

    [Test]
    public async Task SearchesPerRun_AreCapped_TheRestStayAtTheirOwnPlace()
    {
        // The first label sits where it asked; the next MaxSearchesPerRun
        // are searched and moved; any after them stay at their own place.
        var camera = Camera();
        int n = DangerLabels.MaxSearchesPerRun + 6;
        var labels = Enumerable.Range(0, n).Select(i => At(camera, i, LabelPriority.Danger, 400, 300)).ToArray();
        var (placer, _) = Single(camera, labels);
        placer.Tick(0);
        var atOwnPlace = placer.Placed.ToArray().Select(p => Box(camera, p))
            .Select(b => Math.Abs(b.Left - 400) < 1e-4 && Math.Abs(b.Top - 300) < 1e-4).ToArray();
        await Assert.That(atOwnPlace.Length).IsEqualTo(n);
        await Assert.That(atOwnPlace.Skip(1).Take(DangerLabels.MaxSearchesPerRun).Any(x => x)).IsFalse();
        await Assert.That(atOwnPlace.Skip(1 + DangerLabels.MaxSearchesPerRun).All(x => x)).IsTrue();
    }

    [Test]
    public async Task NoRoomAnywhere_StaysAtItsOwnPlace_InView()
    {
        // A 100 x 40 viewport holds one column of two labels: the third has
        // no column beside it and stays at its own place, over the first,
        // rather than out of sight or far from its target.
        var camera = Camera(width: 100, height: 40);
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 10, 2),
            At(camera, 2, LabelPriority.Danger, 10, 2),
            At(camera, 3, LabelPriority.Danger, 10, 2));
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(3);
        var third = Box(camera, placer.Placed[2]);
        await Assert.That(third.Top).IsEqualTo(2.0).Within(1e-4);
        await Assert.That(third.Left).IsEqualTo(10.0).Within(1e-4);
    }

    [Test]
    public async Task AScreenFullOfAnothersSymbol_StaysAtItsOwnPlace()
    {
        var camera = Camera(width: 100, height: 40);
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 50, 20, symbol: 400),
            At(camera, 2, LabelPriority.Danger, 10, 2),
            At(camera, 3, LabelPriority.Danger, 10, 35));
        placer.Tick(0);
        var second = Box(camera, Label(placer, 2));
        await Assert.That(second.Left).IsEqualTo(10.0).Within(1e-4);
        await Assert.That(second.Top).IsEqualTo(2.0).Within(1e-4);
        // One that sticks out below is brought into view, and no further.
        await Assert.That(Box(camera, Label(placer, 3)).Bottom).IsEqualTo(40.0).Within(1e-4);
    }

    [Test]
    public async Task ViewportOneLabelTall_BothStayInViewApart()
    {
        var camera = Camera(height: 16);
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 1),
            At(camera, 2, LabelPriority.Danger, 400, 1));
        placer.Tick(0);
        var second = Box(camera, placer.Placed[1]);
        await Assert.That(Inside(second, camera)).IsTrue();
        await Assert.That(Overlap(Box(camera, placer.Placed[0]), second)).IsFalse();
    }

    [Test]
    public async Task ShownFirst_TheStackDoesNotReshuffleWhenTheSourceReorders()
    {
        var camera = Camera();
        var a = At(camera, 1, LabelPriority.Danger, 400, 300);
        var b = At(camera, 2, LabelPriority.Danger, 400, 300);
        var (placer, source) = Single(camera, a, b);
        placer.Tick(0);
        await Assert.That(Label(placer, 1).HasLeader).IsFalse();
        source.Set(b, a);
        placer.Tick(0);
        await Assert.That(Label(placer, 1).HasLeader).IsFalse();
        await Assert.That(Label(placer, 2).HasLeader).IsTrue();
    }

    // ---- The viewport ----

    [Test]
    [Arguments(1340.0, 300.0, 1286.0, 293.0)]    // past the right edge: shifted left
    [Arguments(-30.0, 300.0, 0.0, 293.0)]        // past the left edge: shifted right
    [Arguments(600.0, -3.0, 600.0, 0.0)]         // past the top: shifted down
    [Arguments(600.0, 1022.0, 600.0, 1010.0)]    // past the bottom: shifted up
    public async Task StickingOut_IsMovedIntoTheViewport_WithALeader(double x, double y, double left, double top)
    {
        // "MOB 0.3 nm" must not be cut off at the edge.
        var camera = Camera();
        var (placer, _) = Single(camera, At(camera, 1, LabelPriority.Danger, x, y, dy: -7));
        placer.Tick(0);
        var box = Box(camera, placer.Placed[0]);
        await Assert.That(box.Left).IsEqualTo(left).Within(1e-4);
        await Assert.That(box.Top).IsEqualTo(top).Within(1e-4);
        await Assert.That(placer.Placed[0].HasLeader).IsTrue();
    }

    [Test]
    [Arguments(ViewportWidth - 5, 500.0, 18f, 0f, LabelAlign.Right)]     // right edge, name to the right
    [Arguments(5.0, 500.0, -98f, 0f, LabelAlign.Right)]                  // left edge, name to the left
    [Arguments(600.0, 5.0, 0f, -20f, LabelAlign.Above)]                  // top edge, chip above
    [Arguments(600.0, ViewportHeight - 5, 0f, 30f, LabelAlign.Center)]   // bottom edge, chip below
    public async Task TargetJustInsideAnEdge_LabelOutside_StillGetsItsLabel(double x, double y, float ox, float oy, LabelAlign align)
    {
        // A target in CPA alarm 5 px inside the edge, its label laid out
        // past the edge: the label is brought in, with a leader.
        var camera = Camera();
        var c = new LabelCandidate(1, camera.ScreenToWorld(new ScreenPoint(x, y)), ox, oy, align,
            LabelPriority.Danger, LabelLook.Name, FakeLabelMetrics.Text(1, 80, 14), 28);
        await Assert.That(Overlap(PreferredBox(camera, c), (0, 0, ViewportWidth, ViewportHeight))).IsFalse();
        var (placer, _) = Single(camera, c);
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(1);
        await Assert.That(placer.Placed[0].HasLeader).IsTrue();
        await Assert.That(Inside(Box(camera, placer.Placed[0]), camera)).IsTrue();
    }

    [Test]
    public async Task TargetOffScreen_SymbolReachingIn_GetsItsLabel_AndKeepsLowerLabelsOff()
    {
        // The anchor and label are off screen, but the 300 px symbol reaches
        // in: the label is brought in, and the POI label under the symbol is
        // dropped. Far enough out, nothing of it is on screen and the POI stays.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, -100, 5, dx: -50, symbol: 300),
            At(camera, 2, LabelPriority.Poi, 10, 10));
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        await Assert.That(Inside(Box(camera, placer.Placed[0]), camera)).IsTrue();
        var (far, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, -400, 5, dx: -50, symbol: 300),
            At(camera, 2, LabelPriority.Poi, 10, 10));
        far.Tick(0);
        await Assert.That(Keys(far)).IsEquivalentTo([2]);
        await Assert.That(far.OffscreenCount).IsEqualTo(1);
    }

    // ---- Symbols ----

    [Test]
    public async Task MovedLabel_NeverCoversItsOwnSymbol()
    {
        // A MOB at y 10 with its chip above (offset -6, 28 tall): the chip
        // would end above the screen, so it is moved; moved, it no longer
        // sits beside its 30 px symbol (585..615 x -5..25), so it clears it
        // and lands one gap below.
        var camera = Camera();
        var c = new LabelCandidate(1, camera.ScreenToWorld(new ScreenPoint(600, 10)), 0, -6, LabelAlign.Above,
            LabelPriority.Danger, LabelLook.CpaDanger, FakeLabelMetrics.Text(1, 80, 28), 30);
        var (placer, _) = Single(camera, c);
        placer.Tick(0);
        var box = Box(camera, placer.Placed[0]);
        await Assert.That(Overlap(box, (585, -5, 615, 25))).IsFalse();
        await Assert.That(box.Top).IsEqualTo(25 + Gap).Within(1e-4);
        await Assert.That(placer.Placed[0].HasLeader).IsTrue();
    }

    [Test]
    public async Task AtItsPreferredPlace_ALabelMayCoverItsOwnSymbol_NeverAnothers()
    {
        // Danger 1's label (395..435 x 295..309) lies on its own symbol
        // (390..410 x 290..310): the source chose that offset, so it stays.
        // Danger 2's label (300..500 x 282..296) lies across both: it moves
        // past the lowest bottom it overlaps, 310, with a leader.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 300, w: 40, dx: -5, dy: -5, symbol: 20),
            At(camera, 2, LabelPriority.Danger, 300, 300, w: 200, dy: -18, symbol: 20));
        placer.Tick(0);
        await Assert.That(placer.Placed[0].HasLeader).IsFalse();
        var moved = placer.Placed[1];
        await Assert.That(moved.HasLeader).IsTrue();
        await Assert.That(Box(camera, moved).Top).IsEqualTo(310 + Gap).Within(1e-4);
    }

    [Test]
    public async Task LowerLabels_NeverDisplaceOrCoverADanger()
    {
        var camera = Camera();
        var crowd = Enumerable.Range(0, 20).Select(i => At(camera, i, LabelPriority.Warn, 400, 300)).ToList();
        crowd.Add(At(camera, 99, LabelPriority.Danger, 400, 300));
        var (placer, _) = Single(camera, crowd.ToArray());
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([99]);
        await Assert.That(placer.Placed[0].HasLeader).IsFalse();
    }

    // ---- Leaders ----

    [Test]
    public async Task Leader_IsKeptClearOfLowerLabels()
    {
        // The second Danger label moves 16 px down with a leader from the
        // anchor (400, 300) to its box at (412, 309). A POI label across
        // that leader is dropped; one beside it is kept.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 300, dx: 12, dy: -7),
            At(camera, 2, LabelPriority.Danger, 400, 300, dx: 12, dy: -7),
            At(camera, 3, LabelPriority.Poi, 380, 302, w: 30, h: 4),
            At(camera, 4, LabelPriority.Poi, 300, 302, w: 30, h: 4));
        placer.Tick(0);
        await Assert.That(Keys(placer).Order().ToArray()).IsEquivalentTo([1, 2, 4]);
    }

    [Test]
    public async Task Leader_IsAThinLine_NotItsBoundingBox()
    {
        // Five Danger labels stacked from (400, 300), each 40 px right of the
        // anchor: the fifth's leader runs from (400, 300) to (440, 357). A
        // small POI label at 402..408 x 345..351 is inside that leader's
        // bounding box but far from the line: it is kept.
        var camera = Camera();
        var stack = Enumerable.Range(1, 5).Select(i => At(camera, i, LabelPriority.Danger, 400, 300, dx: 40, dy: -7)).ToList();
        stack.Add(At(camera, 99, LabelPriority.Poi, 402, 345, w: 6, h: 6));
        var (placer, _) = Single(camera, stack.ToArray());
        placer.Tick(0);
        await Assert.That(Box(camera, Label(placer, 5)).Top).IsEqualTo(357.0).Within(1e-4);
        await Assert.That(Keys(placer)).Contains(99);
    }

    // ---- The stage on its own ----

    // A label anchored at the middle of the screen, which is exact, its box
    // (dx, dy) from there.
    private static LabelCandidate Mid(MapCamera camera, long key, float dx = 0, float dy = 0, float w = 80,
        LabelPriority priority = LabelPriority.Danger) =>
        new(key, camera.Center, dx, dy + H / 2, LabelAlign.Right, priority, LabelLook.Name, FakeLabelMetrics.Text(key, w, H), 0);

    private static DangerLabels Stage(MapCamera camera, params ILabelSource[] sources)
    {
        var stage = new DangerLabels();
        Run(stage, camera, sources);
        return stage;
    }

    private static void Run(DangerLabels stage, MapCamera camera, params ILabelSource[] sources) =>
        stage.Run(camera, [.. sources], Metrics);

    private static PlacedLabel Label(DangerLabels stage, long key) => stage.Placed.ToArray().Single(p => p.Key == key);

    private static (double Left, double Top) Corner(MapCamera camera, DangerLabels stage, long key)
    {
        var box = Box(camera, Label(stage, key));
        return (Math.Round(box.Left, 2), Math.Round(box.Top, 2));
    }

    private static LabelCandidate SymbolAt(MapCamera camera, long key, double x, double y, float size,
        LabelPriority priority = LabelPriority.Danger) =>
        LabelCandidate.SymbolOnly(key, camera.ScreenToWorld(new ScreenPoint(x, y)), priority, size);

    private static LabelBox Probe(double x, double y) => new(x - 1, y - 1, x + 1, y + 1, LabelLayout.NoOwner);

    private static async Task KeepsOff(DangerLabels stage, MapCamera camera, LabelBox probe)
    {
        var grid = new LabelGrid();
        grid.Reset(camera.ViewportWidth, camera.ViewportHeight);
        stage.AddObstaclesTo(grid);
        await Assert.That(stage.BlocksLower(probe, LabelLayout.NoOwner)).IsTrue();
        await Assert.That(grid.Overlaps(probe, LabelLayout.NoOwner)).IsTrue();
    }

    [Test]
    public async Task LowerLabels_AreKeptOffSymbolsLabelsLabelsOverOthersAndLeaders()
    {
        var camera = Camera();
        foreach (var priority in new[] { LabelPriority.Distress, LabelPriority.Danger })
        {
            await KeepsOff(Stage(camera, new FakeLabelSource(SymbolAt(camera, 1, 400, 300, 20, priority))), camera, Probe(400, 300));
            await KeepsOff(Stage(camera, new FakeLabelSource(At(camera, 1, priority, 400, 300))), camera, Probe(440, 307));
        }
        // The second of two on one spot moves down, and its leader runs there.
        var stacked = new FakeLabelSource(At(camera, 1, LabelPriority.Danger, 400, 300, dx: 12, dy: -7),
            At(camera, 2, LabelPriority.Danger, 400, 300, dx: 12, dy: -7));
        await KeepsOff(Stage(camera, stacked), camera, Probe(406, 305));
        // No room beside or below: the third, wider, lies over the first.
        var small = Camera(width: 100, height: 40);
        var over = new FakeLabelSource(At(small, 1, LabelPriority.Danger, 10, 2), At(small, 2, LabelPriority.Danger, 10, 2),
            At(small, 3, LabelPriority.Danger, 10, 2, w: 90));
        await KeepsOff(Stage(small, over), small, Probe(97, 9));
    }

    [Test]
    public async Task SymbolsInOneRowOrColumn_EachKeepLabelsOff()
    {
        var camera = Camera();
        var stage = Stage(camera, new FakeLabelSource(
            SymbolAt(camera, 1, 400, 300, 20), SymbolAt(camera, 2, 400, 400, 20), SymbolAt(camera, 3, 500, 400, 20)));

        await KeepsOff(stage, camera, Probe(400, 300));
        await KeepsOff(stage, camera, Probe(400, 400));
        await KeepsOff(stage, camera, Probe(500, 400));
    }

    // Two sizes of symbol can share a corner: the second is one of its own.
    [Test]
    [Arguments(405, 305, 418, 318)]
    [Arguments(395, 295, 382, 282)]
    public async Task SymbolsThatShareACorner_EachKeepLabelsOff(double x, double y, double probeX, double probeY)
    {
        var camera = Camera();
        var stage = Stage(camera, new FakeLabelSource(SymbolAt(camera, 1, 400, 300, 20), SymbolAt(camera, 2, x, y, 30)));

        await KeepsOff(stage, camera, Probe(probeX, probeY));
    }

    [Test]
    public async Task SymbolOwners_CountTheCandidatesOfEverySource_AndGoWithTheSymbol()
    {
        var camera = Camera();
        var first = new FakeLabelSource(At(camera, 1, LabelPriority.Danger, 100, 100), At(camera, 2, LabelPriority.Danger, 200, 200));
        var second = new FakeLabelSource(SymbolAt(camera, 7, 400, 300, 20));
        var stage = Stage(camera, first, second);
        await Assert.That(stage.SymbolOwnerOf(second, 7)).IsEqualTo(2);

        Run(stage, camera, first);

        await Assert.That(stage.SymbolOwnerOf(second, 7)).IsEqualTo(LabelLayout.NoOwner);
    }

    [Test]
    public async Task ALabelThatWasAway_IsANewOne_WithoutItsOldSizeOrPlace()
    {
        var camera = Camera();
        var a = At(camera, 1, LabelPriority.Danger, 400, 300);
        var b = At(camera, 2, LabelPriority.Danger, 400, 300);
        var c = At(camera, 3, LabelPriority.Danger, 400, 300);
        var source = new FakeLabelSource(a, b, c);
        var stage = Stage(camera, source);
        source.Set(a);
        Run(stage, camera, source);
        await Assert.That(stage.SawNewKey).IsFalse();
        Run(stage, camera, source);
        await Assert.That(stage.HasPlaced(source, 3)).IsFalse();

        source.Set(a, c with { Text = "SART" });
        Run(stage, camera, source);

        await Assert.That(stage.SawNewKey).IsTrue();
        // At the estimate, not the 80 px it was, and on the second row,
        // not on the third where it was before.
        await Assert.That(Label(stage, 3).Width).IsEqualTo(4 * 9 + 8f);
        await Assert.That(Box(camera, Label(stage, 3)).Top).IsEqualTo(300 + H + Gap).Within(1e-4);
    }

    [Test]
    public async Task AMovedLabel_LeavesItsOldPlaceToASymbolThatComesThere()
    {
        var camera = Camera();
        var a = At(camera, 1, LabelPriority.Danger, 400, 300);
        var b = At(camera, 2, LabelPriority.Danger, 400, 300);
        var source = new FakeLabelSource(a, b);
        var stage = Stage(camera, source);

        source.Set(a, b, SymbolAt(camera, 3, 440, 325, 10));
        Run(stage, camera, source);

        await Assert.That(Box(camera, Label(stage, 2)).Top).IsEqualTo(330 + Gap).Within(1e-4);
    }

    [Test]
    public async Task ALabelThatNeverMoved_IsSearchedFromWhereItNowAsks()
    {
        var camera = Camera();
        var source = new FakeLabelSource(At(camera, 2, LabelPriority.Danger, 400, 300));
        var stage = Stage(camera, source);

        // It now asks for a place 200 px right, where a symbol is.
        source.Set(SymbolAt(camera, 1, 640, 307, 20), At(camera, 2, LabelPriority.Danger, 400, 300, dx: 200));
        Run(stage, camera, source);

        await Assert.That(Corner(camera, stage, 2)).IsEqualTo((600, 317 + Gap));
    }

    // As many labels as are searched for in a run, each sticking out at the
    // left edge, where its search is over at once.
    private static IEnumerable<LabelCandidate> Searched(MapCamera camera) =>
        Enumerable.Range(0, DangerLabels.MaxSearchesPerRun)
            .Select(i => At(camera, 1000 + i, LabelPriority.Danger, -10, 15 * i));

    [Test]
    public async Task PastTheSearches_ALabelStillLeavesSymbolsButNotLabels_AndKeepsNoPlaceFromThat()
    {
        var camera = Camera();
        var target = At(camera, 2, LabelPriority.Danger, 600, 300);
        var onALabel = At(camera, 3, LabelPriority.Danger, 900, 300);
        var source = new FakeLabelSource([.. Searched(camera), SymbolAt(camera, 1, 640, 307, 20), target,
            At(camera, 4, LabelPriority.Danger, 900, 300), onALabel]);
        var stage = Stage(camera, source);
        await Assert.That(Corner(camera, stage, 2)).IsEqualTo((600, 317 + Gap));
        await Assert.That(Corner(camera, stage, 3)).IsEqualTo((900, 300));

        // With searches to spare it starts afresh, below what is there now.
        source.Set(SymbolAt(camera, 5, 640, 300, 10), target);
        Run(stage, camera, source);

        await Assert.That(Corner(camera, stage, 2)).IsEqualTo((600, 305 + Gap));
    }

    // Forty labels on a column of symbols: each sweeps the whole of it.
    private static IEnumerable<LabelCandidate> Sweeps(MapCamera camera) =>
        Enumerable.Range(0, 180).Select(i => SymbolAt(camera, 2000 + i, 100, 5 * i + 2, 4))
            // Each from a place of its own, so none is known to be full.
            .Concat(Enumerable.Range(0, 40).Select(i => At(camera, 3000 + i, LabelPriority.Danger, 60 - 0.5 * i, 500)));

    [Test]
    public async Task OnceTheSweepingIsUsedUp_ALabelLeavesOnlyDistressSymbols()
    {
        var camera = Camera();
        var stage = Stage(camera, new FakeLabelSource([.. Sweeps(camera),
            SymbolAt(camera, 1, 640, 307, 20), At(camera, 2, LabelPriority.Danger, 600, 300),
            SymbolAt(camera, 3, 940, 307, 20, LabelPriority.Distress), At(camera, 4, LabelPriority.Danger, 900, 300)]));

        await Assert.That(Corner(camera, stage, 2)).IsEqualTo((600, 300));
        await Assert.That(Corner(camera, stage, 4)).IsEqualTo((900, 317 + Gap));
    }

    [Test]
    public async Task TargetsOnOneSpot_AreSweptAsOneSymbol()
    {
        var camera = Camera();
        var stage = Stage(camera, new FakeLabelSource([
            .. Enumerable.Range(0, 300).Select(i => SymbolAt(camera, 2000 + i, 100, 500, 20)),
            .. Enumerable.Range(0, 30).Select(i => At(camera, 3000 + i, LabelPriority.Danger, 60, 495)),
            SymbolAt(camera, 1, 640, 307, 20), At(camera, 2, LabelPriority.Danger, 600, 300)]));

        await Assert.That(Corner(camera, stage, 2)).IsEqualTo((600, 317 + Gap));
    }

    [Test]
    public async Task ALabelOverAnother_IsNoObstacleForTheLabelsAfterIt()
    {
        // As in Columns_AreCapped: the 15th, 400 px wide, stays over the
        // first and reaches past the last column.
        var camera = Camera(height: 40);
        int fit = 2 * (1 + 2 * DangerLabels.MaxSideColumns);
        var labels = Enumerable.Range(0, fit).Select(i => At(camera, i, LabelPriority.Danger, 643, 2))
            .Append(At(camera, 100, LabelPriority.Danger, 643, 2, w: 400))
            .Append(At(camera, 101, LabelPriority.Danger, 990, 2));

        var stage = Stage(camera, new FakeLabelSource([.. labels]));

        await Assert.That(Label(stage, 101).HasLeader).IsFalse();
    }

    [Test]
    [Arguments(0, 50, -200, 0)]
    [Arguments(200, 50, 100, 0)]
    [Arguments(100, 0, 0, -100)]
    [Arguments(100, 100, 0, 100)]
    public async Task AnAnchorOnTheEdgeOfTheScreen_CountsTheLabel(double x, double y, float dx, float dy)
    {
        var camera = Camera(width: 200, height: 100);
        var anchor = camera.ScreenToWorld(new ScreenPoint(x, y));
        await Assert.That(camera.WorldToScreen(anchor)).IsEqualTo(new ScreenPoint(x, y));

        var stage = Stage(camera, new FakeLabelSource(Mid(camera, 1, dx, dy) with { Anchor = anchor }));

        await Assert.That(stage.OffscreenCount).IsEqualTo(0);
    }

    [Test]
    public async Task AColumnBesideThatEndsAtTheScreenEdge_IsUsed()
    {
        // One row, in columns of 42 px: flush with the right edge, then,
        // with that side taken, flush with the left one.
        var camera = Camera(width: 200, height: 16);
        var right = Stage(camera, new FakeLabelSource(Mid(camera, 1, 18, -7, 40), Mid(camera, 2, 18, -7, 40)));
        await Assert.That(Corner(camera, right, 2)).IsEqualTo((160, 1));

        var left = Stage(camera, new FakeLabelSource(
            Mid(camera, 1, -58, -7, 40), Mid(camera, 2, -58, -7, 40), Mid(camera, 3, -58, -7, 40)));
        await Assert.That(Corner(camera, left, 3)).IsEqualTo((0, 1));
    }

    [Test]
    public async Task APlaceThatJustFits_IsTaken()
    {
        var camera = Camera();
        var between = Stage(camera, new FakeLabelSource(
            Mid(camera, 1), Mid(camera, 2, dy: 2 * (H + (float)Gap)), Mid(camera, 3)));
        await Assert.That(Label(between, 3).OffsetY).IsEqualTo(H + (float)Gap);

        // Sticking out at the left edge, with a label touching it below.
        var atStart = Stage(camera, new FakeLabelSource(
            Mid(camera, 1, dx: -683, dy: H + (float)Gap), Mid(camera, 2, dx: -700)));
        await Assert.That(Label(atStart, 2).OffsetY).IsEqualTo(0f);
    }

    [Test]
    public async Task ASearchDown_ReachesAsFarAsMaxShift()
    {
        // A symbol whose lower edge is just MaxShiftPx below the label.
        var camera = Camera();
        var stage = Stage(camera, new FakeLabelSource(
            SymbolAt(camera, 1, 683, 512, 2 * ((float)DangerLabels.MaxShiftPx - (float)Gap)), Mid(camera, 2)));

        await Assert.That(Label(stage, 2).OffsetY).IsEqualTo((float)DangerLabels.MaxShiftPx);
    }

    [Test]
    public async Task AtTheBottomEdge_TheSearchUpGoesOnUntilItFindsRoom()
    {
        var camera = Camera();
        var stage = Stage(camera, new FakeLabelSource(
            SymbolAt(camera, 1, 440, ViewportHeight - 7, 100), At(camera, 2, LabelPriority.Danger, 400, ViewportHeight - H)));

        await Assert.That(Corner(camera, stage, 2)).IsEqualTo((400, ViewportHeight - 57 - Gap - H));
    }

    [Test]
    public async Task MoreFullColumnsThanAreRemembered_CostOnlyTheSearch()
    {
        var camera = Camera(width: 100, height: 40);
        var stage = Stage(camera, new FakeLabelSource([SymbolAt(camera, 1, 50, 20, 400),
            .. Enumerable.Range(0, 40).Select(i => At(camera, 2 + i, LabelPriority.Danger, i * 0.25, 2))]));

        await Assert.That(stage.Placed.ToArray().Count(p => !p.HasLeader)).IsEqualTo(40);
    }

    [Test]
    public async Task AColumnFullForAWideLabel_IsStillSearchedForANarrowOne()
    {
        // The symbol fills the right half: no room for 90 px, room for 40.
        var camera = Camera(width: 100, height: 60);
        var stage = Stage(camera, new FakeLabelSource(SymbolAt(camera, 1, 150, 30, 200),
            At(camera, 2, LabelPriority.Danger, 2, 2, w: 40), At(camera, 3, LabelPriority.Danger, 2, 2, w: 90),
            At(camera, 4, LabelPriority.Danger, 2, 2, w: 40)));

        await Assert.That(Corner(camera, stage, 4)).IsEqualTo((2, 2 + H + Gap));
    }

    // ---- Unmeasured ----

    [Test]
    public async Task Unmeasured_NeverSeenBefore_IsPlacedAtTheEstimate_Pending()
    {
        // "MAN OVERBOARD" (13 characters) with 9 px advances and 4 x 2 px
        // padding: 125 x 18, flagged pending and counted.
        var camera = Camera();
        var (placer, _) = Single(camera, At(camera, 1, LabelPriority.Danger, 400, 300) with { Text = "MAN OVERBOARD" });
        placer.Tick(0);
        var p = placer.Placed[0];
        await Assert.That(p.IsPending).IsTrue();
        await Assert.That(p.Width).IsEqualTo(13 * 9 + 8f);
        await Assert.That(p.Height).IsEqualTo(14 + 4f);
        await Assert.That(placer.UnmeasuredDanger).IsEqualTo(1);
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(0);
    }

    [Test]
    public async Task Unmeasured_ProtectsItsSymbol()
    {
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 400, 300, symbol: 30) with { Text = "SART" },
            At(camera, 2, LabelPriority.Poi, 380, 296, w: 30));
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        await Assert.That(placer.DroppedCount).IsEqualTo(1);
    }

    [Test]
    public async Task ChipFiguresTick_TheNewTextKeepsTheLastSize_NoBlink()
    {
        // A CPA alarm chip whose figures change every update: the new string
        // is not in the atlas until the next build, so the chip keeps the
        // size it had, flagged pending, and never leaves the chart.
        var camera = Camera();
        var anchor = camera.ScreenToWorld(new ScreenPoint(600, 400));
        LabelCandidate Chip(string text) => new(7, anchor, 0, 0, LabelAlign.Center, LabelPriority.Danger, LabelLook.CpaDanger, text, 0);
        var (placer, source) = Single(camera, Chip(FakeLabelMetrics.Text(7, 120, 28)));
        placer.Tick(0);
        foreach (string figures in new[] { "Freya\n0.11nm  T -8′", "Freya\n0.10nm  T -8′", "Freya\n0.10nm  T -7′" })
        {
            source.Set(Chip(figures));
            placer.Tick(0);
            var p = Label(placer, 7);
            await Assert.That(p.IsPending).IsTrue();
            await Assert.That(p.Width).IsEqualTo(120f);
            await Assert.That(p.Height).IsEqualTo(28f);
        }
        source.Set(Chip(FakeLabelMetrics.Text(7, 124, 28)));
        placer.Tick(0);
        await Assert.That(Label(placer, 7).IsPending).IsFalse();
        await Assert.That(Label(placer, 7).Width).IsEqualTo(124f);
    }

    [Test]
    public async Task AtlasRebuild_EveryLabelKeepsItsSize_NothingBlinksOut()
    {
        // While the atlas rebuilds (a new pixel ratio, a context restore)
        // nothing measures for a frame: every Danger label stays at its last
        // size, and so does every lower label the last pass showed, all
        // flagged pending until the atlas is back.
        var camera = Camera();
        var metrics = new SwitchableMetrics();
        var placer = new LabelPlacer(camera, metrics, budgetMs: Unbounded, minPassInterval: TimeSpan.Zero);
        placer.AddSource(new FakeLabelSource(
            At(camera, 1, LabelPriority.Danger, 400, 300, w: 90),
            At(camera, 2, LabelPriority.Danger, 400, 500, w: 70),
            At(camera, 3, LabelPriority.Poi, 900, 300)));
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(3);
        metrics.Available = false;
        metrics.MetricsVersion++;
        placer.Tick(0);
        await Assert.That(Keys(placer).Order().ToArray()).IsEquivalentTo([1, 2, 3]);
        await Assert.That(placer.Placed.ToArray().All(p => p.IsPending)).IsTrue();
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(0);
        await Assert.That(Label(placer, 1).Width).IsEqualTo(90f);
        await Assert.That(Label(placer, 2).Width).IsEqualTo(70f);
        await Assert.That(placer.UnmeasuredDanger).IsEqualTo(2);
        metrics.Available = true;
        metrics.MetricsVersion++;
        placer.Tick(0);
        await Assert.That(placer.Placed.Length).IsEqualTo(3);
        await Assert.That(placer.Placed.ToArray().Any(p => p.IsPending)).IsFalse();
        await Assert.That(placer.UnmeasuredDanger).IsEqualTo(0);
    }

    private sealed class SwitchableMetrics : ILabelMetrics
    {
        private readonly FakeLabelMetrics _inner = new();

        public bool Available { get; set; } = true;

        public long MetricsVersion { get; set; } = 1;

        public LabelLookMetrics LookMetrics(LabelLook look) => FakeLabelMetrics.Look;

        public bool TryMeasure(string text, LabelLook look, out float widthPx, out float heightPx)
        {
            widthPx = heightPx = 0;
            return Available && _inner.TryMeasure(text, look, out widthPx, out heightPx);
        }
    }

    // ---- Every frame ----

    [Test]
    public async Task ZoomWithoutSettle_DangerLabelsArePlacedForEachFrame()
    {
        // Two alarm targets 10 px apart collide at this zoom (the second is
        // moved, with a leader); one zoom level in they are 20 px apart and
        // no longer collide, in the very frame of the zoom.
        var camera = Camera();
        var (placer, _) = Single(camera,
            At(camera, 1, LabelPriority.Danger, 600, 500, w: 40),
            At(camera, 2, LabelPriority.Danger, 600, 510, w: 40));
        placer.Tick(0);
        await Assert.That(Label(placer, 2).HasLeader).IsTrue();
        camera.ZoomAround(new ScreenPoint(600, 500), camera.Zoom + 1);
        await Assert.That(placer.Tick(0)).IsTrue();
        await Assert.That(Label(placer, 2).HasLeader).IsFalse();
    }

    [Test]
    public async Task ScrollsInDuringAPan_LabelledInTheFrameItArrives()
    {
        // A target in CPA alarm 200 px past the right edge; the chart pans
        // 5 px a frame towards it, with no settle, for 60 frames. Its label
        // shows in exactly the frames in which its label, symbol or anchor
        // is on screen.
        var camera = Camera();
        var c = new LabelCandidate(1, camera.ScreenToWorld(new ScreenPoint(ViewportWidth + 200, 500)), 18, 0, LabelAlign.Right,
            LabelPriority.Danger, LabelLook.Name, FakeLabelMetrics.Text(1, 80, 14), 28);
        var placer = Placer(camera, Stepping(1), minPassInterval: LabelPlacer.DefaultMinPassInterval);
        placer.AddSource(new FakeLabelSource(c));
        placer.Tick(0);
        int firstShown = -1;
        for (int frame = 1; frame <= 60; frame++)
        {
            camera.PanByScreen(-5, 0);
            placer.Tick(0);
            double x = camera.WorldToScreen(c.Anchor).X;
            bool onScreen = x - 14 < ViewportWidth;
            bool shown = placer.Placed.Length == 1;
            await Assert.That(shown).IsEqualTo(onScreen).Because($"frame {frame}, anchor at {x}");
            if (shown && firstShown < 0) firstShown = frame;
        }
        await Assert.That(firstShown).IsEqualTo(38);
    }

    [Test]
    public async Task ANameRaisedToDanger_IsShownOnce_BeforeTheNextPass()
    {
        // The lower pass has published the name; the raise comes within the
        // pass interval, so that pass's result is still what is composed.
        var camera = Camera();
        var name = At(camera, 1, LabelPriority.NamedVessel, 600, 500, w: 40, symbol: 28);
        var source = new FakeLabelSource(name);
        var placer = Placer(camera, Stepping(0), minPassInterval: LabelPlacer.DefaultMinPassInterval);
        placer.AddSource(source);
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);

        source.Set(name with { Priority = LabelPriority.Danger });
        placer.Tick(0);
        await Assert.That(Keys(placer)).IsEquivalentTo([1]);
        await Assert.That(Label(placer, 1).Priority).IsEqualTo(LabelPriority.Danger);
    }

    private static SteppingTimeProvider Stepping(double ms) => new(TimeSpan.FromMilliseconds(ms));

    // ---- A new MOB ----

    [Test]
    public async Task NewMob_IsLabelledInTheFrameItAppears_EvenMidPass()
    {
        // 400 POI labels take a 13-frame pass. A MOB raised mid-pass is
        // labelled in that very frame, and the pass starts over once to flow
        // around it.
        var camera = Camera();
        var mob = new FakeLabelSource();
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(mob);
        placer.AddSource(new FakeLabelSource(Enumerable.Range(0, 400)
            .Select(i => At(camera, i, LabelPriority.Poi, 20 + (i / 40) * 130, 20 + (i % 40) * 24)).ToArray()));
        RunToCompletion(placer);
        camera.PanByScreen(1, 0);
        await Assert.That(placer.Tick(0)).IsFalse();
        await Assert.That(placer.DeferredCount).IsEqualTo(400 - 32);
        placer.Tick(0);
        mob.Set(At(camera, 9999, LabelPriority.Danger, 700, 500));
        placer.Tick(0);
        await Assert.That(Keys(placer)).Contains(9999);
        // Thrown away and restarted: 400 minus one slice left again.
        await Assert.That(placer.DeferredCount).IsEqualTo(400 - 32);
    }

    [Test]
    public async Task NewDangerKeys_DiscardTheRunningPass_AtMostOncePerPublishedPass()
    {
        // A second new MOB during the restarted pass is labelled at once
        // too, but does not throw that pass away: it completes and publishes.
        var camera = Camera();
        var mob = new FakeLabelSource();
        var placer = Placer(camera, Stepping(1));
        placer.AddSource(mob);
        placer.AddSource(new FakeLabelSource(Grid(camera, 400, LabelPriority.Poi)));
        placer.Tick(0);
        mob.Set(At(camera, 9001, LabelPriority.Danger, 700, 500));
        placer.Tick(0);
        await Assert.That(placer.DeferredCount).IsEqualTo(400 - 32);
        placer.Tick(0);
        mob.Set(At(camera, 9001, LabelPriority.Danger, 700, 500), At(camera, 9002, LabelPriority.Danger, 700, 600));
        placer.Tick(0);
        await Assert.That(Keys(placer)).Contains(9002);
        await Assert.That(placer.DeferredCount).IsEqualTo(400 - 3 * 32);
        long passes = placer.PassesCompleted;
        int frames = 0;
        while (placer.PassesCompleted == passes && frames++ < 100) placer.Tick(0);
        await Assert.That(frames).IsEqualTo(10);
    }
}

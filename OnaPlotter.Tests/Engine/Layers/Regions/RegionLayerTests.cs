using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine.Layers.Regions;

/// <summary>
/// <see cref="RegionLayer"/>: what a region draws and where a tap finds it,
/// what the page's re-pushes cost, and what bad or tangled rings do.
/// </summary>
public class RegionLayerTests
{
    private static readonly (double X, double Y)[] L =
        [(200, 200), (500, 200), (500, 300), (300, 300), (300, 500), (200, 500)];

    // --- What is drawn -------------------------------------------------------------------------

    [Test]
    public async Task A_Region_Fills_And_Outlines_Its_Ring_Under_The_Tracks()
    {
        var rig = new AnnotationRig();
        rig.Add("r1", rig.Ring(L));
        rig.Bridge.Settle();

        var (fill, edge) = rig.Regions.Batches("r1");
        // Inside the L once, outside it (its notch included) not at all.
        await Assert.That(rig.Cover(fill, 251, 402)).IsEqualTo(1);
        await Assert.That(rig.Cover(fill, 403, 251)).IsEqualTo(1);
        await Assert.That(rig.Cover(fill, 402, 403)).IsEqualTo(0);
        await Assert.That(rig.Cover(fill, 150, 250)).IsEqualTo(0);
        var corners = rig.Corners(edge);
        await Assert.That(corners.Length).IsEqualTo(L.Length);
        for (int i = 0; i < L.Length; i++)
        {
            await Assert.That(corners[i].X).IsEqualTo(L[i].X).Within(0.01);
            await Assert.That(corners[i].Y).IsEqualTo(L[i].Y).Within(0.01);
        }

        await Assert.That(rig.FillColor("r1")).IsEqualTo(AnnotationRig.RegionColor.WithOpacity(RegionLayer.FillOpacity));
        await Assert.That(rig.EdgeColor("r1")).IsEqualTo(AnnotationRig.RegionColor.WithOpacity(RegionLayer.EdgeOpacity));
        await Assert.That(rig.Records(edge)[LineRecord.Width]).IsEqualTo(RegionLayer.WidthPx);
        await Assert.That(rig.Has(rig.Regions.Glyphs)).IsFalse();

        var batches = rig.Bridge.Batches;
        await Assert.That(batches[fill.Value].Slot).IsEqualTo(SceneSlot.Regions);
        await Assert.That(batches[edge.Value].Slot).IsEqualTo(SceneSlot.Regions);
        await Assert.That(Array.IndexOf(rig.Bridge.DrawOrder, fill.Value)).IsLessThan(Array.IndexOf(rig.Bridge.DrawOrder, edge.Value));
    }

    [Test]
    public async Task A_Hazard_Is_Red_With_A_Danger_Ink_Edge_And_A_Warning_Glyph_At_Its_Centroid_Over_The_Marks()
    {
        var rig = new AnnotationRig();
        rig.Add("h", rig.Box(300, 200, 200, 100), hazard: true);
        rig.Bridge.Settle();

        await Assert.That(rig.FillColor("h")).IsEqualTo(RegionLayer.HazardColor.WithOpacity(RegionLayer.HazardFillOpacity));
        await Assert.That(rig.EdgeColor("h")).IsEqualTo(AnnotationRig.DangerInk.WithOpacity(RegionLayer.EdgeOpacity));
        await Assert.That(rig.Records(rig.Regions.Batches("h").Edge)[LineRecord.Width]).IsEqualTo(RegionLayer.HazardWidthPx);
        var glyph = rig.QuadPoints(rig.Regions.Glyphs).Single();
        await Assert.That(glyph.X).IsEqualTo(400).Within(0.1);
        await Assert.That(glyph.Y).IsEqualTo(250).Within(0.1);
        await Assert.That(rig.Sprite(rig.Regions.Glyphs).Shape).IsEqualTo(SpriteShape.RegionHazard);
        await Assert.That(rig.Bridge.Batches[rig.Regions.Glyphs.Value].Slot).IsEqualTo(SceneSlot.Icons);
    }

    [Test]
    public async Task A_Circles_Glyph_Popup_And_Focus_Are_At_Its_Own_Centre()
    {
        var rig = new AnnotationRig();
        var c = rig.At(420, 260);
        rig.Regions.Add(new RegionSpec("c", [rig.Box(300, 200, 200, 100)], 500, "C", IsHazard: true,
            CenterLat: c[0], CenterLon: c[1], RadiusMeters: 120, CreatedAtIso: "2026-01-01T00:00:00Z"));
        rig.Bridge.Settle();

        var glyph = rig.QuadPoints(rig.Regions.Glyphs).Single();
        await Assert.That(glyph.X).IsEqualTo(420).Within(0.1);
        await Assert.That(glyph.Y).IsEqualTo(260).Within(0.1);
        await Assert.That(rig.Regions.TryGetFocus("c", out long key, out var min, out var max, out var focus)).IsTrue();
        var at = rig.Host.Camera.WorldToScreen(focus);
        await Assert.That(at.X).IsEqualTo(420).Within(1e-3);
        await Assert.That(rig.Host.Camera.WorldToScreen(min).X).IsEqualTo(300).Within(1e-3);
        await Assert.That(rig.Host.Camera.WorldToScreen(max).Y).IsEqualTo(300).Within(1e-3);
        await Assert.That(rig.Regions.TryGetShown(key, out var popup)).IsTrue();
        await Assert.That((popup.CenterLat, popup.CenterLon, popup.RadiusMeters)).IsEqualTo((c[0], c[1], 120d));
        await Assert.That((popup.VertexCount, popup.AreaSqM, popup.CreatedAtIso)).IsEqualTo((4, 500d, "2026-01-01T00:00:00Z"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_Popup_Counts_A_Rings_Corners_Without_The_Closing_Point(bool closed)
    {
        var rig = new AnnotationRig();
        var triangle = rig.Ring((200, 200), (400, 200), (300, 350));
        double[][] ring = closed ? [.. triangle, triangle[0]] : triangle;
        rig.Add("r", ring);
        rig.Bridge.Settle();
        rig.Regions.TryGetFocus("r", out long key, out _, out _, out _);
        rig.Regions.TryGetShown(key, out var popup);

        rig.Regions.Remove("r");
        rig.Add("r", ring);
        rig.Regions.TryGetShown(key, out var again);

        await Assert.That(popup.VertexCount).IsEqualTo(3);
        await Assert.That(ReferenceEquals(again, popup)).IsTrue();
    }

    [Test]
    public async Task Every_Ring_Of_A_Region_Is_Drawn_And_Taken_As_That_Region()
    {
        var rig = new AnnotationRig();
        rig.Regions.Add(new RegionSpec("m", [rig.Box(100, 100, 100, 100), rig.Box(600, 400, 100, 100)], 1));
        rig.Bridge.Settle();

        await Assert.That(rig.Cover(rig.Regions.Batches("m", 0).Fill, 151, 152)).IsEqualTo(1);
        await Assert.That(rig.Cover(rig.Regions.Batches("m", 1).Fill, 651, 452)).IsEqualTo(1);
        await Assert.That(rig.RegionAt(151, 152)).IsEqualTo("m");
        await Assert.That(rig.RegionAt(651, 452)).IsEqualTo("m");
        await Assert.That(rig.RegionAt(400, 300)).IsNull();
    }

    // --- Re-pushes -----------------------------------------------------------------------------

    [Test]
    public async Task A_Re_Push_And_A_Redraw_Of_Unchanged_Regions_Upload_Nothing_And_Keep_Their_Popups()
    {
        var rig = new AnnotationRig();
        var rings = new double[50][][][];
        for (int i = 0; i < rings.Length; i++)
        {
            rings[i] = [rig.Box(20 + i % 10 * 90, 20 + i / 10 * 120, 60, 60)];
            rig.Regions.Add(new RegionSpec("r" + i, rings[i], i, "T" + i, "D", i % 5 == 0));
        }
        rig.Bridge.Settle();
        var ids = Enumerable.Range(0, rings.Length).Select(i => "r" + i).ToArray();
        var titles = Enumerable.Range(0, rings.Length).Select(i => "T" + i).ToArray();
        await Assert.That(rig.Regions.TryGetFocus("r7", out long key, out _, out _, out _)).IsTrue();
        rig.Regions.TryGetShown(key, out var popup);

        void AddAll()
        {
            for (int i = 0; i < rings.Length; i++)
                rig.Regions.Add(new RegionSpec(ids[i], rings[i], i, titles[i], "D", i % 5 == 0));
        }

        // Every region shows already.
        rig.Bridge.ClearLog();
        AddAll();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        // The hide and show, and the redraw after an edit.
        rig.Regions.Clear();
        AddAll();
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Log.Where(l => l.StartsWith("upload") || l.StartsWith("remove") || l == "order")).IsEmpty();

        await Assert.That(rig.Regions.TryGetShown(key, out var now)).IsTrue();
        await Assert.That(ReferenceEquals(now, popup)).IsTrue();
    }

    [Test]
    public async Task A_Small_Pan_Uploads_Nothing()
    {
        var rig = new AnnotationRig();
        for (int i = 0; i < 20; i++) rig.Add("r" + i, rig.Box(20 + i * 40, 100, 30, 300), hazard: i % 2 == 0);
        rig.Bridge.Settle();
        rig.Bridge.ClearLog();
        rig.Pan(7, 7);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Log.Where(l => l.StartsWith("upload") || l.StartsWith("remove"))).IsEmpty();
        await Assert.That(rig.RegionAt(42, 200)).IsEqualTo("r0");
    }

    [Test]
    public async Task New_Text_Changes_The_Popup_In_Place_And_A_New_Kind_The_Colour()
    {
        var rig = new AnnotationRig();
        var ring = rig.Box(300, 200, 200, 100);
        rig.Add("r", ring, title: "Old");
        rig.Bridge.Settle();
        rig.Regions.TryGetFocus("r", out long key, out _, out _, out _);

        rig.Regions.Remove("r");
        rig.Add("r", ring, title: "New", hazard: true);
        rig.Bridge.Settle();

        await Assert.That(rig.Regions.TryGetShown(key, out var popup)).IsTrue();
        await Assert.That((popup.Title, popup.IsHazard)).IsEqualTo(("New", true));
        await Assert.That(rig.FillColor("r")).IsEqualTo(RegionLayer.HazardColor.WithOpacity(RegionLayer.HazardFillOpacity));
        await Assert.That(rig.QuadPoints(rig.Regions.Glyphs).Length).IsEqualTo(1);

        rig.Regions.Remove("r");
        rig.Add("r", ring, title: "New");
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Regions.Glyphs)).IsFalse();
        await Assert.That(rig.FillColor("r")).IsEqualTo(AnnotationRig.RegionColor.WithOpacity(RegionLayer.FillOpacity));
    }

    [Test]
    public async Task A_Changed_Shape_Is_A_New_Region_Drawn_In_Its_New_Place_Only()
    {
        var rig = new AnnotationRig();
        rig.Add("r", rig.Box(300, 200, 200, 100), hazard: true);
        rig.Bridge.Settle();
        var (oldFill, oldEdge) = rig.Regions.Batches("r");
        rig.Regions.TryGetFocus("r", out long oldKey, out _, out _, out _);

        rig.Regions.Remove("r");
        rig.Add("r", rig.Box(600, 400, 200, 100), hazard: true);
        rig.Bridge.Settle();

        await Assert.That(rig.Has(oldFill)).IsFalse();
        await Assert.That(rig.Has(oldEdge)).IsFalse();
        await Assert.That(rig.Regions.TryGetShown(oldKey, out _)).IsFalse();
        await Assert.That(rig.Cover(rig.Regions.Batches("r").Fill, 701, 452)).IsEqualTo(1);
        await Assert.That(rig.QuadPoints(rig.Regions.Glyphs).Single().X).IsEqualTo(700).Within(0.1);
        await Assert.That(rig.RegionAt(400, 250)).IsNull();
        await Assert.That(rig.Regions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Region_Added_Again_After_It_Left_Is_A_New_One()
    {
        var rig = new AnnotationRig();
        var ring = rig.Box(300, 200, 200, 100);
        rig.Add("r", ring);
        rig.Bridge.Settle();
        rig.Regions.TryGetFocus("r", out long key, out _, out _, out _);
        rig.Regions.Remove("r");
        rig.Bridge.Settle();
        rig.Add("r", ring);
        rig.Bridge.Settle();

        await Assert.That(rig.Regions.TryGetShown(key, out _)).IsFalse();
        await Assert.That(rig.RegionAt(400, 250)).IsEqualTo("r");
    }

    [Test]
    public async Task A_Region_Of_Several_Rings_Has_Its_Focus_On_The_First()
    {
        var rig = new AnnotationRig();
        rig.Regions.Add(new RegionSpec("m", [rig.Box(100, 100, 100, 100), rig.Box(600, 400, 100, 100)], 1, IsHazard: true));
        rig.Bridge.Settle();

        await Assert.That(rig.Regions.TryGetFocus("m", out _, out _, out var max, out var focus)).IsTrue();
        await Assert.That(rig.Host.Camera.WorldToScreen(max).X).IsEqualTo(200).Within(1e-3);
        await Assert.That(rig.Host.Camera.WorldToScreen(focus).X).IsEqualTo(150).Within(0.01);
        await Assert.That(rig.QuadPoints(rig.Regions.Glyphs).Single().X).IsEqualTo(150).Within(0.1);
    }

    [Test]
    public async Task A_Removed_Region_Leaves_The_Chart_And_Takes_No_Tap_At_Once()
    {
        var rig = new AnnotationRig();
        rig.Add("a", rig.Box(300, 200, 200, 100), hazard: true);
        rig.Add("b", rig.Box(600, 200, 200, 100));
        rig.Bridge.Settle();
        var (fill, edge) = rig.Regions.Batches("a");
        var hit = rig.Hit(400, 250);

        rig.Regions.Remove("a");
        await Assert.That(rig.RegionAt(400, 250)).IsNull();
        await Assert.That(rig.Regions.TryResolveHit(hit, out _)).IsFalse();
        await Assert.That(rig.Regions.TryGetFocus("a", out _, out _, out _, out _)).IsFalse();
        rig.Bridge.Settle();
        await Assert.That(rig.Has(fill) || rig.Has(edge) || rig.Has(rig.Regions.Glyphs)).IsFalse();
        await Assert.That(rig.RegionAt(700, 250)).IsEqualTo("b");

        rig.Regions.Clear();
        rig.Bridge.Settle();
        await Assert.That(rig.Regions.Count).IsEqualTo(0);
        await Assert.That(rig.RegionAt(700, 250)).IsNull();
        // Nothing left to do at rest.
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    // --- Hits ----------------------------------------------------------------------------------

    [Test]
    public async Task A_Tap_Finds_A_Region_Where_It_Is_Filled_The_Newest_On_Top_And_Not_In_Its_Notch()
    {
        var rig = new AnnotationRig();
        rig.Add("l", rig.Ring(L));
        rig.Add("over", rig.Box(220, 220, 60, 60));
        rig.Bridge.Settle();

        await Assert.That(rig.RegionAt(450, 250)).IsEqualTo("l");
        await Assert.That(rig.RegionAt(400, 400)).IsNull();
        await Assert.That(rig.RegionAt(250, 250)).IsEqualTo("over");
        // A region has no slack: a finger beside it misses.
        await Assert.That(rig.Hit(195, 250, PointerKind.Touch).IsHit).IsFalse();
    }

    [Test]
    public async Task A_Figure_Of_Eight_Is_Filled_And_Taken_By_The_Even_Odd_Rule()
    {
        var rig = new AnnotationRig();
        rig.Add("8", rig.Ring((300, 200), (500, 400), (500, 200), (300, 400)));
        rig.Bridge.Settle();
        var fill = rig.Regions.Batches("8").Fill;

        foreach (var (x, y, inside) in new[] { (320d, 293d, true), (480, 307, true), (400, 220, false), (400, 380, false) })
        {
            await Assert.That(rig.Cover(fill, x, y)).IsEqualTo(inside ? 1 : 0);
            await Assert.That(rig.RegionAt(x, y)).IsEqualTo(inside ? "8" : null);
        }
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task A_Tap_Finds_A_Tangled_Ring_Exactly_Where_It_Is_Filled()
    {
        var rig = new AnnotationRig();
        var rng = new Random(0xF111);
        rig.Add("t", rig.Ring([.. Enumerable.Range(0, 14).Select(_ => (200 + 600 * rng.NextDouble(), 100 + 500 * rng.NextDouble()))]));
        rig.Bridge.Settle();
        var fill = rig.Regions.Batches("t").Fill;

        int inside = 0;
        for (int i = 0; i < 400; i++)
        {
            double x = 200 + 600 * rng.NextDouble(), y = 100 + 500 * rng.NextDouble();
            int cover = rig.Cover(fill, x, y);
            inside += cover;
            await Assert.That(rig.RegionAt(x, y)).IsEqualTo(cover == 1 ? "t" : null).Because($"{x}, {y}");
        }
        await Assert.That(inside).IsBetween(50, 350);
    }

    // --- Bad data ------------------------------------------------------------------------------

    [Test]
    public async Task A_Ring_Of_No_Area_Is_Its_Edge_And_Can_Be_Tapped_On_It()
    {
        var rig = new AnnotationRig();
        rig.Add("line", rig.Ring((300, 300), (500, 300), (300, 300)));
        rig.Bridge.Settle();
        var (fill, edge) = rig.Regions.Batches("line");

        await Assert.That(rig.Has(fill)).IsFalse();
        await Assert.That(rig.Has(edge)).IsTrue();
        await Assert.That(rig.RegionAt(400, 301)).IsEqualTo("line");
        await Assert.That(rig.RegionAt(400, 330)).IsNull();
    }

    [Test]
    public async Task A_Bad_Ring_Is_Left_Out_And_Reported_And_A_Region_Without_A_Good_One_Is_Not_Drawn()
    {
        var rig = new AnnotationRig();
        var bad = rig.Box(300, 200, 200, 100);
        bad[2] = [double.NaN, 10];
        rig.Regions.Add(new RegionSpec("half", [bad, rig.Box(600, 200, 100, 100)], 1));
        rig.Regions.Add(new RegionSpec("none", [bad], 1, IsHazard: true));
        rig.Regions.Add(new RegionSpec("empty", [], 1, IsHazard: true));
        rig.Bridge.Settle();

        await Assert.That(rig.RegionAt(650, 250)).IsEqualTo("half");
        await Assert.That(rig.RegionAt(400, 250)).IsNull();
        await Assert.That(rig.Regions.Count).IsEqualTo(1);
        await Assert.That(rig.Has(rig.Regions.Glyphs)).IsFalse();
        await Assert.That(rig.Warnings.Length).IsEqualTo(3);
        await Assert.That(rig.Warnings[0]).Contains("half").And.Contains("1 of 2");
        await Assert.That(rig.Warnings[2]).Contains("empty").And.Contains("no outline");
        // The helm hears of it where the region is read (RegionFlawNotices).
        await Assert.That(rig.Notices).IsEmpty();

        // The page's next redraws say nothing new, until it was good again.
        rig.Regions.Add(new RegionSpec("none", [bad], 1, IsHazard: true));
        await Assert.That(rig.Warnings.Length).IsEqualTo(3);
        rig.Add("none", rig.Box(600, 400, 100, 100));
        rig.Regions.Remove("none");
        rig.Bridge.Settle();
        rig.Regions.Add(new RegionSpec("none", [bad], 1, IsHazard: true));
        await Assert.That(rig.Warnings.Length).IsEqualTo(4);
    }

    [Test]
    public async Task The_Helm_Hears_Once_Of_A_Hazard_Too_Tangled_To_Fill()
    {
        var rig = new AnnotationRig();
        var rng = new Random(0xF111);
        var tangled = rig.Ring([.. Enumerable.Range(0, 400).Select(_ => (200 + 600 * rng.NextDouble(), 100 + 500 * rng.NextDouble()))]);
        rig.Add("c", tangled);
        rig.Bridge.Settle();
        await Assert.That(rig.Notices).IsEmpty();
        // Logged before it was a hazard.
        rig.Regions.Remove("c");
        rig.Add("c", tangled, hazard: true);
        rig.Bridge.Settle();
        await Assert.That(rig.Notices.Single()).Contains("is not filled");

        // Drawn anew after a frame without it, it is told once all the same.
        rig.Add("d", tangled);
        rig.Bridge.Settle();
        for (int i = 0; i < 2; i++)
        {
            rig.Regions.Clear();
            rig.Bridge.Settle();
            rig.Add("c", tangled, hazard: true);
            rig.Add("d", tangled, hazard: true, title: "Wreck");
            rig.Add("e", tangled, hazard: true, title: null);
            rig.Bridge.Settle();
        }
        await Assert.That(rig.Notices).Count().IsEqualTo(3);
        await Assert.That(rig.Notices[1]).Contains("The hazard area Wreck is not filled");
        await Assert.That(rig.Notices[2]).Contains("The hazard area e is not filled");
    }

    [Test]
    public async Task A_Ring_Too_Tangled_To_Fill_Keeps_Its_Edge_Takes_The_Tap_On_It_And_Is_Reported()
    {
        var rig = new AnnotationRig();
        var rng = new Random(0xF111);
        rig.Add("s", rig.Ring([.. Enumerable.Range(0, 400).Select(_ => (200 + 600 * rng.NextDouble(), 100 + 500 * rng.NextDouble()))]));
        rig.Bridge.Settle();
        var (fill, edge) = rig.Regions.Batches("s");

        await Assert.That(rig.Has(fill)).IsFalse();
        var corner = rig.Corners(edge)[7];
        await Assert.That(rig.RegionAt(corner.X, corner.Y)).IsEqualTo("s");
        await Assert.That(rig.Warnings.Single()).Contains("region s").And.Contains("tangled");

        // Said once, however often the page draws it anew.
        rig.Regions.Clear();
        rig.Bridge.Settle();
        rig.Add("s", rig.Ring([.. Enumerable.Range(0, 400).Select(_ => (200 + 600 * rng.NextDouble(), 100 + 500 * rng.NextDouble()))]));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Regions.Batches("s").Fill)).IsFalse();
        await Assert.That(rig.Warnings.Length).IsEqualTo(1);

        // Until it could be filled in between.
        rig.Regions.Clear();
        rig.Add("s", rig.Box(300, 200, 200, 100));
        rig.Bridge.Settle();
        rig.Regions.Clear();
        rng = new Random(0xF111);
        await Assert.That(rig.Notices).IsEmpty();
        rig.Add("s", rig.Ring([.. Enumerable.Range(0, 400).Select(_ => (200 + 600 * rng.NextDouble(), 100 + 500 * rng.NextDouble()))]), hazard: true);
        rig.Bridge.Settle();
        await Assert.That(rig.Warnings.Length).IsEqualTo(2);
        await Assert.That(rig.Notices.Single()).Contains("hazard area Area is not filled");
    }

    [Test]
    public async Task Many_Intricate_Regions_Are_Filled_Over_Several_Frames()
    {
        var rig = new AnnotationRig();
        // Combs, whose teeth take the most work to fill.
        const int teeth = 1200, combs = 4;
        for (int c = 0; c < combs; c++)
        {
            var ring = new List<(double, double)> { (200, 100 + 150 * c), (800, 100 + 150 * c) };
            for (int i = teeth; i >= 0; i--) ring.Add((200 + 600.0 * i / teeth, 100 + 150 * c + (i % 2 == 0 ? 100 : 20)));
            rig.Add($"c{c}", rig.Ring([.. ring]));
        }
        int Filled() => Enumerable.Range(0, combs).Count(c => rig.Has(rig.Regions.Batches($"c{c}").Fill));

        rig.Bridge.Frame();
        await Assert.That(Filled()).IsBetween(1, combs - 1);
        rig.Bridge.Settle();
        await Assert.That(Filled()).IsEqualTo(combs);
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task A_Ring_That_Takes_More_Than_A_Frame_Is_Filled_Over_Several_And_Holds_Up_No_Drawn_One()
    {
        var rig = new AnnotationRig();
        rig.Add("box", rig.Box(300, 500, 200, 100));
        rig.Bridge.Settle();
        const int teeth = 2400;
        var comb = new List<(double, double)> { (200, 100), (800, 100) };
        for (int i = teeth; i >= 0; i--) comb.Add((200 + 600.0 * i / teeth, i % 2 == 0 ? 300 : 120));
        rig.Add("comb", rig.Ring([.. comb]));
        int frames = 0;
        while (!rig.Has(rig.Regions.Batches("comb").Fill) && frames < 100)
        {
            rig.Bridge.Frame();
            frames++;
            await Assert.That(rig.Has(rig.Regions.Batches("box").Fill)).IsTrue();
        }
        await Assert.That(frames).IsBetween(3, 20);
        await Assert.That(rig.Warnings).IsEmpty();

        // One taken off half cut leaves the chart to the next.
        rig.Regions.Remove("comb");
        rig.Bridge.Settle();
        rig.Add("half", rig.Ring([.. comb]));
        rig.Bridge.Frame();
        rig.Regions.Remove("half");
        rig.Add("after", rig.Box(300, 200, 200, 100));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Regions.Batches("after").Fill)).IsTrue();
    }

    // --- Off the view --------------------------------------------------------------------------

    [Test]
    public async Task A_Region_Well_Off_The_View_Is_No_Draw_Until_The_Camera_Comes_To_It()
    {
        var rig = new AnnotationRig();
        rig.Add("here", rig.Box(300, 200, 200, 100));
        rig.Add("there", rig.Box(3300, 200, 200, 100));
        rig.Bridge.Settle();
        var here = rig.Regions.Batches("here");
        var there = rig.Regions.Batches("there");
        await Assert.That(rig.Has(here.Fill) && rig.Has(here.Edge)).IsTrue();
        await Assert.That(rig.Has(there.Fill) || rig.Has(there.Edge)).IsFalse();

        // Drawn in the very frame that shows it.
        rig.Pan(-3000, 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Cover(there.Fill, 401, 252)).IsEqualTo(1);
        await Assert.That(rig.Has(there.Edge)).IsTrue();
        await Assert.That(rig.RegionAt(401, 252)).IsEqualTo("there");
        await Assert.That(rig.Has(here.Fill) || rig.Has(here.Edge)).IsFalse();

        // What changed meanwhile shows on the way back.
        rig.Bridge.Colors[RegionLayer.ColorToken] = new Rgba(90, 40, 20, 255).Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();
        rig.Pan(3000, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.EdgeColor("here")).IsEqualTo(new Rgba(90, 40, 20, 255).WithOpacity(RegionLayer.EdgeOpacity));
        await Assert.That(rig.RegionAt(401, 252)).IsEqualTo("here");
        await Assert.That(rig.Has(there.Fill)).IsFalse();
    }

    [Test]
    public async Task A_Region_Larger_Than_The_View_Is_Drawn_Everywhere_In_It()
    {
        var rig = new AnnotationRig();
        rig.Add("big", rig.Box(-20000, -20000, 41000, 40800));
        foreach (var (dx, dy) in new[] { (0, 0), (15000, 0), (0, 15000), (-30000, -30000) })
        {
            rig.Pan(dx, dy);
            rig.Bridge.Settle();
            foreach (var (x, y) in new[] { (512, 380), (3, 5), (1021, 760) })
            {
                await Assert.That(rig.RegionAt(x, y)).IsEqualTo("big");
                await Assert.That(rig.Cover(rig.Regions.Batches("big").Fill, x, y)).IsEqualTo(1);
            }
        }
    }

    // --- The world's copies --------------------------------------------------------------------

    [Test]
    public async Task A_Region_Across_The_Antimeridian_Is_One_Piece_On_Either_Side_Of_It()
    {
        var rig = new AnnotationRig(lat: 0, lon: 179.5, zoom: 7);
        rig.Regions.Add(new RegionSpec("am", [[[-1, 179], [-1, -179], [1, -179], [1, 179]]], 1, IsHazard: true));
        rig.Bridge.Settle();

        foreach (double lon in new[] { 179.5, -179.5, 179.5 })
        {
            rig.Jump(0, lon, 7);
            var corners = rig.Corners(rig.Regions.Batches("am").Edge);
            // Two degrees at zoom 7: 182 px wide.
            await Assert.That(corners.Max(c => c.X) - corners.Min(c => c.X)).IsEqualTo(256d * 128 * 2 / 360).Within(0.1);
            double middle = 512 + (lon > 0 ? 1 : -1) * 0.5 * 256 * 128 / 360;
            await Assert.That(rig.Cover(rig.Regions.Batches("am").Fill, middle + 3, 385)).IsEqualTo(1);
            await Assert.That(rig.RegionAt(middle + 3, 385)).IsEqualTo("am");
            await Assert.That(rig.QuadPoints(rig.Regions.Glyphs).Single().X).IsEqualTo(middle).Within(0.1);
        }
        await Assert.That(rig.Regions.TryGetFocus("am", out long key, out _, out _, out _)).IsTrue();
        rig.Regions.TryGetShown(key, out var popup);
        await Assert.That(Math.Abs(popup.CentroidLon!.Value)).IsEqualTo(180).Within(1e-6);
    }

    [Test]
    [Arguments(-170)]
    [Arguments(0)]
    [Arguments(170)]
    public async Task A_Region_Round_The_World_Is_Drawn_And_Taken_Wherever_The_Camera_Is(double lon)
    {
        var rig = new AnnotationRig(lat: 0, lon: lon, zoom: 5);
        rig.Regions.Add(new RegionSpec("belt", [[[-10, -180], [-10, 180], [10, 180], [10, -180]]], 1));
        rig.Bridge.Settle();

        // Its ends included, which are on screen near the antimeridian.
        foreach (double x in new[] { 3, 300, 512, 800, 1021 })
        {
            await Assert.That(rig.Cover(rig.Regions.Batches("belt").Fill, x, 390)).IsEqualTo(1);
            await Assert.That(rig.RegionAt(x, 390)).IsEqualTo("belt");
        }
    }

    [Test]
    public async Task A_Wide_Region_Is_Drawn_Where_Its_Next_Copy_Is_And_Its_Glyph_Beside_The_Camera()
    {
        // Everything but 20 degrees round the zero meridian: over it both
        // ends are on screen, each of another copy.
        var rig = new AnnotationRig(lat: 0, lon: 0, zoom: 5);
        rig.Regions.Add(new RegionSpec("wide", [[[-10, 10], [-10, 120], [-10, 240], [-10, 350], [10, 350], [10, 240], [10, 120], [10, 10]]],
            1, IsHazard: true));
        rig.Bridge.Settle();
        var fill = rig.Regions.Batches("wide").Fill;

        foreach (var (x, inside) in new[] { (100, true), (512, false), (900, true) })
        {
            await Assert.That(rig.Cover(fill, x, 390)).IsEqualTo(inside ? 1 : 0);
            await Assert.That(rig.RegionAt(x, 390)).IsEqualTo(inside ? "wide" : null);
        }
        foreach (double lon in new[] { 179, -179 })
        {
            rig.Jump(0, lon, 5);
            await Assert.That(rig.QuadPoints(rig.Regions.Glyphs).Single().X)
                .IsEqualTo(512 + Math.Sign(lon) * 256d * 32 / 360).Within(0.1);
        }
    }

    [Test]
    public async Task A_Point_Of_A_Wide_Region_Is_Drawn_Beside_The_Camera()
    {
        var rig = new AnnotationRig(lat: 0, lon: -179, zoom: 5);
        rig.Regions.Add(new RegionSpec("belt", [[[-10, -180], [-10, 180], [10, 180], [10, -180]]], 1));
        rig.Bridge.Settle();
        rig.Regions.TryGetFocus("belt", out long key, out _, out _, out _);

        var at = rig.Host.Camera.WorldToScreen(rig.Regions.Drawn(key, Projection.ToWorld(0, 179)));

        await Assert.That(at.X).IsEqualTo(512 - 2 * 256d * 32 / 360).Within(0.1);
    }

    [Test]
    public async Task A_Wide_Region_Whose_Middle_Is_Off_Screen_Is_Drawn_Where_Its_End_Reaches_Into_A_Turned_View()
    {
        // A third of the world wide, its middle about half a world away: the
        // copy with its middle nearer the centre is not on screen at all.
        var rig = new AnnotationRig();
        rig.Host.MoveCamera(static (cam, _) =>
        {
            cam.SetViewport(1366, 768, 1);
            cam.JumpTo(new WorldPoint(0.995, 0.295), 3.08, 45);
        }, 0);
        double[] At(double x, double y)
        {
            var (lat, lon) = Projection.ToLatLon(new WorldPoint(x, y));
            return [lat, lon];
        }
        rig.Add("wide", [At(0.313, 0.19), At(0.488, 0.19), At(0.663, 0.19), At(0.663, 0.21), At(0.488, 0.21), At(0.313, 0.21)]);
        rig.Bridge.Settle();

        var end = rig.Host.Camera.WorldToScreen(new WorldPoint(0.655, 0.2));
        await Assert.That(end.X).IsBetween(0, 1366);
        await Assert.That(end.Y).IsBetween(0, 768);
        await Assert.That(rig.Cover(rig.Regions.Batches("wide").Fill, end.X, end.Y)).IsEqualTo(1);
        await Assert.That(rig.RegionAt(end.X, end.Y)).IsEqualTo("wide");
    }

    // --- Theme and context ---------------------------------------------------------------------

    [Test]
    public async Task A_Theme_Change_Recolours_The_Regions_But_Not_A_Hazard()
    {
        var rig = new AnnotationRig();
        rig.Add("r", rig.Box(300, 200, 200, 100));
        rig.Add("h", rig.Box(600, 200, 200, 100), hazard: true);
        rig.Bridge.Settle();
        var night = new Rgba(90, 40, 20, 255);
        rig.Bridge.Colors[RegionLayer.ColorToken] = night.Packed;
        rig.Bridge.Colors[RegionLayer.TintToken] = night.Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();

        await Assert.That(rig.FillColor("r")).IsEqualTo(night.WithOpacity(RegionLayer.FillOpacity));
        await Assert.That(rig.EdgeColor("r")).IsEqualTo(night.WithOpacity(RegionLayer.EdgeOpacity));
        await Assert.That(rig.EdgeColor("h")).IsEqualTo(AnnotationRig.DangerInk.WithOpacity(RegionLayer.EdgeOpacity));
    }

    [Test]
    public async Task A_Theme_Change_Whose_Frame_Failed_Is_Taken_In_The_Next()
    {
        var rig = new AnnotationRig();
        rig.Add("r", rig.Box(300, 200, 200, 100));
        rig.Bridge.Settle();
        var night = new Rgba(90, 40, 20, 255);
        rig.Bridge.Colors[RegionLayer.ColorToken] = night.Packed;
        rig.Bridge.ThrowOnResolveColor = true;
        rig.Host.Theme.Refresh();
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnResolveColor = false;
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That(rig.EdgeColor("r")).IsEqualTo(night.WithOpacity(RegionLayer.EdgeOpacity));
    }

    [Test]
    public async Task What_A_Failed_Frame_Held_Is_Drawn_And_Taken_Off_In_The_Next()
    {
        var rig = new AnnotationRig(reducedMotion: true);
        async Task FailsOnceThenSettles(Action<bool> fail)
        {
            fail(true);
            await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
            fail(false);
            rig.Host.RequestFrame();
            rig.Bridge.Settle();
        }

        rig.Add("r", rig.Box(300, 200, 200, 100), hazard: true);
        rig.Layer.AddNoteMarker("n", AnnotationRig.Lat, AnnotationRig.Lon, "N", null, null);
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        await FailsOnceThenSettles(on => rig.Bridge.ThrowOnUpload = on);
        var (fill, edge) = rig.Regions.Batches("r");
        BatchHandle[] region = [fill, edge, rig.Regions.Glyphs, rig.Notes.Set.Batch];
        foreach (var batch in region) await Assert.That(rig.Has(batch)).IsTrue();
        await Assert.That(rig.Has(rig.Layer.SearchPin.Batch)).IsTrue();

        rig.Regions.Remove("r");
        rig.Layer.RemoveNoteMarker("n");
        await FailsOnceThenSettles(on => rig.Bridge.ThrowOnRemove = on);
        foreach (var batch in region) await Assert.That(rig.Has(batch)).IsFalse();
    }

    [Test]
    public async Task A_Restored_Context_Draws_Everything_Again()
    {
        var rig = new AnnotationRig(reducedMotion: true);
        rig.Add("a", rig.Box(300, 200, 200, 100), hazard: true);
        rig.Layer.AddNoteMarker("n", AnnotationRig.Lat, AnnotationRig.Lon, "N", null, null);
        rig.Layer.SetCirclePreview(AnnotationRig.Lat, AnnotationRig.Lon, 100);
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        rig.Bridge.Settle();
        rig.Bridge.LoseContext();
        rig.Add("b", rig.Box(600, 200, 200, 100));
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();

        foreach (var id in new[] { "a", "b" })
        {
            await Assert.That(rig.Bridge.Log).Contains("upload " + rig.Regions.Batches(id).Fill.Value);
            await Assert.That(rig.Bridge.Log).Contains("upload " + rig.Regions.Batches(id).Edge.Value);
        }
        foreach (var batch in new[]
        {
            rig.Regions.Glyphs, rig.Notes.Set.Batch, rig.Layer.Preview.Circle.Fill, rig.Layer.Preview.Circle.Edge,
            rig.Layer.SearchPin.Batch,
        })
        {
            await Assert.That(rig.Bridge.Log).Contains("upload " + batch.Value);
        }
    }

    [Test]
    public async Task Disposed_It_Takes_Everything_Off()
    {
        var rig = new AnnotationRig();
        rig.Add("a", rig.Box(300, 200, 200, 100), hazard: true);
        rig.Layer.AddNoteMarker("n", AnnotationRig.Lat, AnnotationRig.Lon, "N", null, null);
        rig.Layer.SetCirclePreview(AnnotationRig.Lat, AnnotationRig.Lon, 100);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Batches.Count).IsGreaterThan(4);

        rig.Layer.Dispose();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Batches.Values.Where(b => b.Slot is SceneSlot.Regions or SceneSlot.Icons)).IsEmpty();
        await Assert.That(rig.Hit(400, 250).IsHit).IsFalse();
    }
}

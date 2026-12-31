using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine.Layers.Marks;

/// <summary>
/// <see cref="MarkSet{T}"/> on its own, on looks the AtoN and POI readers
/// cannot vary one at a time: what of a mark's change is drawn anew, and what
/// a hidden or shrunk set keeps. The layers on it are
/// <see cref="AtonLayerTests"/> and <see cref="MarinePoiLayerTests"/>.
/// </summary>
public class MarkSetTests
{
    private sealed record Item(string Id, double Lat, double Lon, MarkLook Look);

    private sealed class Reader : IMarkReader<Item>
    {
        public bool TryRead(Item item, out string id, out double lat, out double lon, out MarkLook look)
        {
            (id, lat, lon, look) = item;
            return true;
        }
    }

    private static readonly MarkLook Buoy = new(SpriteShape.Circle, 20, false, "one", false);

    private sealed class Rig : ChartRig
    {
        public Rig(double zoom = 16, double lat = 0, double lon = 0)
        {
            var glyphs = new GlyphAtlas(Bridge, NullLogger<Rig>.Instance);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                NullLogger<Rig>.Instance, 0, 23, gridPhaseMs: 0, labelMetrics: glyphs);
            glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(lat, lon), zoom, 0);
            Set = new MarkSet<Item>(Host, glyphs, new Reader(), [Buoy.Sprite], 1, LabelPriority.Aton, visible: true);
            Bridge.Settle();
        }

        public override GlEngineHost Host { get; }
        public MarkSet<Item> Set { get; }

        public void Show(params Item[] items)
        {
            Set.Replace(items);
            Bridge.Settle();
        }

        public Item At(string id, double x, double y, MarkLook? look = null)
        {
            var (lat, lon) = Projection.ToLatLon(Camera.ScreenToWorld(new ScreenPoint(x, y)));
            return new Item(id, lat, lon, look ?? Buoy);
        }

        public ScreenPoint Drawn(int i) => QuadAt(Set.Batch, i);

        public bool Hits(double x, double y) => Host.HitTest(new ScreenPoint(x, y), PointerKind.Mouse).IsHit;

        public LabelCandidate[] Candidates => ((ILabelSource)Set).LabelCandidates.ToArray();
    }

    [Test]
    [Arguments(100.0, 0.0)]
    [Arguments(0.0, 100.0)]
    public async Task A_Mark_That_Moved_Along_One_Axis_Is_Drawn_There(double dx, double dy)
    {
        var rig = new Rig();
        var mark = rig.At("a", 300, 300);
        rig.Show(mark);
        var moved = rig.At("a", 300 + dx, 300 + dy);
        // One coordinate to the bit.
        rig.Show(dx == 0 ? moved with { Lon = mark.Lon } : moved with { Lat = mark.Lat });

        await ScreenAssert.IsAt(rig.Drawn(0), 300 + dx, 300 + dy);
    }

    [Test]
    public async Task A_Mark_Lifted_Anew_Is_Drawn_Anew()
    {
        var rig = new Rig();
        var mark = rig.At("a", 300, 300);
        rig.Show(mark);
        float before = rig.Quad(rig.Set.Batch)[QuadRecord.OffsetY];

        rig.Set.Replace([mark with { Look = Buoy with { LiftPx = 10 } }]);

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Settle();
        await Assert.That(rig.Quad(rig.Set.Batch)[QuadRecord.OffsetY]).IsEqualTo(before - 10);
    }

    [Test]
    public async Task A_New_Name_Danger_Or_Size_Is_Offered_To_The_Placer()
    {
        var rig = new Rig();
        var mark = rig.At("a", 300, 300);
        rig.Show(mark, rig.At("b", 600, 300));

        rig.Set.Replace([mark with { Look = Buoy with { Label = "two" } }, rig.At("b", 600, 300)]);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Settle();
        await Assert.That(rig.Candidates.Select(c => c.Text)).IsEquivalentTo(["two", "one"]);

        // A mark of a danger is offered first.
        rig.Show(mark with { Look = Buoy with { Label = "one" } }, rig.At("b", 600, 300, Buoy with { Label = "b", Danger = true }));
        await Assert.That(rig.Candidates[0].Text).IsEqualTo("b");

        rig.Show(mark with { Look = Buoy with { SizePx = 30 } }, rig.At("b", 600, 300, Buoy with { Label = "b", Danger = true }));
        await Assert.That(rig.Candidates[1].SymbolSizePx).IsEqualTo(30);

        // Nothing but the danger changes.
        rig.Show(rig.At("c", 300, 300), rig.At("d", 600, 300));
        var first = rig.Candidates[0].Anchor;
        rig.Show(rig.At("c", 300, 300), rig.At("d", 600, 300, Buoy with { Danger = true }));
        await Assert.That(rig.Candidates[0].Anchor).IsNotEqualTo(first);
    }

    [Test]
    public async Task Marks_That_Arrive_Later_Are_Drawn_Over_The_Ones_Before_In_Their_Order()
    {
        var rig = new Rig();
        var first = rig.At("a", 100, 300);
        rig.Show(first);

        rig.Show(first, rig.At("b", 300, 300), rig.At("c", 500, 300));

        await ScreenAssert.IsAt(rig.Drawn(0), 100, 300);
        await ScreenAssert.IsAt(rig.Drawn(1), 300, 300);
        await ScreenAssert.IsAt(rig.Drawn(2), 500, 300);
    }

    [Test]
    public async Task A_Smaller_Snapshot_Leaves_Only_Its_Own_Names()
    {
        var rig = new Rig();
        Item[] marks = [rig.At("a", 100, 300), rig.At("b", 300, 300), rig.At("c", 500, 300), rig.At("d", 700, 300)];
        rig.Show(marks);

        rig.Show(marks[..3]);

        await Assert.That(rig.Candidates.Length).IsEqualTo(3);
    }

    [Test]
    public async Task Hidden_Or_Just_Shown_Again_A_Mark_Is_Not_Hit_Before_It_Is_Drawn()
    {
        var rig = new Rig();
        rig.Show(rig.At("a", 300, 300));
        await Assert.That(rig.Hits(300, 300)).IsTrue();

        rig.Set.SetVisible(false);
        await Assert.That(rig.Hits(300, 300)).IsFalse();

        rig.Bridge.Settle();
        rig.Set.SetVisible(true);
        await Assert.That(rig.Hits(300, 300)).IsFalse();
    }

    [Test]
    public async Task A_Mark_Half_A_World_Away_Changes_Its_Copy_As_The_Chart_Pans()
    {
        // At zoom 1 the world is 512 px: the mark on the date line is in view
        // on either side of a centre at Greenwich.
        var rig = new Rig(zoom: 1, lon: -10);
        rig.Show(new Item("a", 0, 180, Buoy));
        double middle = rig.Camera.ViewportCenter.X;
        await Assert.That(rig.Drawn(0).X).IsLessThan(middle);

        rig.Pan(-30, 0);
        rig.Bridge.Settle();

        await Assert.That(rig.Drawn(0).X).IsGreaterThan(middle);
    }
}

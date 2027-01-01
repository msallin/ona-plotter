using OnaPlotter.Engine.Render;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>Where sprites go in the sprite atlas: their sizes
/// (<see cref="SpriteAtlas.SizePx"/>), the shelf packing
/// (<see cref="ShelfPacker"/>) and the rects the renderer is handed.</summary>
public class SpritePackingTests
{
    private static (ShelfPacker.Result Result, double[] Rects) Pack(int[] sizes, int maxWidth, int? maxHeight = null)
    {
        var rects = new double[sizes.Length * 2];
        var result = ShelfPacker.Pack(sizes, rects, maxWidth, maxHeight ?? maxWidth, ShelfPacker.Cursor.Start,
            new long[sizes.Length / 2]);
        return (result, rects);
    }

    [Test]
    public async Task The_Tallest_Goes_First_Left_To_Right_With_Padding()
    {
        var (result, rects) = Pack([10, 10, 4, 20], 64);

        await Assert.That(rects).IsEquivalentTo(new double[] { 6, 1, 10, 10, 1, 1, 4, 20 }, CollectionOrdering.Matching);
        await Assert.That((result.Width, result.Height, result.Dropped)).IsEqualTo((17, 22, 0));
    }

    [Test]
    public async Task An_Entry_With_No_Width_Or_Height_Takes_No_Room_And_Its_Old_Rect_Goes()
    {
        double[] rects = [.. Enumerable.Repeat(9.0, 12)];

        var result = ShelfPacker.Pack([0, 5, 5, 0, 4, 4], rects, 64, 64, ShelfPacker.Cursor.Start, new long[3]);

        await Assert.That(rects).IsEquivalentTo(new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 4, 4 }, CollectionOrdering.Matching);
        await Assert.That(result.Dropped).IsEqualTo(0);
    }

    [Test]
    [Arguments(30, 0)]
    [Arguments(31, 1)]
    public async Task An_Entry_Fits_A_Sheet_With_Padding_On_Both_Sides(int width, int dropped)
    {
        var (result, _) = Pack([width, 4], 32);

        await Assert.That(result.Dropped).IsEqualTo(dropped);
    }

    [Test]
    public async Task A_Full_Row_Starts_A_Shelf_And_An_Entry_That_Cannot_Fit_Stays_Empty()
    {
        // Two 10 x 5 entries need 23 px side by side: the second goes below.
        // The 100 px one is wider than the sheet, the last one is empty.
        var (result, rects) = Pack([10, 5, 10, 5, 100, 5, 0, 0], 22);

        await Assert.That(rects).IsEquivalentTo(
            new double[] { 1, 1, 10, 5, 1, 7, 10, 5, 0, 0, 0, 0, 0, 0, 0, 0 }, CollectionOrdering.Matching);
        await Assert.That((result.Height, result.Dropped)).IsEqualTo((7 + 5 + ShelfPacker.Padding, 1));
    }

    [Test]
    [Arguments(23, 0)]
    [Arguments(22, 1)]
    public async Task An_Entry_Past_The_Bottom_Stays_Empty(int height, int dropped)
    {
        var (result, rects) = Pack([10, 10, 10, 10], 13, height);

        await Assert.That(result.Dropped).IsEqualTo(dropped);
        await Assert.That(rects[6] == 0).IsEqualTo(dropped == 1);
    }

    [Test]
    public async Task A_Shelf_Ending_At_The_Bottom_Keeps_The_Height_Within_The_Sheet()
    {
        // The first fills the 12 px sheet to its edge; the second wraps and is dropped.
        var (result, _) = Pack([10, 10, 10, 10], 12, 12);

        await Assert.That((result.Height, result.Dropped)).IsEqualTo((12, 1));
    }

    [Test]
    public async Task Packing_Goes_On_From_Where_The_Last_Ended()
    {
        var (first, _) = Pack([10, 10], 64);
        var rects = new double[4];

        ShelfPacker.Pack([10, 10], rects, 64, 64, first.End, new long[1]);

        await Assert.That(rects).IsEquivalentTo(new double[] { 12, 1, 10, 10 }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(SpriteShape.Circle, 14.0, 2.0, 2.0, 36)]
    [Arguments(SpriteShape.Circle, 20.0, 1.5, 1.0, 24)]
    [Arguments(SpriteShape.Chevron, 28.0, 0.0, 2.0, 60)]
    [Arguments(SpriteShape.RadarTarget, 26.0, 0.0, 1.0, 28)]
    [Arguments(SpriteShape.Beacon, 44.0, 0.0, 2.0, 124)]
    [Arguments(SpriteShape.SartBeacon, 44.0, 0.0, 2.0, 124)]
    [Arguments(SpriteShape.MobBeacon, 44.0, 0.0, 1.0, 62)]
    [Arguments(SpriteShape.EpirbBeacon, 44.0, 0.0, 1.0, 62)]
    [Arguments(SpriteShape.Cross, 18.0, 0.0, 1.0, 28)]
    [Arguments(SpriteShape.OwnRing, 30.0, 0.0, 2.0, 64)]
    [Arguments(SpriteShape.AtonNorth, 28.0, 0.0, 2.0, 60)]
    [Arguments(SpriteShape.PoiPumpOut, 22.0, 0.0, 1.0, 24)]
    [Arguments(SpriteShape.CrowsNestMarina, 24.0, 0.0, 2.0, 52)]
    [Arguments(SpriteShape.NotePin, 28.0, 0.0, 1.0, 38)]
    [Arguments(SpriteShape.RegionHazard, 24.0, 0.0, 2.0, 68)]
    [Arguments(SpriteShape.SearchPin, 14.0, 0.0, 1.0, 32)]
    [Arguments(SpriteShape.SearchPin, 14.0, 0.0, 2.0, 64)]
    public async Task A_Sprite_Has_Room_For_Its_Stroke_And_Glow_In_Whole_Device_Px(
        SpriteShape shape, double size, double stroke, double ratio, int side)
    {
        var spec = new SpriteSpec(shape, size, stroke, Rgba.White, Rgba.White);

        await Assert.That(SpriteAtlas.SizePx(spec, ratio)).IsEqualTo(side);
    }

    [Test]
    public async Task Added_Sprites_Go_Into_The_Free_Room_Of_The_Sheet_And_Overlap_Nothing()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        var placed = new List<double[]>();
        int serial = 0;
        double[] sheet = [];

        foreach (var (count, size) in new[] { (60, 28.0), (5, 20.0), (5, 40.0), (5, 28.0) })
        {
            for (int i = 0; i < count; i++) atlas.Sprite(new SpriteSpec(SpriteShape.Circle, size, 0, new Rgba(1, 2, 3, 4), Rgba.FromPacked(serial++)));
            atlas.EnsureBuilt(bridge, 1, 0);
            var layout = bridge.AtlasLayout;
            if (sheet.Length == 0) sheet = layout[..2];
            await Assert.That(layout[..2]).IsEquivalentTo(sheet, CollectionOrdering.Matching);
            for (int i = SpriteAtlas.LayoutHeader; i < layout.Length; i += 4) placed.Add(layout[i..(i + 4)]);
        }

        await Assert.That((bridge.AtlasBuilds, bridge.AtlasAdditions)).IsEqualTo((1, 3));
        await Assert.That(placed.Count).IsEqualTo(75);
        const int p = ShelfPacker.Padding;
        for (int i = 0; i < placed.Count; i++)
        {
            var a = placed[i];
            await Assert.That(a[0] >= p && a[1] >= p && a[0] + a[2] + p <= sheet[0] && a[1] + a[3] + p <= sheet[1]).IsTrue();
            foreach (var b in placed.Skip(i + 1))
                await Assert.That(a[0] + a[2] < b[0] || b[0] + b[2] < a[0] || a[1] + a[3] < b[1] || b[1] + b[3] < a[1]).IsTrue();
        }
    }

    [Test]
    public async Task A_New_Sheet_Is_A_Power_Of_Two_With_Only_Its_Used_Part_Drawn()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 298, 0, Rgba.White, Rgba.White));

        atlas.EnsureBuilt(bridge, 1, 0);

        // One 300 px square: 512 wide, tall enough for another shelf like it,
        // 302 x 302 drawn.
        await Assert.That(bridge.AtlasLayout).IsEquivalentTo(
            new double[] { 512, 1024, 302, 302, 1, 1, 300, 300 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Sheet_That_Has_Just_Room_Is_No_Taller_Than_Wide()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 253, 0, Rgba.White, Rgba.White));

        atlas.EnsureBuilt(bridge, 1, 0);

        // A shelf of 257 px and one like the sprite's below: 512.
        await Assert.That(bridge.AtlasLayout[..4]).IsEquivalentTo(new double[] { 512, 512, 257, 257 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Sheet_For_Many_Sprites_Is_As_Wide_As_Twice_Their_Area_Needs()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        for (int i = 0; i < 100; i++) atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 58, 0, Rgba.White, Rgba.FromPacked(i)));

        atlas.EnsureBuilt(bridge, 1, 0);

        await Assert.That(bridge.AtlasLayout[0]).IsEqualTo(1024);
    }

    [Test]
    public async Task Sprites_That_Do_Not_All_Fit_The_Free_Room_Are_Not_Added_But_Built_Whole()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge { MaxAtlasSizePx = 128 };
        for (int i = 0; i < 4; i++) atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 28, 0, Rgba.White, Rgba.FromPacked(i)));
        atlas.EnsureBuilt(bridge, 1, 0);

        for (int i = 4; i < 24; i++) atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 28, 0, Rgba.White, Rgba.FromPacked(i)));
        atlas.EnsureBuilt(bridge, 1, 0);

        await Assert.That((bridge.AtlasBuilds, bridge.AtlasAdditions)).IsEqualTo((2, 0));
    }
}

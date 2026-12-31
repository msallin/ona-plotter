using System.Runtime.InteropServices;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Render;
using OnaPlotter.Tests.Engine.Layers.Regions;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers;

/// <summary><see cref="DepthDigits"/>: how a figure of a depth is laid out,
/// CSS px from its position.</summary>
public class DepthDigitsTests
{
    private static readonly Rgba Ink = new(10, 20, 30, 255);

    // What a quad shows: its middle, its width and the atlas rect.
    private readonly record struct Quad(float X, float Y, float Width, float U0, float V0)
    {
        public (float, float) Middle => (X, Y);
    }

    private static Quad[] Written(DepthDigits digits, DepthFigure figure, bool lowersTenths)
    {
        var records = new float[DepthDigits.MaxQuads * QuadRecord.Floats];
        int count = digits.Write(records, 0.5f, 0.25f, figure, lowersTenths, Ink);
        var ints = MemoryMarshal.Cast<float, int>(records.AsSpan()).ToArray();
        return [.. Enumerable.Range(0, count).Select(n =>
        {
            int at = n * QuadRecord.Floats;
            if (records[at + QuadRecord.NorthUp] != 0 || records[at + QuadRecord.X] != 0.5f || records[at + QuadRecord.Y] != 0.25f
                || ints[at + QuadRecord.Color] != Ink.Packed)
                throw new InvalidOperationException($"quad {n} is not upright in its ink at the figure's position");
            return new Quad(
                records[at + QuadRecord.OffsetX] + records[at + QuadRecord.OffsetW] / 2,
                records[at + QuadRecord.OffsetY] + records[at + QuadRecord.OffsetH] / 2,
                records[at + QuadRecord.OffsetW], records[at + QuadRecord.U0], records[at + QuadRecord.V0]);
        })];
    }

    private static (AnnotationRig Rig, DepthDigits Digits) Ready()
    {
        var rig = new AnnotationRig();
        var digits = new DepthDigits(rig.Host.Atlas);
        digits.Ask();
        Build(rig);
        return (rig, digits);
    }

    private static void Build(AnnotationRig rig)
    {
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
    }

    [Test]
    public async Task A_Drying_Height_Has_A_Line_Under_Its_Whole_Part_And_A_Lowered_Tenth()
    {
        var (rig, digits) = Ready();
        var line = new AtlasSprite(rig.Host.Atlas);
        line.Ask(new SpriteSpec(SpriteShape.ChartDryLine, 10, 0, Rgba.White, Rgba.White));
        var quads = Written(digits, new DepthFigure(12, 3, IsDrying: true), lowersTenths: true);

        await Assert.That(quads.Select(q => q.Middle))
            .IsEquivalentTo([(-2.5f, 6.5f), (-5.75f, 0f), (0.75f, 0f), (6.5f, 3f)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The line's sprite has 10 px of line: stretched to two digits' 13.
        await Assert.That(quads[0].Width).IsEqualTo(13f * line.Rect.WidthPx / 10).Within(1e-4f);
        // The tenth is smaller, and still to be read.
        await Assert.That(quads[3].Width / quads[1].Width).IsBetween(0.75f, 0.9f);
    }

    [Test]
    public async Task A_Tenth_After_A_Point_Is_As_Large_As_The_Rest()
    {
        var (_, digits) = Ready();
        var quads = Written(digits, new DepthFigure(12, 1, IsDrying: false), lowersTenths: false);

        await Assert.That(quads.Select(q => q.Middle))
            .IsEquivalentTo([(-9f, 0f), (-2.5f, 0f), (3.25f, 0f), (9f, 0f)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The tenth is the very 1 of the whole part.
        await Assert.That((quads[3].U0, quads[3].V0)).IsEqualTo((quads[0].U0, quads[0].V0));
        await Assert.That(quads[2].Width).IsEqualTo(quads[0].Width);
    }

    [Test]
    [Arguments(9, 1)]
    [Arguments(10, 2)]
    [Arguments(99, 2)]
    [Arguments(100, 3)]
    [Arguments(999, 3)]
    [Arguments(1000, 4)]
    [Arguments(9999, 4)]
    [Arguments(10000, 5)]
    public async Task Each_Digit_Takes_Its_Room(int whole, int count)
    {
        var figure = new DepthFigure(whole, 0, IsDrying: false);
        await Assert.That(DepthDigits.Width(figure, lowersTenths: true)).IsEqualTo(count * 6.5f);
    }

    [Test]
    [Arguments(0, false, true, 6.5f, 4f)]
    [Arguments(5, false, true, 11.5f, 6.1f)]
    [Arguments(5, false, false, 18f, 4f)]
    [Arguments(0, true, true, 6.5f, 7.2f)]
    [Arguments(5, true, true, 11.5f, 7.2f)]
    public async Task The_Box_Of_A_Figure_Holds_Its_Tenth_And_Its_Line(int tenth, bool isDrying, bool lowers, float width, float bottom) =>
        await Assert.That(DepthDigits.Box(new DepthFigure(3, tenth, isDrying), lowers))
            .IsEqualTo(new PxBox(-width / 2, -4, width / 2, bottom));

    [Test]
    public async Task With_One_Digit_Missing_It_Is_Not_Ready()
    {
        var rig = new AnnotationRig();
        var atlas = rig.Host.Atlas;
        // The point and the line first, so that what finds no room is a digit:
        // the small 9, the large one fitting.
        int held = atlas.SpriteCount;
        CappedPacking.On(atlas, held + 21, held);
        new AtlasSprite(atlas).Ask(new SpriteSpec(SpriteShape.ChartPoint, 15, 0, Rgba.White, Rgba.White));
        new AtlasSprite(atlas).Ask(new SpriteSpec(SpriteShape.ChartDryLine, 10, 0, Rgba.White, Rgba.White));
        var digits = new DepthDigits(atlas);
        digits.Ask();
        Build(rig);

        await Assert.That(digits.IsReady).IsFalse();
        await Assert.That(Ready().Digits.IsReady).IsTrue();
    }
}

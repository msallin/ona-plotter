using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>The styles there are, and their data types: palette, width stops,
/// ranges, write orders.</summary>
public class VectorStyleTests
{
    [Test]
    public async Task A_Palette_Has_Each_Colour_At_Its_Number_And_Fades_As_A_Whole()
    {
        static Rgba C(byte n) => new(n, 0, 0, 200);
        var palette = new StylePalette([C(0), C(1), C(2)]);
        var half = palette.WithOpacity(0.5);
        for (byte color = 0; color < 3; color++)
        {
            await Assert.That(palette[color]).IsEqualTo(C(color));
            await Assert.That(half[color]).IsEqualTo(C(color) with { A = 100 });
        }
        await Assert.That(() => palette[3]).Throws<IndexOutOfRangeException>();
        await Assert.That(palette.SameAs(new StylePalette([C(0), C(1), C(2)]))).IsTrue();
        await Assert.That(palette.SameAs(half)).IsFalse();
    }

    [Test]
    public async Task A_Style_Is_Found_By_Its_Id()
    {
        await Assert.That(VectorStyles.Find("osm-base")).IsSameReferenceAs(OsmBaseStyle.Chart);
        await Assert.That(VectorStyles.Find("OSM-base")).IsNull();
        await Assert.That(VectorStyles.All.ToArray().Select(s => s.Id).Distinct().Count()).IsEqualTo(VectorStyles.All.Length);
    }

    [Test]
    [Arguments(float.NegativeInfinity, false)]
    [Arguments(1.79f, false)]
    [Arguments(1.8f, true)]
    [Arguments(4.99f, true)]
    [Arguments(5f, false)]
    [Arguments(float.NaN, false)]
    public async Task A_Range_Has_Its_Start_And_Not_Its_End(float number, bool expected)
    {
        await Assert.That(new StyleRange(1.8f, 5).Has(number)).IsEqualTo(expected);
        await Assert.That(new StyleRange(1.8f, 5, OrMissing: true).Has(number)).IsEqualTo(expected || float.IsNaN(number));
    }

    [Test]
    [Arguments(0, 1f)]
    [Arguments(8, 1f)]
    [Arguments(11, 2f)]
    [Arguments(14, 3f)]
    [Arguments(20, 3f)]
    public async Task A_Width_Runs_Straight_Between_Its_Stops(int zoom, float expected) =>
        await Assert.That(new WidthStops(8, 1, 14, 3).At(zoom)).IsEqualTo(expected);

    [Test]
    public async Task Rules_Are_Written_From_The_Top_Of_The_Picture_Down()
    {
        static StyleRule Rule(StylePart part, StyleOutline? outline = null) =>
            new("l", new("class", []), 0, 14, part, 0, Outline: outline);
        var style = new VectorStyle("s",
            [Rule(StylePart.Fill), Rule(StylePart.Fill, new(1, default)), Rule(StylePart.Line), Rule(StylePart.Fill), Rule(StylePart.Line)]);
        await Assert.That(string.Join(",", style.FillWriteOrder.ToArray())).IsEqualTo("3,1,0");
        await Assert.That(string.Join(",", style.LineWriteOrder.ToArray())).IsEqualTo("4,2,1");
    }

    [Test]
    public async Task The_Colours_Of_A_Palette_All_Differ_And_Every_Rule_Has_Its_Own()
    {
        // Tiles are painted anew by exchanging one palette's colours for the
        // other's.
        foreach (var style in VectorStyles.All.ToArray())
        {
            int count = style.Light.Packed.Length;
            foreach (var palette in new[] { style.Light, style.Dark, style.Night, style.Light.WithOpacity(0) })
            {
                await Assert.That(palette.Packed.Length).IsEqualTo(count);
                await Assert.That(palette.Packed.ToArray().Distinct().Count()).IsEqualTo(count);
            }
            await Assert.That(style.Rules.Rules.ToArray().All(rule => rule.Color < count && (rule.Outline?.Color ?? 0) < count)).IsTrue();
        }
    }
}

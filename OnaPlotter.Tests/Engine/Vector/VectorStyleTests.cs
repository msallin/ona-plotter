using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>The style's data types: palette, width stops, write
/// orders.</summary>
public class VectorStyleTests
{
    [Test]
    public async Task Every_Colour_Has_Its_Own_Place_In_The_Palette()
    {
        static Rgba C(byte n) => new(n, 0, 0, 200);
        var palette = new StylePalette(C(0), C(1), C(2), C(3), C(4), C(5), C(6), C(7), C(8), C(9), C(10));
        var half = palette.WithOpacity(0.5);
        foreach (var color in Enum.GetValues<PaletteColor>())
        {
            await Assert.That(palette[color]).IsEqualTo(C((byte)color));
            await Assert.That(half[color]).IsEqualTo(C((byte)color) with { A = 100 });
        }
        await Assert.That(() => palette[(PaletteColor)99]).Throws<ArgumentOutOfRangeException>();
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
            new("l", new("class", []), 0, 14, part, PaletteColor.Land, Outline: outline);
        var style = new VectorStyle("s",
            [Rule(StylePart.Fill), Rule(StylePart.Fill, new(PaletteColor.Coast, default)), Rule(StylePart.Line), Rule(StylePart.Fill), Rule(StylePart.Line)]);
        await Assert.That(string.Join(",", style.FillWriteOrder.ToArray())).IsEqualTo("3,1,0");
        await Assert.That(string.Join(",", style.LineWriteOrder.ToArray())).IsEqualTo("4,2,1");
    }

    [Test]
    public async Task The_Colours_Of_A_Palette_All_Differ()
    {
        // Tiles are painted anew by exchanging one palette's colours for the
        // other's.
        foreach (var palette in (StylePalette[])[OsmBaseStyle.LightPalette, OsmBaseStyle.DarkPalette, OsmBaseStyle.NightPalette, OsmBaseStyle.LightPalette.WithOpacity(0)])
        {
            var colors = new int[StylePalette.Count];
            palette.CopyPacked(colors);
            await Assert.That(colors.Distinct().Count()).IsEqualTo(StylePalette.Count);
        }
    }
}

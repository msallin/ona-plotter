using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using static OnaPlotter.Engine.Render.Rgba;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The sprite of a mark of an electronic chart in a theme: its shape, size and
/// colours. A hazard filled with a colour is dangerous or of unknown depth; one
/// without fill is known to be deep enough, or called not dangerous by the
/// chart. The fills of dangerous and covering hazards are not the palette's:
/// those are nearly the shallowest water's and the drying ground's, and a small
/// disc in one would look like an open one.
///
/// <para>A hazard with its depth on it is a ring of its kind, filled as its
/// symbol is, and one without fill in the deepest water's colour: through a ring
/// two figures could mix into another number. The ink of a figure is one of two,
/// the one that reads on its ground.</para>
/// </summary>
internal static class S57MarkLooks
{
    /// <summary>The first of the atlas's chart symbols, which are those of
    /// <see cref="S57Shape"/> in its order up to the dangerous obstruction; the
    /// oval of a hazard's area is after the figures.</summary>
    internal const int FirstShape = (int)SpriteShape.ChartIslet;

    private const double StrokePx = 1.5;
    private const int Grey = 7;

    // The colours of the marks, the fills of hazards, the edge and the inks of
    // figures of one theme: on a dangerous and on a covering hazard or a deep
    // one, and for a sounding.
    private readonly record struct Theme(Rgba[] Colors, Rgba Edge, Rgba Coast, Rgba Hazard, Rgba Drying, Rgba Land, Rgba Structure,
        Rgba DeepRing, Rgba OnHazard, Rgba OnOther, Rgba Sounding);

    private static readonly Theme Light = OfPalette(S57Style.LightPalette, FromRgb(0x10161A), hazard: FromRgb(0x3F8ACB),
        drying: FromRgb(0x6FA873),
        Colors(white: 0xFFFFFF, black: 0x1A1D20, red: 0xD62F2F, green: 0x12914A, blue: 0x2F6BD0, yellow: 0xF2C21A, grey: 0x8A939A,
            brown: 0x7A5230, orange: 0xF07A1A, magenta: 0xB43AA8),
        onHazard: FromRgb(0x10161A), onOther: FromRgb(0x10161A), sounding: FromRgb(0x10161A));

    private static readonly Theme Dark = OfPalette(S57Style.DarkPalette, FromRgb(0xE8EEF2), hazard: FromRgb(0x4E9CDA),
        drying: FromRgb(0x3A6844),
        Colors(white: 0xFFFFFF, black: 0x1A1D20, red: 0xE04040, green: 0x1FA85A, blue: 0x4C86E8, yellow: 0xF2C21A, grey: 0x8A939A,
            brown: 0x8F6540, orange: 0xF07A1A, magenta: 0xC850BC),
        onHazard: FromRgb(0x10161A), onOther: FromRgb(0xFFFFFF), sounding: FromRgb(0xFFFFFF));

    // The light theme's symbol colours, with black edges and figures, and fills
    // of hazards dark enough to read a black figure on.
    private static readonly Theme HighContrast = OfPalette(S57Style.HighContrastPalette, FromRgb(0x000000), hazard: FromRgb(0x2078CE),
        drying: FromRgb(0x3A843A),
        Colors(white: 0xFFFFFF, black: 0x000000, red: 0xD62F2F, green: 0x12914A, blue: 0x2F6BD0, yellow: 0xF2C21A, grey: 0x8A939A,
            brown: 0x7A5230, orange: 0xF07A1A, magenta: 0xB43AA8),
        onHazard: FromRgb(0x000000), onOther: FromRgb(0x000000), sounding: FromRgb(0x000000));

    // Dimmed by hand: a filter would leave red and green alike.
    private static readonly Theme Night = new(
        Colors(white: 0xC4BCB4, black: 0x000000, red: 0xC83A32, green: 0x2E9A58, blue: 0x4A6AA8, yellow: 0xB89A28, grey: 0x807872,
            brown: 0x7A5238, orange: 0xC4701E, magenta: 0xA8489A),
        Edge: FromRgb(0xC8A898), Coast: FromRgb(0xC8A898), Hazard: FromRgb(0x6A2A1A), Drying: FromRgb(0x3A4A2A), Land: FromRgb(0x442318),
        Structure: FromRgb(0x6A4A30),
        DeepRing: FromRgb(0x180C08), OnHazard: FromRgb(0xD8B8A8), OnOther: FromRgb(0xD8B8A8), Sounding: FromRgb(0xD8B8A8));

    private static Theme ThemeOf(ChartThemeKind kind) => kind switch
    {
        ChartThemeKind.Dark => Dark,
        ChartThemeKind.Light => Light,
        ChartThemeKind.HighContrast => HighContrast,
        ChartThemeKind.Night => Night,
    };

    /// <summary>The sprite to ask the atlas for, of a mark that has a symbol:
    /// not of an area's depth.</summary>
    public static SpriteSpec Of(S57Symbol symbol, ChartThemeKind kind)
    {
        var theme = ThemeOf(kind);
        var shape = symbol.Shape;
        bool isLand = (shape.Family(), shape.State()) is (S57Family.Islet, _) or (S57Family.Rock, S57HazardState.Showing);
        var fill = isLand ? theme.Land : shape.State() switch
        {
            S57HazardState.None => theme.Colors[symbol.Color(0)],
            S57HazardState.Deep => Rgba.Transparent,
            S57HazardState.Covers => theme.Drying,
            S57HazardState.Showing => theme.Structure,
            S57HazardState.Awash or S57HazardState.Dangerous => theme.Hazard,
        };
        Rgba second = default, third = default;
        if (!symbol.IsHazard)
        {
            if (symbol.Color(1) != 0) second = theme.Colors[symbol.Color(1)];
            if (symbol.Color(2) != 0) third = theme.Colors[symbol.Color(2)];
        }
        var edge = isLand ? theme.Coast : theme.Edge;
        return new SpriteSpec((SpriteShape)(FirstShape + (int)shape), Drawing(shape).SizePx, StrokePx, fill, edge,
            Fill2: second, Fill3: third, Pattern: (SpritePattern)symbol.Pattern);
    }

    /// <summary>The side of a ring's box, CSS px, and of one for a wide
    /// figure.</summary>
    public const double RingPx = 30, WideRingPx = RingPx + 6;

    // A figure wider than this takes the wider ring.
    private const float NarrowFigurePx = 18;

    /// <summary>Whether a figure <paramref name="width"/> CSS px wide takes the
    /// wider ring.</summary>
    public static bool IsWide(float width) => width > NarrowFigurePx;

    /// <summary>What the ring of a hazard or the oval of its area covers, as
    /// glChartSprites.js draws it.</summary>
    public static PxBox RingBox(S57Shape shape, bool wide)
    {
        // The oval with its edge, the strokes of a wreck or a rock, or neither.
        float x = (wide ? 15 : 12) + 0.5f, y = 8.5f;
        switch (shape.Family())
        {
            case S57Family.Wreck: x += 3; break;
            case S57Family.Rock: y += 3; break;
        }
        return new PxBox(-x, -y, x, y);
    }

    /// <summary>What a mark's symbol covers, as glChartSprites.js draws it: far
    /// less than the sprite's box. An area's depth has no symbol.</summary>
    public static PxBox HitBox(S57Shape shape) => Drawing(shape).Covers;

    // The side of the sprite's box, CSS px, and what the symbol covers of it.
    private static (double SizePx, PxBox Covers) Drawing(S57Shape shape) => shape switch
    {
        S57Shape.Islet => (10, Square(4.5f)),
        S57Shape.Stake => (32, new(-4.75f, -14.5f, 4.75f, 1)),
        S57Shape.Tower => (32, new(-5, -14.5f, 5, 0.5f)),
        S57Shape.BuoyCan => (30, new(-5.5f, -12.5f, 5.5f, 2.1f)),
        S57Shape.BuoyCone or S57Shape.BuoySphere => (30, new(-6, -13.5f, 6, 2.1f)),
        S57Shape.BuoyPillar => (36, new(-6, -16.5f, 6, 2.1f)),
        S57Shape.BuoySpar => (38, new(-2.25f, -17.5f, 2.25f, 2.1f)),
        S57Shape.BuoyBarrel => (24, new(-7.5f, -9.5f, 7.5f, 2.1f)),
        S57Shape.BuoySuper => (32, new(-8.5f, -13.5f, 8.5f, 2.1f)),
        S57Shape.Buoy => (28, new(-5.5f, -11.5f, 5.5f, 2.1f)),
        S57Shape.FlareWhite => (36, new(-2, -2, 13.5f, 13.5f)),
        S57Shape.FlareRed => (36, new(-2, -2, 17, 9)),
        S57Shape.FlareGreen => (36, new(-2, -2, 8.5f, 17)),
        S57Shape.FlareOther => (36, new(-4.5f, -2, 2.5f, 17)),
        S57Shape.WreckDeep => (26, new(-7.25f, -4.25f, 7.25f, 4.25f)),
        S57Shape.WreckDanger => (26, new(-8, -5.5f, 8, 5.5f)),
        S57Shape.WreckShowing => (28, new(-11.75f, -12.75f, 11.75f, 2.1f)),
        S57Shape.RockDry => (14, new(-5.75f, -5.75f, 5.75f, 4.75f)),
        S57Shape.ObstructionDry => (14, Square(4.75f)),
        S57Shape.RockDeep or S57Shape.RockAwash or S57Shape.RockCovers or S57Shape.RockDanger
            or S57Shape.ObstructionDeep or S57Shape.ObstructionCovers or S57Shape.ObstructionDanger => (20, Square(5.5f)),
        S57Shape.AreaDepth => (24, default),
        // All topmarks stand in one place over their mark.
        S57Shape.TopTriangleUp or S57Shape.TopTriangleDown or S57Shape.TopSphere or S57Shape.TopTwoSpheres or S57Shape.TopCan
            or S57Shape.TopX or S57Shape.TopCross or S57Shape.TopConesPoint or S57Shape.TopConesBase or S57Shape.TopDiamond
            or S57Shape.TopSquare or S57Shape.TopConesUp or S57Shape.TopConesDown or S57Shape.TopBoard
            => (58, new(-7, -29, 7, 0.5f)),
    };

    private static PxBox Square(float half) => new(-half, -half, half, half);

    /// <summary>The ring round the depth over a hazard, or the oval under the
    /// depth of its area.</summary>
    public static SpriteSpec Ring(S57Shape shape, bool wide, ChartThemeKind kind)
    {
        var theme = ThemeOf(kind);
        var family = shape.Family();
        var sprite = family == S57Family.Wreck ? SpriteShape.ChartWreckDepth
            : family == S57Family.Rock ? SpriteShape.ChartRockDepth
            : family == S57Family.Area ? SpriteShape.ChartAreaDepth
            : SpriteShape.ChartObstructionDepth;
        var fill = shape.State() switch
        {
            S57HazardState.Deep => theme.DeepRing,
            S57HazardState.Covers => theme.Drying,
            S57HazardState.None or S57HazardState.Awash or S57HazardState.Showing or S57HazardState.Dangerous => theme.Hazard,
        };
        return new SpriteSpec(sprite, wide ? WideRingPx : RingPx, StrokePx, fill, theme.Edge);
    }

    /// <summary>The ink of the figure on such a ring.</summary>
    public static Rgba RingInk(S57Shape shape, ChartThemeKind kind)
    {
        var theme = ThemeOf(kind);
        return shape.State() is S57HazardState.Deep or S57HazardState.Covers ? theme.OnOther : theme.OnHazard;
    }

    /// <summary>The ink of a sounding, one for all depths: a sounding may stand
    /// on any shade, a deep one on a shallow one.</summary>
    public static Rgba SoundingInk(ChartThemeKind kind) => ThemeOf(kind).Sounding;

    private static Theme OfPalette(StylePalette palette, Rgba edge, Rgba hazard, Rgba drying, Rgba[] colors,
        Rgba onHazard, Rgba onOther, Rgba sounding) => new(colors, edge,
        Coast: palette[(byte)S57Color.Coast], Hazard: hazard, Drying: drying,
        Land: palette[(byte)S57Color.Land], Structure: palette[(byte)S57Color.Structure],
        DeepRing: palette[(byte)S57Color.Deep], OnHazard: onHazard, OnOther: onOther, Sounding: sounding);

    // By IHO colour code: 1 white, 2 black, 3 red, 4 green, 5 blue, 6 yellow,
    // 7 grey, 8 brown, 9 amber (drawn orange), 10 violet (magenta), 11 orange,
    // 12 magenta, 13 pink (magenta); none and unknown are grey.
    private static Rgba[] Colors(int white, int black, int red, int green, int blue, int yellow, int grey, int brown, int orange, int magenta)
    {
        var colors = new Rgba[S57Symbol.UnknownColor + 1];
        int[] byCode = [grey, white, black, red, green, blue, yellow, grey, brown, orange, magenta, orange, magenta, magenta, grey];
        for (int code = 0; code < colors.Length; code++) colors[code] = FromRgb(byCode[code]);
        return colors;
    }

    /// <summary>A mark's shape in grey, for when there are more looks than are
    /// kept.</summary>
    public static S57Symbol Plain(S57Shape shape) => S57Symbol.Of(shape, c1: Grey);
}

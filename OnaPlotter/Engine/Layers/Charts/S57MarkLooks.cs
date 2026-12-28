using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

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

    private static readonly Theme Light = OfPalette(S57Style.LightPalette, Rgb(0x10161A), hazard: Rgb(0x3F8ACB), drying: Rgb(0x6FA873),
        Colors(white: 0xFFFFFF, black: 0x1A1D20, red: 0xD62F2F, green: 0x12914A, blue: 0x2F6BD0, yellow: 0xF2C21A, grey: 0x8A939A,
            brown: 0x7A5230, orange: 0xF07A1A, magenta: 0xB43AA8),
        onHazard: Rgb(0x10161A), onOther: Rgb(0x10161A), sounding: Rgb(0x10161A));

    private static readonly Theme Dark = OfPalette(S57Style.DarkPalette, Rgb(0xE8EEF2), hazard: Rgb(0x4E9CDA), drying: Rgb(0x3A6844),
        Colors(white: 0xFFFFFF, black: 0x1A1D20, red: 0xE04040, green: 0x1FA85A, blue: 0x4C86E8, yellow: 0xF2C21A, grey: 0x8A939A,
            brown: 0x8F6540, orange: 0xF07A1A, magenta: 0xC850BC),
        onHazard: Rgb(0x10161A), onOther: Rgb(0xFFFFFF), sounding: Rgb(0xFFFFFF));

    // The light theme's symbol colours, with black edges and figures, and fills
    // of hazards dark enough to read a black figure on.
    private static readonly Theme HighContrast = OfPalette(S57Style.HighContrastPalette, Rgb(0x000000), hazard: Rgb(0x2078CE), drying: Rgb(0x3A843A),
        Colors(white: 0xFFFFFF, black: 0x000000, red: 0xD62F2F, green: 0x12914A, blue: 0x2F6BD0, yellow: 0xF2C21A, grey: 0x8A939A,
            brown: 0x7A5230, orange: 0xF07A1A, magenta: 0xB43AA8),
        onHazard: Rgb(0x000000), onOther: Rgb(0x000000), sounding: Rgb(0x000000));

    // Dimmed by hand: a filter would leave red and green alike.
    private static readonly Theme Night = new(
        Colors(white: 0xC4BCB4, black: 0x000000, red: 0xC83A32, green: 0x2E9A58, blue: 0x4A6AA8, yellow: 0xB89A28, grey: 0x807872,
            brown: 0x7A5238, orange: 0xC4701E, magenta: 0xA8489A),
        Edge: Rgb(0xC8A898), Coast: Rgb(0xC8A898), Hazard: Rgb(0x6A2A1A), Drying: Rgb(0x3A4A2A), Land: Rgb(0x442318), Structure: Rgb(0x6A4A30),
        DeepRing: Rgb(0x180C08), OnHazard: Rgb(0xD8B8A8), OnOther: Rgb(0xD8B8A8), Sounding: Rgb(0xD8B8A8));

    private static Theme ThemeOf(ChartThemeKind kind) => kind switch
    {
        ChartThemeKind.Dark => Dark,
        ChartThemeKind.Light => Light,
        ChartThemeKind.HighContrast => HighContrast,
        ChartThemeKind.Night => Night,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown chart theme"),
    };

    /// <summary>The sprite to ask the atlas for.</summary>
    public static SpriteSpec Of(S57Symbol symbol, ChartThemeKind kind)
    {
        var theme = ThemeOf(kind);
        var shape = symbol.Shape;
        var fill = shape switch
        {
            S57Shape.AreaDepth => theme.Hazard,
            S57Shape.WreckDanger or S57Shape.RockDanger or S57Shape.RockAwash or S57Shape.ObstructionDanger => theme.Hazard,
            S57Shape.RockCovers or S57Shape.ObstructionCovers => theme.Drying,
            S57Shape.WreckShowing or S57Shape.ObstructionDry => theme.Structure,
            S57Shape.RockDry or S57Shape.Islet => theme.Land,
            S57Shape.WreckDeep or S57Shape.RockDeep or S57Shape.ObstructionDeep => Rgba.Transparent,
            _ => theme.Colors[symbol.Color(0)],
        };
        Rgba second = default, third = default;
        if (!symbol.IsHazard)
        {
            if (symbol.Color(1) != 0) second = theme.Colors[symbol.Color(1)];
            if (symbol.Color(2) != 0) third = theme.Colors[symbol.Color(2)];
        }
        var edge = shape is S57Shape.Islet or S57Shape.RockDry ? theme.Coast : theme.Edge;
        var sprite = shape == S57Shape.AreaDepth ? SpriteShape.ChartAreaDepth : (SpriteShape)(FirstShape + (int)shape);
        return new SpriteSpec(sprite, SizePx(shape), StrokePx, fill, edge,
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
        switch (shape)
        {
            case S57Shape.WreckDeep or S57Shape.WreckDanger: x += 3; break;
            case S57Shape.RockDeep or S57Shape.RockDanger or S57Shape.RockAwash or S57Shape.RockCovers: y += 3; break;
        }
        return new PxBox(-x, -y, x, y);
    }

    /// <summary>What a mark's symbol covers, as glChartSprites.js draws it: far
    /// less than the sprite's box. An area's depth has no symbol.</summary>
    public static PxBox HitBox(S57Shape shape) => shape switch
    {
        S57Shape.Islet => Square(4.5f),
        S57Shape.Stake => new(-4.75f, -14.5f, 4.75f, 1),
        S57Shape.Tower => new(-5, -14.5f, 5, 0.5f),
        S57Shape.BuoyCan => new(-5.5f, -12.5f, 5.5f, 2.1f),
        S57Shape.BuoyCone or S57Shape.BuoySphere => new(-6, -13.5f, 6, 2.1f),
        S57Shape.BuoyPillar => new(-6, -16.5f, 6, 2.1f),
        S57Shape.BuoySpar => new(-2.25f, -17.5f, 2.25f, 2.1f),
        S57Shape.BuoyBarrel => new(-7.5f, -9.5f, 7.5f, 2.1f),
        S57Shape.BuoySuper => new(-8.5f, -13.5f, 8.5f, 2.1f),
        S57Shape.Buoy => new(-5.5f, -11.5f, 5.5f, 2.1f),
        >= S57Shape.TopTriangleUp and <= S57Shape.TopBoard => new(-7, -29, 7, 0.5f),
        S57Shape.FlareWhite => new(-2, -2, 13.5f, 13.5f),
        S57Shape.FlareRed => new(-2, -2, 17, 9),
        S57Shape.FlareGreen => new(-2, -2, 8.5f, 17),
        S57Shape.FlareOther => new(-4.5f, -2, 2.5f, 17),
        S57Shape.WreckDeep => new(-7.25f, -4.25f, 7.25f, 4.25f),
        S57Shape.WreckDanger => new(-8, -5.5f, 8, 5.5f),
        S57Shape.WreckShowing => new(-11.75f, -12.75f, 11.75f, 2.1f),
        S57Shape.RockDry => new(-5.75f, -5.75f, 5.75f, 4.75f),
        S57Shape.ObstructionDry => Square(4.75f),
        S57Shape.AreaDepth => default,
        _ => Square(5.5f),
    };

    private static PxBox Square(float half) => new(-half, -half, half, half);

    /// <summary>The ring round the depth over a hazard, or the oval under the
    /// depth of its area.</summary>
    public static SpriteSpec Ring(S57Shape shape, bool wide, ChartThemeKind kind)
    {
        var theme = ThemeOf(kind);
        var sprite = shape switch
        {
            S57Shape.WreckDeep or S57Shape.WreckDanger => SpriteShape.ChartWreckDepth,
            S57Shape.RockDeep or S57Shape.RockDanger or S57Shape.RockAwash or S57Shape.RockCovers => SpriteShape.ChartRockDepth,
            S57Shape.AreaDepth => SpriteShape.ChartAreaDepth,
            _ => SpriteShape.ChartObstructionDepth,
        };
        var fill = shape switch
        {
            S57Shape.WreckDeep or S57Shape.RockDeep or S57Shape.ObstructionDeep => theme.DeepRing,
            S57Shape.RockCovers or S57Shape.ObstructionCovers => theme.Drying,
            _ => theme.Hazard,
        };
        return new SpriteSpec(sprite, wide ? WideRingPx : RingPx, StrokePx, fill, theme.Edge);
    }

    /// <summary>The ink of the figure on such a ring.</summary>
    public static Rgba RingInk(S57Shape shape, ChartThemeKind kind)
    {
        var theme = ThemeOf(kind);
        return shape is S57Shape.WreckDanger or S57Shape.RockDanger or S57Shape.ObstructionDanger or S57Shape.RockAwash or S57Shape.AreaDepth
            ? theme.OnHazard : theme.OnOther;
    }

    /// <summary>The ink of a sounding, one for all depths: a sounding may stand
    /// on any shade, a deep one on a shallow one.</summary>
    public static Rgba SoundingInk(ChartThemeKind kind) => ThemeOf(kind).Sounding;

    /// <summary>The side of the sprite's box, CSS px.</summary>
    public static double SizePx(S57Shape shape) => shape switch
    {
        S57Shape.Islet => 10,
        S57Shape.Stake or S57Shape.Tower => 32,
        S57Shape.BuoyCan or S57Shape.BuoyCone or S57Shape.BuoySphere => 30,
        S57Shape.BuoyPillar => 36,
        S57Shape.BuoySpar => 38,
        S57Shape.BuoyBarrel => 24,
        S57Shape.BuoySuper => 32,
        S57Shape.Buoy => 28,
        >= S57Shape.TopTriangleUp and <= S57Shape.TopBoard => 58,
        >= S57Shape.FlareWhite and <= S57Shape.FlareOther => 36,
        S57Shape.WreckDanger or S57Shape.WreckDeep => 26,
        S57Shape.WreckShowing => 28,
        S57Shape.RockDry or S57Shape.ObstructionDry => 14,
        S57Shape.AreaDepth => 24,
        _ => 20,
    };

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
        for (int code = 0; code < colors.Length; code++) colors[code] = Rgb(byCode[code]);
        return colors;
    }

    /// <summary>A symbol's shape in grey, for when there are more looks than are
    /// kept.</summary>
    public static S57Symbol Plain(S57Symbol symbol)
    {
        var plain = S57Symbol.Of(symbol.Shape, c1: symbol.IsHazard ? 0 : Grey);
        return symbol.HasDepth ? plain.WithDepth() : plain;
    }

    private static Rgba Rgb(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
}

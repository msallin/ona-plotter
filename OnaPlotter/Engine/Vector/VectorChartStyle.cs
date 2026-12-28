using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// A kind of vector chart: the rules and colours its tiles are drawn with, and
/// how its pyramid is to be read.
/// </summary>
// When adding a style, list it in VectorStyles.
public sealed class VectorChartStyle
{
    /// <summary>What a <c>ChartSource</c> asks for it by.</summary>
    public string Id => Rules.Id;

    public required VectorStyle Rules { get; init; }

    /// <summary>The colours on the page's light theme.</summary>
    public required StylePalette Light { get; init; }

    /// <summary>The colours on its dark theme.</summary>
    public required StylePalette Dark { get; init; }

    /// <summary>The colours on its high-contrast theme.</summary>
    public required StylePalette HighContrast { get; init; }

    /// <summary>The colours in night mode, before its filter dims
    /// them.</summary>
    public required StylePalette Night { get; init; }

    /// <summary>The colours of a look.</summary>
    public StylePalette PaletteOf(ChartThemeKind kind) => kind switch
    {
        ChartThemeKind.Dark => Dark,
        ChartThemeKind.Light => Light,
        ChartThemeKind.HighContrast => HighContrast,
        ChartThemeKind.Night => Night,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown chart theme"),
    };

    /// <summary><see cref="ChartTileSource.ZoomOffset"/> of its
    /// tiles.</summary>
    public required int ZoomOffset { get; init; }

    /// <summary>What is drawn where the server has no tile.</summary>
    public required MissingTile Missing { get; init; }

    /// <summary>Whether it takes the opacity of its place in the stack. Not a
    /// chart whose colours are depths: mixed with what lies below they would be
    /// other depths.</summary>
    public required bool MayFade { get; init; }

    /// <summary>The colour, at its place in the palettes, of the lines over what
    /// is drawn larger than its data are made for; null for a map nobody
    /// navigates by, which does not tell.</summary>
    public byte? EnlargedLine { get; init; }

    /// <summary>It is an electronic chart: its tiles have marks
    /// (<see cref="S57MarkReader"/>) and no names.</summary>
    public bool HasMarks { get; init; }

    /// <summary>The CSS px one of its tiles is wide at the tile's own
    /// zoom.</summary>
    public int DisplayTilePx => (int)MapCamera.TileSizePx << -ZoomOffset;
}

/// <summary>The styles vector charts can be drawn in.</summary>
public static class VectorStyles
{
    private static readonly VectorChartStyle[] AllStyles = [OsmBaseStyle.Chart, S57Style.Chart];

    public static ReadOnlySpan<VectorChartStyle> All => AllStyles;

    /// <summary>The style of this id, or null.</summary>
    public static VectorChartStyle? Find(string id)
    {
        foreach (var style in AllStyles)
            if (style.Id == id) return style;
        return null;
    }
}

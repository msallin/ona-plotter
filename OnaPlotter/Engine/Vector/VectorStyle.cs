using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Vector;

/// <summary>What a rule draws.</summary>
public enum StylePart : byte
{
    /// <summary>The inside of polygons.</summary>
    Fill = 0,
    /// <summary>Lines.</summary>
    Line = 1,
    /// <summary>The edges of polygons as lines, without their inside; none along
    /// the tile's edge.</summary>
    Border = 2,
    /// <summary>Points, as round dots.</summary>
    Dot = 3,
}

/// <summary>
/// The colours of a style on one background of the page, each at the number
/// the style's rules name it by. Every palette of a style has the same
/// colours in the same places, and those of one palette all differ: tiles are
/// painted anew by exchanging one palette's for another's.
/// </summary>
public sealed class StylePalette
{
    private readonly int[] _packed;

    public StylePalette(ReadOnlySpan<Rgba> colors)
    {
        _packed = new int[colors.Length];
        for (int i = 0; i < colors.Length; i++) _packed[i] = colors[i].Packed;
    }

    public Rgba this[byte color] => Rgba.FromPacked(_packed[color]);

    /// <summary>Every colour as records have it
    /// (<see cref="Rgba.Packed"/>).</summary>
    public ReadOnlySpan<int> Packed => _packed;

    /// <summary>Whether both have the same colours.</summary>
    public bool SameAs(StylePalette other) => ReferenceEquals(this, other) || Packed.SequenceEqual(other.Packed);

    /// <summary>Every alpha multiplied by <paramref name="opacity"/>, for a
    /// chart drawn see-through.</summary>
    public StylePalette WithOpacity(double opacity)
    {
        var colors = new Rgba[_packed.Length];
        for (int i = 0; i < colors.Length; i++) colors[i] = this[(byte)i].WithOpacity(opacity);
        return new StylePalette(colors);
    }
}

/// <summary>A width in CSS px, linear between two data zooms and constant
/// outside them.</summary>
public readonly record struct WidthStops(byte Zoom0, float Width0, byte Zoom1, float Width1)
{
    public float At(int dataZoom) =>
        dataZoom <= Zoom0 ? Width0
        : dataZoom >= Zoom1 ? Width1
        : Width0 + (Width1 - Width0) * (dataZoom - Zoom0) / (Zoom1 - Zoom0);
}

/// <summary>A tag of a feature, e.g. <c>class</c> = <c>river</c>.</summary>
public readonly record struct StyleTag(string Key, string Value);

/// <summary>The numbers from <paramref name="From"/> up to, but not
/// including, <paramref name="Below"/>. They are compared as
/// <see cref="float"/>s, so 1.8 is in the range that starts there whichever of
/// a tile's number types it was written in, also as text.</summary>
/// <param name="OrMissing">Whether a feature without the tag is in it too, or
/// one whose value is no finite number.</param>
public readonly record struct StyleRange(float From, float Below, bool OrMissing = false)
{
    /// <param name="number">NaN for a missing one.</param>
    internal bool Has(float number) => float.IsNaN(number) ? OrMissing : number >= From && number < Below;
}

/// <summary>Which features a rule takes: those whose tag
/// <paramref name="Key"/> is one of <paramref name="AnyOf"/> or a number in
/// <see cref="Range"/> (with neither: every feature), except those with a tag
/// of <paramref name="Except"/>.</summary>
public readonly record struct StyleMatch(string Key, string[] AnyOf, params StyleTag[] Except)
{
    public StyleRange? Range { get; init; }

    /// <summary>Every feature, whatever its tags.</summary>
    internal bool TakesAll => AnyOf.Length == 0 && Range is null;
}

/// <summary>The line around the areas a rule fills. Areas of a layer that
/// meet or overlap have none between them, also those of two rules with
/// outlines, and none runs along the tile's edge.</summary>
/// <param name="Color">Its place in the <see cref="StylePalette"/>.</param>
/// <param name="FullAtPx">An area narrower than this on screen, on average,
/// has a line as much thinner, down to <see cref="LeastShare"/>, so the two
/// sides of a ditch do not run into one bold line. 0 for the same line around
/// every area.</param>
/// <param name="HasCuts">Its areas are pieces of one that was cut up when the
/// tiles were made: a line along such a cut is none.</param>
/// <param name="DashPx">Dashes run around each area on its own, so where two
/// meet both have theirs; the two params before do not count then. 0 draws
/// solid.</param>
public sealed record StyleOutline(byte Color, WidthStops Width, float FullAtPx = 0, bool HasCuts = false, float DashPx = 0, float GapPx = 0)
{
    /// <summary>Whether it is drawn as the edges of a
    /// <see cref="StylePart.Border"/> rule are, one area after the other.</summary>
    internal bool IsDashed => DashPx > 0;

    /// <summary>The least share of the width a narrow area has.</summary>
    public const float LeastShare = 0.35f;
}

/// <summary>One rule of a <see cref="VectorStyle"/>.</summary>
/// <param name="Layer">The tile layer it draws; "" for the background, a
/// quad over the whole tile.</param>
/// <param name="MinZoom">The first data zoom (the tile's own) it draws
/// at.</param>
/// <param name="MaxZoom">The last one.</param>
/// <param name="Color">The fill's or the line's colour, its place in the
/// <see cref="StylePalette"/>.</param>
/// <param name="Width">Of lines, or across a dot.</param>
/// <param name="DashPx">Of lines; 0 draws solid.</param>
/// <param name="Outline">Of fills. Triangles have no anti-aliasing and lines
/// do, so it also smooths the shape's border.</param>
public readonly record struct StyleRule(
    string Layer,
    StyleMatch Match,
    byte MinZoom, byte MaxZoom,
    StylePart Part,
    byte Color,
    WidthStops Width = default,
    float DashPx = 0, float GapPx = 0,
    StyleOutline? Outline = null)
{
    /// <summary>Whether it writes line records: those of a line rule, a fill's
    /// outline, or dots.</summary>
    internal bool DrawsLines => Part != StylePart.Fill || Outline is not null;
}

/// <summary>
/// The rules a vector chart is drawn by, as data, listed from the bottom of the
/// picture to the top. A feature takes the first rule that matches it and
/// draws its geometry (polygons are filled, lines and dots are drawn), so of a layer's
/// rules that overlap the particular one comes first. Within one batch the renderer keeps
/// the first fragment drawn on a pixel, so records are written the other way
/// round, top first: <see cref="FillWriteOrder"/> and
/// <see cref="LineWriteOrder"/>.
/// </summary>
public sealed class VectorStyle
{
    private readonly StyleRule[] _rules;
    private readonly int[] _fillWriteOrder, _lineWriteOrder;

    public VectorStyle(string id, ReadOnlySpan<StyleRule> rules)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        Id = id;
        _rules = rules.ToArray();
        _fillWriteOrder = TopFirst(static rule => rule.Part == StylePart.Fill);
        _lineWriteOrder = TopFirst(static rule => rule.DrawsLines);
        foreach (var rule in _rules) LastZoom = Math.Max(LastZoom, rule.MaxZoom);
    }

    public string Id { get; }

    /// <summary>The last data zoom its rules draw at; deeper views stretch
    /// its tiles.</summary>
    public int LastZoom { get; }

    /// <summary>Bottom to top.</summary>
    public ReadOnlySpan<StyleRule> Rules => _rules;

    /// <summary>The rules that fill, top first.</summary>
    public ReadOnlySpan<int> FillWriteOrder => _fillWriteOrder;

    /// <summary>The rules that draw lines, outlines of fills included, top
    /// first.</summary>
    public ReadOnlySpan<int> LineWriteOrder => _lineWriteOrder;

    private int[] TopFirst(Func<StyleRule, bool> takes) =>
        [.. Enumerable.Range(0, _rules.Length).Reverse().Where(i => takes(_rules[i]))];
}

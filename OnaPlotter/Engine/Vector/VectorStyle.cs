using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Vector;

/// <summary>What a rule draws.</summary>
public enum StylePart : byte
{
    /// <summary>The inside of polygons.</summary>
    Fill = 0,
    /// <summary>Lines.</summary>
    Line = 1,
    /// <summary>The edges of polygons as lines, without their inside.</summary>
    Border = 2,
}

/// <summary>A colour a style names; <see cref="StylePalette"/> has its
/// value.</summary>
// A new colour also needs its place in StylePalette and in every palette of
// OsmBaseStyle. The colours of a palette all differ: tiles are painted anew by
// exchanging one palette's for another's.
public enum PaletteColor : byte
{
    Land, Water, Coast, Ice, Sand, Wetland, BuiltUp, RoadMajor, RoadMinor, Ferry, Reserve,
}

/// <summary>The value of every <see cref="PaletteColor"/>.</summary>
public readonly record struct StylePalette(Rgba Land, Rgba Water, Rgba Coast, Rgba Ice, Rgba Sand,
    Rgba Wetland, Rgba BuiltUp, Rgba RoadMajor, Rgba RoadMinor, Rgba Ferry, Rgba Reserve)
{
    public Rgba this[PaletteColor color] => color switch
    {
        PaletteColor.Land => Land,
        PaletteColor.Water => Water,
        PaletteColor.Coast => Coast,
        PaletteColor.Ice => Ice,
        PaletteColor.Sand => Sand,
        PaletteColor.Wetland => Wetland,
        PaletteColor.BuiltUp => BuiltUp,
        PaletteColor.RoadMajor => RoadMajor,
        PaletteColor.RoadMinor => RoadMinor,
        PaletteColor.Ferry => Ferry,
        PaletteColor.Reserve => Reserve,
        _ => throw new ArgumentOutOfRangeException(nameof(color), color, "not a palette colour"),
    };

    /// <summary>How many colours there are.</summary>
    public static int Count { get; } = Enum.GetValues<PaletteColor>().Length;

    /// <summary>Writes every colour as records have it
    /// (<see cref="Rgba.Packed"/>), in the order of
    /// <see cref="PaletteColor"/>.</summary>
    public void CopyPacked(Span<int> into)
    {
        for (int i = 0; i < Count; i++) into[i] = this[(PaletteColor)i].Packed;
    }

    /// <summary>Every alpha multiplied by <paramref name="opacity"/>, for a
    /// chart drawn see-through.</summary>
    public StylePalette WithOpacity(double opacity) => new(
        Land.WithOpacity(opacity), Water.WithOpacity(opacity), Coast.WithOpacity(opacity), Ice.WithOpacity(opacity),
        Sand.WithOpacity(opacity), Wetland.WithOpacity(opacity), BuiltUp.WithOpacity(opacity),
        RoadMajor.WithOpacity(opacity), RoadMinor.WithOpacity(opacity), Ferry.WithOpacity(opacity), Reserve.WithOpacity(opacity));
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

/// <summary>Which features a rule takes: those whose tag
/// <paramref name="Key"/> is one of <paramref name="AnyOf"/> (none: every
/// feature), except those with a tag of <paramref name="Except"/>.</summary>
public readonly record struct StyleMatch(string Key, string[] AnyOf, params StyleTag[] Except);

/// <summary>The line around the areas a rule fills. Areas of a layer that
/// meet or overlap have none between them, also those of two rules with
/// outlines, and none runs along the tile's edge.</summary>
/// <param name="FullAtPx">An area narrower than this on screen, on average,
/// has a line as much thinner, down to <see cref="LeastShare"/>, so the two
/// sides of a ditch do not run into one bold line. 0 for the same line around
/// every area.</param>
/// <param name="HasCuts">Its areas are pieces of one that was cut up when the
/// tiles were made: a line along such a cut is none.</param>
public sealed record StyleOutline(PaletteColor Color, WidthStops Width, float FullAtPx = 0, bool HasCuts = false)
{
    /// <summary>The least share of the width a narrow area has.</summary>
    public const float LeastShare = 0.35f;
}

/// <summary>One rule of a <see cref="VectorStyle"/>.</summary>
/// <param name="Layer">The tile layer it draws; "" for the background, a
/// quad over the whole tile.</param>
/// <param name="MinZoom">The first data zoom (the tile's own) it draws
/// at.</param>
/// <param name="MaxZoom">The last one.</param>
/// <param name="Color">The fill's or the line's colour.</param>
/// <param name="Width">Of lines.</param>
/// <param name="DashPx">Of lines; 0 draws solid.</param>
/// <param name="Outline">Of fills. Triangles have no anti-aliasing and lines
/// do, so it also smooths the shape's border.</param>
public readonly record struct StyleRule(
    string Layer,
    StyleMatch Match,
    byte MinZoom, byte MaxZoom,
    StylePart Part,
    PaletteColor Color,
    WidthStops Width = default,
    float DashPx = 0, float GapPx = 0,
    StyleOutline? Outline = null)
{
    /// <summary>Whether it writes lines: those of a line rule, or a fill's
    /// outline.</summary>
    internal bool DrawsLines => Part != StylePart.Fill || Outline is not null;
}

/// <summary>
/// How a vector chart looks, as data: its rules from the bottom of the
/// picture to the top. A feature takes the first rule that matches it and
/// draws its geometry (polygons are filled, lines are drawn), so of a layer's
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
    }

    public string Id { get; }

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

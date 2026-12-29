using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// What a decoded vector tile tells besides its picture: its names, which
/// <c>MapNames</c> draws, its marks and soundings, which <c>S57Marks</c> draws,
/// and where it has no area, which <c>ChartLimits</c>, <c>S57Marks</c> and
/// <see cref="TileLayers"/> go by. Set once; the arrays are not written to.
/// </summary>
internal sealed class TileFeatures
{
    /// <summary>Those of a tile that is not here.</summary>
    public static TileFeatures None { get; } = new();

    public TileName[] Names { get; init; } = [];

    /// <summary>The marks of an electronic chart's tile.</summary>
    public S57Mark[] Marks { get; init; } = [];

    /// <summary>The soundings of an electronic chart's tile.</summary>
    public S57Sounding[] Soundings { get; init; } = [];

    /// <summary>The facts of the marks (<see cref="S57Mark.Facts"/>).</summary>
    public byte[] Facts { get; init; } = [];

    /// <summary>Where the tile has no area
    /// (<see cref="TileCoverage.CopyGapsTo"/>); empty for one without gaps, and
    /// for a style that does not tell what is enlarged.</summary>
    public ulong[] Gaps { get; init; } = [];

    /// <summary>Some of the marks could not be read
    /// (<see cref="S57MarkReader.LacksMarks"/>).</summary>
    public bool LacksMarks { get; init; }

    /// <summary>Some of the areas are not drawn
    /// (<see cref="TileGeometryBuilder.LostPolygons"/>).</summary>
    public bool LacksAreas { get; init; }

    /// <summary>Whether the tile has an area at a place, in shares of its side:
    /// not in a gap, and not for <see cref="None"/>.</summary>
    public bool HasAreaAt(double x, double y) => this != None && !IsGap(PointOf(x), PointOf(y));

    /// <summary>How far south of a place, both in shares of the tile's side, it
    /// has no gap: 1 for down to its edge, and <paramref name="y"/> itself for a
    /// place in a gap. 1 for <see cref="None"/>: a tile of images has no
    /// gaps that are known.</summary>
    public double AreaTo(double x, double y)
    {
        if (Gaps.Length == 0) return 1;
        int column = PointOf(x), first = PointOf(y), row = first;
        while (row < TileCoverage.Side && !IsGap(column, row)) row++;
        return row == first ? y : (double)row / TileCoverage.Side;
    }

    private static int PointOf(double share) => Math.Clamp((int)(share * TileCoverage.Side), 0, TileCoverage.Side - 1);

    private bool IsGap(int column, int row) => Gaps.Length > 0 && ((Gaps[row] >> column) & 1) != 0;
}

using System.Runtime.InteropServices;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>A triangle of a built tile, in shares of the tile's side.</summary>
internal readonly record struct Triangle(double X0, double Y0, double X1, double Y1, double X2, double Y2, Rgba Color)
{
    public double Area => Math.Abs((X1 - X0) * (Y2 - Y0) - (Y1 - Y0) * (X2 - X0)) / 2;

    public IEnumerable<(double X, double Y)> Corners => [(X0, Y0), (X1, Y1), (X2, Y2)];
}

/// <summary>A line record of a built tile, in shares of the tile's side; the
/// rest as in <see cref="LineRecord"/>.</summary>
internal readonly record struct Segment(double X0, double Y0, double X1, double Y1, double Length, float Width, float Dash, float Gap, Rgba Color)
{
    public override string ToString() => $"{X0},{Y0} {X1},{Y1}";
}

/// <summary>What <see cref="TileGeometryBuilder"/> made of a tile, copied out
/// and in shares of the tile's side.</summary>
internal sealed class BuiltTile
{
    /// <summary>The batches the fills are, as blocks of <see cref="IndexedTriangles"/>.</summary>
    public required float[][] Fills { get; init; }
    public required float[] Lines { get; init; }
    public required DecodeFailure Failure { get; init; }
    public required long RecordBytes { get; init; }
    public required int DroppedPolygons { get; init; }
    /// <summary>The points without an area, as <see cref="TileCoverage.CopyGapsTo"/>
    /// has them; empty without gaps.</summary>
    public required ulong[] Gaps { get; init; }
    public required bool HasGaps { get; init; }
    public required int Calls { get; init; }
    private double Side { get; init; }

    /// <summary>Indexes and builds a tile, <paramref name="quantum"/> a
    /// call.</summary>
    public static BuiltTile Of(byte[] tile, int zoom, VectorStyle? style = null, StylePalette? palette = null,
        BuilderOptions? options = null, Func<int>? quantum = null)
    {
        var builder = new TileGeometryBuilder(style ?? OsmBaseStyle.Style, options);
        var index = new MvtTileIndex();
        var failure = MvtReader.Index(tile, index);
        if (failure != DecodeFailure.None) throw new InvalidOperationException($"{failure}");
        builder.Start(index, zoom, palette ?? OsmBaseStyle.LightPalette);
        int calls = 1;
        for (; !builder.Continue(tile, index, quantum?.Invoke() ?? int.MaxValue, allowLargePolygons: true); calls++) { }
        return Copy(builder, zoom, calls);
    }

    public static BuiltTile Copy(TileGeometryBuilder builder, int zoom, int calls = 0) => new()
    {
        Fills = [.. Enumerable.Range(0, builder.FillBatches).Select(i => builder.Fill(i).ToArray())],
        Lines = builder.Lines.ToArray(),
        Failure = builder.Failure,
        RecordBytes = builder.RecordBytes,
        DroppedPolygons = builder.DroppedPolygons,
        Gaps = builder.Gaps(),
        HasGaps = builder.HasGaps,
        Calls = calls,
        Side = 1.0 / (1 << zoom),
    };

    public List<Triangle> Triangles => [.. Fills.SelectMany(batch =>
    {
        double At(int vertex, int slot) => batch[IndexedTriangles.HeaderFloats + vertex * TriangleVertex.Floats + slot] / Side;
        return IndexedTriangles.Indices(batch).ToArray().Chunk(3).Select(t => new Triangle(
            At(t[0], 0), At(t[0], 1), At(t[1], 0), At(t[1], 1), At(t[2], 0), At(t[2], 1),
            Color(batch[IndexedTriangles.HeaderFloats + t[0] * TriangleVertex.Floats + TriangleVertex.Color])));
    })];

    public List<Segment> LineSegments => Segments(Lines);

    /// <summary>The area filled in a colour, 1 the tile's.</summary>
    public double Area(Rgba color) => Triangles.Where(t => t.Color == color).Sum(t => t.Area);

    public bool SameRecordsAs(BuiltTile other) => Fills.Length == other.Fills.Length && Fills.Zip(other.Fills).All(f => Same(f.First, f.Second)) && Same(Lines, other.Lines);

    // By their bits: a packed colour may be a NaN.
    private static bool Same(float[] a, float[] b) => MemoryMarshal.AsBytes<float>(a).SequenceEqual(MemoryMarshal.AsBytes<float>(b));

    private List<Segment> Segments(float[] records) => [.. records.Chunk(LineRecord.Floats).Select(r => new Segment(
        r[LineRecord.X0] / Side, r[LineRecord.Y0] / Side, r[LineRecord.X1] / Side, r[LineRecord.Y1] / Side, r[LineRecord.Length] / Side,
        r[LineRecord.Width], r[LineRecord.Dash], r[LineRecord.Gap], Color(r[LineRecord.Color])))];

    private static Rgba Color(float slot) => Rgba.FromPacked(BitConverter.SingleToInt32Bits(slot));
}

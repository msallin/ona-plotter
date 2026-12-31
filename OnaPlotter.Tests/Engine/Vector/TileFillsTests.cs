using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="FillPieces"/> and <see cref="TileFills"/> at the limit of the 16
/// bit indices, and reused. What a tile's fills look like is tested with
/// <see cref="TileGeometryBuilder"/>.
/// </summary>
public class TileFillsTests
{
    private static readonly TileScale Scale = new(1, 1);

    private static void AddTriangle(FillPieces fills, int triangles = 1)
    {
        var corners = new WorldPoint[3 * triangles];
        for (int i = 0; i < corners.Length; i++) corners[i] = new WorldPoint(i % 3, i % 3 / 2);
        fills.AddTriangles(corners, Scale, Rgba.White);
    }

    private static int Indices(TileFills fills, int batch) =>
        MemoryMarshal.Cast<float, int>(fills[batch])[IndexedTriangles.IndexCount];

    [Test]
    public async Task Triangles_Fill_A_Piece_To_The_Last_Vertex_An_Index_Reaches()
    {
        var fills = new FillPieces();

        AddTriangle(fills, IndexedTriangles.MaxVertices / 3);

        await Assert.That(fills.Pieces.ToArray()).IsEquivalentTo([new FillPieces.Piece(IndexedTriangles.MaxVertices, IndexedTriangles.MaxVertices)]);
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(1, 2)]
    public async Task Pieces_Share_A_Batch_Up_To_Its_Last_Vertex(int over, int batches)
    {
        var pieces = new FillPieces();
        AddTriangle(pieces, IndexedTriangles.MaxVertices / 3 - 1);
        AddTriangle(pieces, 1 + over);
        var fills = new TileFills();

        fills.Add(pieces);
        fills.CloseBatch();

        await Assert.That(fills.Count).IsEqualTo(batches);
    }

    [Test]
    public async Task Triangles_Tell_The_Bytes_They_Took()
    {
        var fills = new FillPieces();

        long bytes = fills.AddTriangles([new(0, 0), new(1, 0), new(1, 1)], Scale, Rgba.White);

        await Assert.That(bytes).IsEqualTo(3L * TriangleVertex.Floats * sizeof(float) + 3 * sizeof(ushort));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Emptied_Pieces_Keep_Nothing_Of_Before_And_Released_Ones_No_Room(bool release)
    {
        var fills = new FillPieces();
        AddTriangle(fills, 1000);
        long written = fills.Vertices.Length * sizeof(float) + fills.Indices.Length * sizeof(ushort) + Marshal.SizeOf<FillPieces.Piece>();
        await Assert.That(fills.Capacity).IsGreaterThanOrEqualTo(written);

        if (release) fills.Release();
        else fills.Clear();

        await Assert.That((fills.Vertices.Length, fills.Indices.Length, fills.Pieces.Length)).IsEqualTo((0, 0, 0));
        await Assert.That(fills.Capacity == 0).IsEqualTo(release);
    }

    // A batch may be left open where a tile's build is given up.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Emptied_Fills_Keep_Nothing_Of_An_Open_Batch_And_Released_Ones_No_Room(bool release)
    {
        var pieces = new FillPieces();
        AddTriangle(pieces, 1000);
        var fills = new TileFills();
        fills.Add(pieces);
        fills.CloseBatch();
        await Assert.That(fills.Capacity).IsGreaterThanOrEqualTo((long)fills.Floats * sizeof(float));
        fills.Add(pieces);

        if (release) fills.Release();
        else fills.Clear();

        await Assert.That((fills.Count, fills.Floats)).IsEqualTo((0, 0));
        await Assert.That(fills.Capacity == 0).IsEqualTo(release);
        var one = new FillPieces();
        AddTriangle(one);
        fills.Add(one);
        fills.CloseBatch();
        await Assert.That(Indices(fills, 0)).IsEqualTo(3);
    }
}

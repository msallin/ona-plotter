using System.Runtime.InteropServices;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// One vector tile in the scene: the batches of its areas and lines, once per
/// world copy it is drawn in. It is drawn by saying where it is on screen
/// (<see cref="DrawAt"/>, then <see cref="EndPass"/>), and costs a comparison
/// when that did not change. Out of the draw list its batches are hidden, not
/// gone, so a pan back uploads nothing. New colours and a new place in the stack
/// are written when it is next drawn.
/// It keeps the tile's names, which <c>MapNames</c> draws, its marks and
/// soundings, which <c>S57Marks</c> draws, and its gaps, which <c>ChartLimits</c> and
/// <c>S57Marks</c> go by.
/// </summary>
internal sealed class VectorTileBatches
{
    private readonly SceneBuffers _scene;
    private readonly SceneSlot _slot;
    private readonly List<Copy> _copies = [];
    // The copies drawn in the pass that runs, the first ones of _copies.
    private int _drawn;

    // Batches with the tile at one place.
    private sealed class Copy
    {
        public readonly List<(BatchHandle Batch, ChartTilePart Part)> Parts = [];
        public PlacedTile Place;
        public int ChartZ;
        public required StylePalette Palette;
    }

    public VectorTileBatches(SceneBuffers scene, SceneSlot slot)
    {
        _scene = scene;
        _slot = slot;
    }

    public TileName[] Names { get; set; } = [];

    /// <summary>Where the tile has no area
    /// (<see cref="TileCoverage.CopyGapsTo"/>); empty for one without
    /// gaps.</summary>
    public ulong[] Gaps { get; set; } = [];

    /// <summary>The marks of an electronic chart's tile.</summary>
    public S57Mark[] Marks { get; set; } = [];

    /// <summary>The soundings of an electronic chart's tile.</summary>
    public S57Sounding[] Soundings { get; set; } = [];

    /// <summary>The facts of those marks
    /// (<see cref="S57FactReader"/>).</summary>
    public byte[] Facts { get; set; } = [];

    /// <summary>Some of the tile's areas are not drawn
    /// (<see cref="TileGeometryBuilder.LostPolygons"/>).</summary>
    public bool LacksAreas { get; set; }

    /// <summary>Some of its marks could not be read
    /// (<see cref="S57MarkReader.LacksMarks"/>).</summary>
    public bool LacksMarks { get; set; }

    /// <summary>Takes a tile's records, hidden until it is drawn.</summary>
    public void Fill(TileId id, TileGeometryBuilder tile, int chartZ, StylePalette palette)
    {
        var copy = new Copy { Place = new PlacedTile(id, id.X), ChartZ = chartZ, Palette = palette };
        _copies.Add(copy);
        // One after the other: within a coverage group the first made lies on
        // top.
        for (int i = 0; i < tile.FillBatches; i++) Add(copy, BatchKind.IndexedTriangles, ChartTilePart.Fills, tile.Fill(i));
        if (!tile.Lines.IsEmpty) Add(copy, BatchKind.Lines, ChartTilePart.Lines, tile.Lines);
        Show(copy, false);
    }

    private void Add(Copy copy, BatchKind kind, ChartTilePart part, ReadOnlySpan<float> records)
    {
        var first = part == ChartTilePart.Fills && copy.Parts.Count > 0 ? copy.Parts[0].Batch : BatchHandle.None;
        var batch = _scene.Create(_slot, kind, coverageWith: first);
        copy.Parts.Add((batch, part));
        _scene.Set(batch, copy.Place.Origin, records, Order(copy, part));
    }

    private static int Order(Copy copy, ChartTilePart part) => ChartOrder.Of(copy.ChartZ, copy.Place.Id.Z, part);

    /// <summary>Draws the tile here, once more than in this pass so
    /// far.</summary>
    public void DrawAt(PlacedTile place, int chartZ, StylePalette palette)
    {
        if (_drawn == _copies.Count) _copies.Add(CopyOf(_copies[0]));
        var copy = _copies[_drawn++];
        if (!copy.Palette.SameAs(palette)) Paint(copy, palette);
        if (copy.Place != place || copy.ChartZ != chartZ)
        {
            copy.Place = place;
            copy.ChartZ = chartZ;
            foreach (var (batch, part) in copy.Parts) _scene.Set(batch, place.Origin, _scene[batch].Vertices, Order(copy, part));
        }
        Show(copy, true);
    }

    /// <summary>The pass is over: what it did not draw is hidden.</summary>
    public void EndPass()
    {
        for (int i = _copies.Count - 1; i >= _drawn; i--)
        {
            if (i == 0) Show(_copies[0], false);
            else
            {
                Destroy(_copies[i]);
                _copies.RemoveAt(i);
            }
        }
        _drawn = 0;
    }

    public void Destroy()
    {
        foreach (var copy in _copies) Destroy(copy);
        _copies.Clear();
    }

    private Copy CopyOf(Copy first)
    {
        var copy = new Copy { Place = first.Place, ChartZ = first.ChartZ, Palette = first.Palette };
        foreach (var (batch, part) in first.Parts) Add(copy, _scene[batch].Kind, part, _scene[batch].Vertices);
        return copy;
    }

    private void Show(Copy copy, bool shown)
    {
        foreach (var (batch, _) in copy.Parts) _scene.Show(batch, shown);
    }

    private void Destroy(Copy copy)
    {
        foreach (var (batch, _) in copy.Parts) _scene.Destroy(batch);
    }

    private void Paint(Copy copy, StylePalette palette)
    {
        ReadOnlySpan<int> from = copy.Palette.Packed, to = palette.Packed;
        copy.Palette = palette;
        foreach (var (batch, part) in copy.Parts)
        {
            var drawn = _scene[batch];
            var scratch = System.Buffers.ArrayPool<float>.Shared.Rent(drawn.Length);
            var records = scratch.AsSpan(0, drawn.Length);
            drawn.Vertices.CopyTo(records);
            if (drawn.Kind == BatchKind.IndexedTriangles) Recolor(IndexedTriangles.Vertices(records), TriangleVertex.Floats, TriangleVertex.Color, from, to);
            else Recolor(records, LineRecord.Floats, LineRecord.Color, from, to);
            _scene.Set(batch, drawn.Origin, records, drawn.Order);
            System.Buffers.ArrayPool<float>.Shared.Return(scratch);
        }
    }

    // Each record's colour is one of `from` and becomes the one at its place in
    // `to`; one that is not stays, as this runs inside the frame, where throwing
    // would cost the chart. Records of one colour follow each other.
    private static void Recolor(Span<float> records, int stride, int slot, ReadOnlySpan<int> from, ReadOnlySpan<int> to)
    {
        var ints = MemoryMarshal.Cast<float, int>(records);
        int was = from[0], becomes = to[0];
        for (int i = slot; i < ints.Length; i += stride)
        {
            if (ints[i] != was)
            {
                was = ints[i];
                int place = from.IndexOf(was);
                becomes = place < 0 ? was : to[place];
            }
            ints[i] = becomes;
        }
    }
}

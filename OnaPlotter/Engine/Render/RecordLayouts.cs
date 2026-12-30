using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// An 8-bit straight-alpha colour as the renderer reads it: four bytes
/// in memory order R, G, B, A (<see cref="Packed"/> is that word on a
/// little-endian machine, which WASM always is), so the GPU takes the
/// colour slot of a record as a normalised <c>UNSIGNED_BYTE</c> vec4.
/// </summary>
public readonly record struct Rgba(byte R, byte G, byte B, byte A)
{
    public static readonly Rgba White = new(255, 255, 255, 255);
    public static readonly Rgba Black = new(0, 0, 0, 255);
    public static readonly Rgba Transparent = new(0, 0, 0, 0);

    /// <summary>The four bytes as one little-endian word.
    /// Example: <c>Rgba(0x11, 0x22, 0x33, 0x44)</c> packs to <c>0x44332211</c>.</summary>
    public int Packed => R | (G << 8) | (B << 16) | (A << 24);

    /// <summary>The opaque colour <c>0xRRGGBB</c>.</summary>
    public static Rgba FromRgb(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);

    public static Rgba FromPacked(int packed) =>
        new((byte)packed, (byte)(packed >> 8), (byte)(packed >> 16), (byte)(packed >>> 24));

    /// <summary>This colour with its alpha multiplied by
    /// <paramref name="opacity"/> (clamped to 0..1), as a CSS
    /// <c>opacity</c> on top of the colour's own alpha.</summary>
    public Rgba WithOpacity(double opacity) =>
        this with { A = (byte)Math.Round(A * Math.Clamp(double.IsFinite(opacity) ? opacity : 1.0, 0.0, 1.0)) };
}

/// <summary>A sprite's place in the atlas texture and its size on screen,
/// what <see cref="QuadRecord.WriteSprite"/> draws.</summary>
/// <param name="WidthPx">Width in CSS px (device px / device pixel ratio).</param>
/// <param name="HeightPx">Height in CSS px.</param>
public readonly record struct AtlasRect(float U0, float V0, float U1, float V1, float WidthPx, float HeightPx)
{
    /// <summary>True for an entry that did not fit the atlas (or was never
    /// built): nothing is drawn for it.</summary>
    public bool IsEmpty => WidthPx <= 0 || HeightPx <= 0;
}

/// <summary>
/// Record layout of a <see cref="BatchKind.TexturedQuads"/> batch: one
/// <see cref="Floats"/>-float record per quad, drawn instanced over a unit
/// quad (<c>glPrograms.js</c> mirrors these offsets). A quad has a world
/// part and a screen part, so the one program draws tiles (world sized)
/// and sprites (icons, labels: anchored in the world, sized in CSS px):
/// <code>
/// corner c in [0,1]^2
/// world  = (X, Y) + c * (W, H)                       relative to the batch origin
/// screen = rotate((OffsetX, OffsetY) + c * (OffsetW, OffsetH), Rotation - NorthUp * bearing)
/// pixel  = project(world) + screen                   sprite anchors snapped to device pixels
/// </code>
/// <para><b>Texture.</b> Slot <see cref="Texture"/> holds an int's bits:
/// a tile's request id (<see cref="MapFrame"/> names the texture by it),
/// <see cref="AtlasTexture"/> (a sprite), <see cref="GlyphTexture"/>
/// (a label) or <see cref="MapNameTexture"/>. Consecutive records with the same
/// texture draw as one instanced call, so a sprite batch is one draw and
/// a tile batch one draw per tile.</para>
/// <para><b>Colour.</b> Slot <see cref="Color"/> holds a <see cref="Rgba"/>
/// word, the tint the texel is multiplied by (straight alpha; the shader
/// premultiplies). A tile layer's opacity is its records' tint alpha:
/// tile batches draw with single coverage (<c>glDraw.js</c>), so every
/// pixel takes exactly one tile of the layer and the alpha is the layer's.</para>
/// <para>Int-valued slots are written through an int view, never as a
/// float conversion, so no NaN bit pattern is ever canonicalised.</para>
/// </summary>
public static class QuadRecord
{
    public const int Floats = 16;

    public const int Texture = 0;
    public const int X = 1;
    public const int Y = 2;
    /// <summary>World extent; 0 for a sprite.</summary>
    public const int W = 3;
    public const int H = 4;
    /// <summary>Top-left of the screen part relative to the anchor, CSS px.</summary>
    public const int OffsetX = 5;
    public const int OffsetY = 6;
    /// <summary>Screen extent, CSS px; 0 for a tile.</summary>
    public const int OffsetW = 7;
    public const int OffsetH = 8;
    /// <summary>Radians clockwise.</summary>
    public const int Rotation = 9;
    /// <summary>1: <see cref="Rotation"/> is from true north and turns with
    /// the map (a vessel's heading); 0: from screen up (a label).</summary>
    public const int NorthUp = 10;
    public const int U0 = 11;
    public const int V0 = 12;
    public const int U1 = 13;
    public const int V1 = 14;
    public const int Color = 15;

    /// <summary><see cref="Texture"/> value naming the sprite atlas
    /// (<see cref="SpriteAtlas"/>).</summary>
    public const int AtlasTexture = -1;

    /// <summary><see cref="Texture"/> value naming the label atlas
    /// (<see cref="GlyphAtlas"/>).</summary>
    public const int GlyphTexture = -2;

    /// <summary><see cref="Texture"/> value naming the atlas of the map's
    /// names, a <see cref="GlyphAtlas"/> of its own.</summary>
    public const int MapNameTexture = -3;

    /// <summary>Writes a tile quad: world rect, whole texture, tint.</summary>
    public static void WriteTile(Span<float> record, int textureId, float x, float y, float size, Rgba tint)
    {
        var r = record[..Floats];
        r.Clear();
        var ints = MemoryMarshal.Cast<float, int>(r);
        ints[Texture] = textureId;
        r[X] = x;
        r[Y] = y;
        r[W] = size;
        r[H] = size;
        r[U1] = 1;
        r[V1] = 1;
        ints[Color] = tint.Packed;
    }

    /// <summary>Writes a sprite quad anchored at a world point: the atlas
    /// rect centred on the anchor plus <paramref name="offsetX"/> /
    /// <paramref name="offsetY"/> (CSS px, before rotation), from the
    /// sprite atlas or, with <see cref="GlyphTexture"/> or
    /// <see cref="MapNameTexture"/>, a label atlas.</summary>
    public static void WriteSprite(Span<float> record, float x, float y, in AtlasRect rect,
        float offsetX, float offsetY, float rotationRad, bool northUp, Rgba tint, int texture = AtlasTexture)
    {
        var r = record[..Floats];
        var ints = MemoryMarshal.Cast<float, int>(r);
        ints[Texture] = texture;
        r[X] = x;
        r[Y] = y;
        r[W] = 0;
        r[H] = 0;
        r[OffsetX] = offsetX - rect.WidthPx / 2;
        r[OffsetY] = offsetY - rect.HeightPx / 2;
        r[OffsetW] = rect.WidthPx;
        r[OffsetH] = rect.HeightPx;
        r[Rotation] = rotationRad;
        r[NorthUp] = northUp ? 1 : 0;
        r[U0] = rect.U0;
        r[V0] = rect.V0;
        r[U1] = rect.U1;
        r[V1] = rect.V1;
        ints[Color] = tint.Packed;
    }
}

/// <summary>
/// Record layout of a <see cref="BatchKind.Lines"/> batch: one segment per
/// record, self-contained as <see cref="ChunkedBatch"/> requires, drawn
/// instanced as a capsule (round caps, so consecutive segments make round
/// joins).
/// <para>A line batch draws with single coverage (overlapping caps and a
/// path crossing itself blend once, as an SVG stroke with
/// <c>stroke-opacity</c>); the chunks of one <see cref="ChunkedBatch"/>
/// share it.</para>
/// <para><see cref="Length"/> is the path length up to the segment's start
/// in world units, so a dash pattern (<see cref="Dash"/>, <see cref="Gap"/>
/// in CSS px, measured along the path at the current zoom like an SVG
/// <c>stroke-dasharray</c>) runs on across segments. A <see cref="Dash"/>
/// of 0 draws solid.</para>
/// </summary>
public static class LineRecord
{
    public const int Floats = 9;

    public const int X0 = 0;
    public const int Y0 = 1;
    public const int X1 = 2;
    public const int Y1 = 3;
    public const int Length = 4;
    /// <summary>Stroke width, CSS px.</summary>
    public const int Width = 5;
    public const int Dash = 6;
    public const int Gap = 7;
    public const int Color = 8;

    /// <summary>Path length (world units, about 2.5 km) past which a line's
    /// lengths restart from 0: at zoom 24 its float32 then errs by under a
    /// hundredth of a pixel.</summary>
    public const float LengthRestartWorld = 6e-5f;

    public static void Write(Span<float> record, float x0, float y0, float x1, float y1, float length,
        float widthPx, float dashPx, float gapPx, Rgba color)
    {
        var r = record[..Floats];
        r[X0] = x0;
        r[Y0] = y0;
        r[X1] = x1;
        r[Y1] = y1;
        r[Length] = length;
        r[Width] = widthPx;
        r[Dash] = dashPx;
        r[Gap] = gapPx;
        MemoryMarshal.Cast<float, int>(r)[Color] = color.Packed;
    }
}

/// <summary>
/// Vertex layout of a <see cref="BatchKind.Triangles"/> batch: a plain
/// triangle list in world units relative to the batch origin, flat
/// coloured per vertex, drawn with single coverage like a filled path.
/// </summary>
public static class TriangleVertex
{
    public const int Floats = 3;

    public const int X = 0;
    public const int Y = 1;
    public const int Color = 2;

    public static void Write(Span<float> vertex, float x, float y, Rgba color)
    {
        var v = vertex[..Floats];
        v[X] = x;
        v[Y] = y;
        MemoryMarshal.Cast<float, int>(v)[Color] = color.Packed;
    }
}

/// <summary>
/// Layout of a <see cref="BatchKind.IndexedTriangles"/> batch, one block of
/// floats for all of it (<c>glBuffers.js</c> reads it):
/// <code>
/// [VertexCount, IndexCount]     two ints, written through an int view
/// TriangleVertex x VertexCount  each vertex once
/// ushort x IndexCount           three per triangle, padded to a whole float
/// </code>
/// </summary>
public static class IndexedTriangles
{
    public const int VertexCount = 0;
    public const int IndexCount = 1;
    public const int HeaderFloats = 2;

    /// <summary>The most vertices of one batch: WebGL2 takes the 16-bit index
    /// 65 535 for the end of a strip, whatever is drawn.</summary>
    public const int MaxVertices = 65_535;

    /// <summary>The size of a batch.</summary>
    public static int Floats(int vertices, int indices) =>
        HeaderFloats + vertices * TriangleVertex.Floats + (indices + 1) / 2;

    /// <summary>The <see cref="TriangleVertex"/>es of a batch.</summary>
    /// <param name="batch">A batch whose counts are written.</param>
    public static Span<float> Vertices(Span<float> batch) =>
        batch.Slice(HeaderFloats, MemoryMarshal.Cast<float, int>(batch)[VertexCount] * TriangleVertex.Floats);

    /// <summary>The indices of a batch, to read or to write.</summary>
    /// <param name="batch">A batch whose counts are written.</param>
    public static Span<ushort> Indices(Span<float> batch)
    {
        var counts = MemoryMarshal.Cast<float, int>(batch);
        int start = HeaderFloats + counts[VertexCount] * TriangleVertex.Floats;
        return MemoryMarshal.Cast<float, ushort>(batch[start..])[..counts[IndexCount]];
    }

    /// <summary>Writes the counts, which say where the indices are.</summary>
    /// <exception cref="ArgumentOutOfRangeException">More than
    /// <see cref="MaxVertices"/>.</exception>
    public static void WriteCounts(Span<float> batch, int vertices, int indices)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(vertices, MaxVertices);
        var counts = MemoryMarshal.Cast<float, int>(batch);
        counts[VertexCount] = vertices;
        counts[IndexCount] = indices;
    }

    /// <summary>Throws unless the block has the size its counts give and no
    /// more vertices than an index can name.</summary>
    internal static void ThrowIfNotWhole(ReadOnlySpan<float> batch)
    {
        if (batch.Length >= HeaderFloats)
        {
            var counts = MemoryMarshal.Cast<float, int>(batch);
            int vertices = counts[VertexCount], indices = counts[IndexCount];
            if (vertices is >= 0 and <= MaxVertices && indices >= 0 && batch.Length == Floats(vertices, indices)) return;
        }
        throw new ArgumentException("not a whole batch of indexed triangles", nameof(batch));
    }
}

/// <summary>
/// Record layout of a <see cref="BatchKind.RadarPolar"/> batch: exactly one
/// record, one radar picture (<c>glPrograms.js</c> mirrors the offsets). The
/// picture is the square from (<see cref="X0"/>, <see cref="Y0"/>), its
/// north-west corner, to (<see cref="X1"/>, <see cref="Y1"/>), its
/// south-east corner, in world units relative to the batch origin. Each fragment
/// is sampled in polar form, with <c>(u, v)</c> its place from the square's
/// middle in cells, <c>v</c> south (the square is <see cref="Extent"/> x 2
/// cells a side), and <c>p</c> that from the antenna over the ground:
/// <code>
/// V     = v - CentreY
/// k     = CentreY / Cells^2
/// p     = (u + 2 k u V, V + k (V^2 - u^2))
/// origin = Origins texel of row                 where the row's spoke was sent from
/// q     = p - origin
/// dist  = |q|                                   discarded at Cells and beyond
/// turns = atan2(q.x, -q.y) / 2 pi               clockwise from north (up)
/// row   = (floor(turns * Spokes + 0.5) - TrimSpokes) mod Spokes
/// cell  = floor(dist)
/// byte  = part[row / RowsPerPart] texel (cell, row mod RowsPerPart)
/// colour = Lut texel (byte, 0) x Opacity        premultiplied; alpha 0 discarded
/// </code>
/// Mercator stretches towards the pole: the antenna lies nearer the equator
/// than the square's middle, and places poleward of it lie further apart.
/// The second-order term is on both axes, as the projection keeps angles; it
/// leaves under 0.1 cells at 24 nm and 0.2 at 48 nm up to 70 degrees, and
/// the picture's rim on the square's edges.
/// <para>The row and its origin name each other, so the shader finds them by
/// repeating: it starts at the antenna, takes the row there, that row's
/// origin, the row from that one, and so on until the origin stays (six
/// rounds at most; a boat at rest, or a spoke just painted, takes one). A
/// place whose origin still jumps by more than a cell then was hardly ever
/// seen by a spoke, and an echo there could be a false one: discarded.
/// <see cref="Engine.Radar.RadarSpokeOrigins"/> has the texels. The square reaches as far
/// past <see cref="Cells"/> as the furthest origin lies from the antenna.
/// Spoke <c>i</c> covers <c>i - 0.5 .. i + 0.5</c> spokes from north; the
/// helm's bearing trim turns the whole picture by whole spokes at once. The
/// textures are the layer's own (<see cref="GpuTexture"/>, R8 cells, the
/// RGBA8 origins and colour table), named by id; a picture whose textures the
/// renderer does not hold (not made yet, or not again after a context
/// restore) is not drawn.</para>
/// <para>Texture ids are written through an int view, as
/// <see cref="QuadRecord.Texture"/>. New cells or a new table change no
/// record: the layer has them drawn with <see cref="GlEngineHost.Redraw"/>.</para>
/// </summary>
public static class RadarRecord
{
    public const int Floats = 17;

    /// <summary>The north-west corner.</summary>
    public const int X0 = 0;
    public const int Y0 = 1;
    /// <summary>The south-east corner.</summary>
    public const int X1 = 2;
    public const int Y1 = 3;
    /// <summary>The colour table's texture id (256 x 1, RGBA8).</summary>
    public const int Lut = 4;
    /// <summary>The first cell texture's id; <see cref="MaxParts"/> slots,
    /// 0 past the last part.</summary>
    public const int Part0 = 5;
    public const int Spokes = 9;
    public const int Cells = 10;
    public const int RowsPerPart = 11;
    public const int TrimSpokes = 12;
    public const int Opacity = 13;
    /// <summary>The spoke origins' texture id
    /// (<see cref="Engine.Radar.RadarSpokeOrigins.Texels"/>, RGBA8).</summary>
    public const int Origins = 14;
    /// <summary>Half the square's side in cells: <see cref="Cells"/> or more.</summary>
    public const int Extent = 15;
    /// <summary>How far south of the square's middle the antenna lies, in
    /// cells: 0 at the equator, negative in the southern hemisphere.</summary>
    public const int CentreY = 16;

    /// <summary>Cell textures a picture may span: 8192 spokes on the
    /// smallest <c>MAX_TEXTURE_SIZE</c> WebGL2 allows (2048).</summary>
    public const int MaxParts = 4;

    /// <summary>Writes the one record of a radar picture.</summary>
    /// <param name="parts">The cell textures' ids, in row order, 1 to
    /// <see cref="MaxParts"/>.</param>
    /// <param name="centreY"><see cref="CentreY"/>.</param>
    public static void Write(Span<float> record, float x0, float y0, float x1, float y1, int lut,
        int origins, ReadOnlySpan<int> parts, int spokes, int cells, int extent, float centreY, int rowsPerPart, int trimSpokes, float opacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(parts.Length, 1, nameof(parts));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(parts.Length, MaxParts, nameof(parts));
        var r = record[..Floats];
        var ints = MemoryMarshal.Cast<float, int>(r);
        r[X0] = x0;
        r[Y0] = y0;
        r[X1] = x1;
        r[Y1] = y1;
        ints[Lut] = lut;
        for (int i = 0; i < MaxParts; i++) ints[Part0 + i] = i < parts.Length ? parts[i] : 0;
        r[Spokes] = spokes;
        r[Cells] = cells;
        r[RowsPerPart] = rowsPerPart;
        r[TrimSpokes] = trimSpokes;
        r[Opacity] = opacity;
        ints[Origins] = origins;
        r[Extent] = extent;
        r[CentreY] = centreY;
    }
}

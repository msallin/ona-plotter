namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// An XYZ tile address. <see cref="X"/> is always wrapped into
/// <c>0..2^Z-1</c>, so the same id means the same image on the server and
/// in the cache whichever world copy it is drawn in. The struct itself is
/// the cache and dictionary key; across the bridge a tile is named by the
/// int id <see cref="TileRequestIds"/> assigns, so no key string is built
/// per tile event.
/// </summary>
public readonly record struct TileId(int Z, int X, int Y)
{
    /// <summary>Number of tiles along one axis at this zoom.</summary>
    public int Dimension => 1 << Z;

    /// <summary>The tile one level up that contains this one.</summary>
    /// <exception cref="InvalidOperationException">This is the z0 tile.</exception>
    public TileId Parent() => Z == 0
        ? throw new InvalidOperationException("tile 0/0/0 has no parent")
        : new TileId(Z - 1, X >> 1, Y >> 1);
}

/// <summary>
/// A tile placed in the unwrapped world: <see cref="UnwrappedX"/> differs
/// from <c>Id.X</c> by whole multiples of the zoom's dimension when the
/// viewport shows a world copy east or west of the antimeridian. The quad
/// covers world X <c>UnwrappedX / 2^z .. (UnwrappedX + 1) / 2^z</c>.
/// </summary>
public readonly record struct PlacedTile(TileId Id, int UnwrappedX)
{
    /// <summary>World-space top-left corner, the batch origin a tile quad
    /// is stored relative to.</summary>
    public WorldPoint Origin
    {
        get
        {
            double size = 1.0 / Id.Dimension;
            return new WorldPoint(UnwrappedX * size, Id.Y * size);
        }
    }

    /// <summary>World-space edge length.</summary>
    public double Size => 1.0 / Id.Dimension;
}

/// <summary>What a source's tiles are, and so what the renderer does with
/// one.</summary>
public enum TileSourceKind
{
    /// <summary>Images: the renderer decodes and uploads them.</summary>
    Texture,
    /// <summary>Data (vector tiles): the renderer hands the file to the
    /// engine as it came.</summary>
    Bytes,
}

/// <summary>Replies to a tile request (<see cref="MapFrame.OnTileFailed"/>)
/// that are no HTTP status.</summary>
public static class TileReply
{
    /// <summary>The server answered, but its tile cannot be used. Data is too
    /// large or not what it should be, and another request would bring the
    /// same. An image did not decode, which may pass: the device can have been
    /// short of memory.</summary>
    public const int Unusable = -1;
}

/// <summary>What a source shows where the server has no tile.</summary>
public enum MissingTile : byte
{
    /// <summary>Nothing: a blank stays blank rather than showing a stretched
    /// ancestor for ever.</summary>
    Nothing,
    /// <summary>The nearest coarser tile there is, for a chart whose detail is
    /// not everywhere the same. It lies under every tile, as one may be there
    /// and still have gaps, and under one with gaps lies the next. They are
    /// asked for level by level, and drawn however far they are
    /// stretched.</summary>
    Coarser,
}

/// <summary>Residency of one tile, as the host tracks it.</summary>
public enum TileState : byte
{
    /// <summary>Requested or not yet requested; an ancestor or loaded
    /// children stand in for it.</summary>
    Pending,
    /// <summary>It can be drawn: its texture or its records are
    /// resident.</summary>
    Loaded,
    /// <summary>The request failed. Treated as done: the tile draws nothing,
    /// and what shows in its place is the source's
    /// <see cref="MissingTile"/>.</summary>
    Failed,
    /// <summary>It can be drawn, but no area lies in some places of it: under a
    /// finer tile it is not all of the ground, and the next coarser one is
    /// needed too.</summary>
    Gapped,
    /// <summary>As <see cref="Pending"/>, but it failed so often in a row that
    /// what can do without it no longer waits; it is still asked for.</summary>
    Stalled,
}

/// <summary>A tile of one tile source: which chart (or weather source) it
/// belongs to and which tile it is. All value fields, so hashing and
/// comparing it reads no string.</summary>
/// <param name="Source">The source's handle, an int the host assigns once
/// per chart or weather source it adds (and does not reuse while tiles of
/// that source may still be cached or in flight).</param>
/// <param name="Tile">The tile address.</param>
public readonly record struct TileKey(int Source, TileId Tile);

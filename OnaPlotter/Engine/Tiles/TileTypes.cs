using System.Globalization;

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
    /// <summary>Longest <c>z/x/y</c> key: two 10-digit indices, a 2-digit zoom
    /// and two slashes.</summary>
    public const int MaxKeyLength = 24;

    /// <summary>Writes the <c>z/x/y</c> form (URL templates of that shape,
    /// logs) without allocating. Example: <c>TileId(12, 2170, 1310)</c>
    /// writes <c>"12/2170/1310"</c>.</summary>
    public bool TryFormatKey(Span<char> destination, out int written) =>
        destination.TryWrite(CultureInfo.InvariantCulture, $"{Z}/{X}/{Y}", out written);

    /// <summary>The <c>z/x/y</c> key as a new string; for diagnostics and
    /// tests, not per-frame paths (use <see cref="TryFormatKey"/>).</summary>
    public string FormatKey() => string.Create(CultureInfo.InvariantCulture, $"{Z}/{X}/{Y}");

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

/// <summary>Residency of one tile's texture, as the host tracks it.</summary>
public enum TileState : byte
{
    /// <summary>Requested or not yet requested; an ancestor or loaded
    /// children stand in for it.</summary>
    Pending,
    /// <summary>The texture is resident.</summary>
    Loaded,
    /// <summary>The request failed. Treated as done, as Leaflet treats an
    /// errored tile as loaded: the tile draws nothing and nothing stands in
    /// for it, so a blank stays blank rather than showing a stretched
    /// ancestor forever.</summary>
    Failed,
}

/// <summary>A tile of one tile source: which chart (or weather source) it
/// belongs to and which tile it is. All value fields, so hashing and
/// comparing it reads no string.</summary>
/// <param name="Source">The source's handle, an int the host assigns once
/// per chart or weather source it adds (and does not reuse while tiles of
/// that source may still be cached or in flight).</param>
/// <param name="Tile">The tile address.</param>
public readonly record struct TileKey(int Source, TileId Tile);

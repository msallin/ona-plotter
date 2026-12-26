using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// What one chart needs for the current camera. Owned by its caller and
/// refilled by every selection (<see cref="TilePyramid"/>), so that does
/// not allocate per frame; the spans are valid until the next refill
/// (spans, so iterating them allocates no enumerator).
/// </summary>
public sealed class TileSelection
{
    // The current tile sets, and the pair the next covering is built
    // into so it can be compared with them before it replaces them.
    private List<PlacedTile> _visible = [];
    private List<PlacedTile> _ring = [];
    private List<PlacedTile> _nextVisible = [];
    private List<PlacedTile> _nextRing = [];
    private readonly List<PlacedTile> _draw = [];
    private readonly HashSet<PlacedTile> _drawSet = [];
    // In the order found, and the same as a set: tiles side by side need the
    // same ones.
    private readonly List<PlacedTile> _coarser = [];
    private readonly HashSet<PlacedTile> _coarserSet = [];
    private int _fallbackLevels;

    /// <summary>Zoom of the tiles requested, or null when the chart is
    /// hidden at this camera zoom or the camera is not visible.</summary>
    public int? TileZoom { get; private set; }

    /// <summary>Tiles that intersect the viewport, the request set.</summary>
    public ReadOnlySpan<PlacedTile> Visible => CollectionsMarshal.AsSpan(_visible);

    /// <summary>Tiles in the off-screen rings around it, prefetched and
    /// retained so a short pan does not show blank tiles.</summary>
    public ReadOnlySpan<PlacedTile> Ring => CollectionsMarshal.AsSpan(_ring);

    /// <summary>Tiles to draw this frame, lowest zoom first: every loaded
    /// visible tile, plus the nearest loaded ancestor or loaded children
    /// standing in for a visible tile that is still pending; with
    /// <see cref="MissingTile.Coarser"/> that ancestor under every visible
    /// tile.</summary>
    public ReadOnlySpan<PlacedTile> Draw => CollectionsMarshal.AsSpan(_draw);

    /// <summary>The coarser tiles the view needs
    /// (<see cref="MissingTile.Coarser"/>) that are not loaded: those the
    /// server does not have or fails to give, and for each visible tile the
    /// next one to ask for. They are requested and kept like visible
    /// ones.</summary>
    public ReadOnlySpan<PlacedTile> Coarser => CollectionsMarshal.AsSpan(_coarser);

    /// <summary>The visible tiles that show all there is: those loaded, and
    /// with <see cref="MissingTile.Coarser"/> only those with a coarser one
    /// under them, or none to be had, as they may have gaps; and the holes a
    /// coarser one fills.</summary>
    public int Shown { get; internal set; }

    /// <summary>Whether the view needs the tile itself: one of the visible
    /// set, or one that is to lie under it, not a ring prefetch. Scans the
    /// visible set, as <see cref="IsVisible"/> does.</summary>
    public bool IsWanted(TileId id) => id.Z == TileZoom ? IsVisible(id) : IsCoarser(id);

    /// <summary>Whether the tile is one of <see cref="Coarser"/>.</summary>
    internal bool IsCoarser(TileId id)
    {
        foreach (var t in _coarser)
            if (t.Id == id) return true;
        return false;
    }

    /// <summary>Whether the tile is in the visible set. Scans that set: once
    /// per tile event, not per frame.</summary>
    public bool IsVisible(TileId id)
    {
        foreach (var t in _visible)
            if (t.Id == id) return true;
        return false;
    }

    /// <summary>
    /// Whether a change of this tile's residency can change
    /// <see cref="Draw"/>, which reads exactly: the visible tiles, their
    /// children (one zoom up) and their ancestors up to
    /// <see cref="ChartTileSource.FallbackLevels"/> down. A ring prefetch,
    /// a tile off screen, or a tile from a zoom left behind that stands
    /// in for nothing on screen cannot. With no tile zoom (chart hidden)
    /// nothing can. Scans the visible set: once per tile event.
    /// </summary>
    public bool DependsOn(TileId id)
    {
        if (TileZoom is not { } z) return false;
        if (id.Z == z) return IsVisible(id);
        if (id.Z == z + 1) return IsVisible(id.Parent());
        int k = z - id.Z;
        if (k < 1 || k > _fallbackLevels) return false;
        foreach (var t in _visible)
            if (t.Id.X >> k == id.X && t.Id.Y >> k == id.Y) return true;
        return false;
    }

    /// <summary>
    /// Appends the keys <see cref="TileCache.Retain"/> must protect for
    /// this chart: the draw list (fallback ancestors and children
    /// included, or they would be evicted while they stand in for a pending
    /// tile) and the coarser tiles asked for, then the rings, then the visible
    /// set, so the visible tiles end up most recently used.
    /// </summary>
    internal void AppendRetainKeys(int source, List<TileKey> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        // Draw tiles at the tile zoom are the loaded visible ones, added
        // with the visible set below; only the stand-ins come from here.
        foreach (var t in _draw)
            if (t.Id.Z != TileZoom) destination.Add(new TileKey(source, t.Id));
        foreach (var t in _coarser) destination.Add(new TileKey(source, t.Id));
        foreach (var t in _ring) destination.Add(new TileKey(source, t.Id));
        foreach (var t in _visible) destination.Add(new TileKey(source, t.Id));
    }

    internal List<PlacedTile> NextVisible => _nextVisible;
    internal List<PlacedTile> NextRing => _nextRing;
    internal List<PlacedTile> DrawBuffer => _draw;
    internal HashSet<PlacedTile> DrawSet => _drawSet;

    internal void AddCoarser(PlacedTile tile)
    {
        if (_coarserSet.Add(tile)) _coarser.Add(tile);
    }

    // Whether the covering just built into the next lists, at tile zoom
    // `tileZoom`, is the current one tile for tile. PlacedTile is four
    // ints, so a byte compare is exact and vectorised.
    internal bool NextEqualsCurrent(int? tileZoom) =>
        tileZoom == TileZoom
        && MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_nextVisible)).SequenceEqual(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_visible)))
        && MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_nextRing)).SequenceEqual(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_ring)));

    // Makes the next covering current (swapping, so neither pair of
    // lists is reallocated) and empties what is built from their states.
    internal void CommitNext(int? tileZoom, int fallbackLevels)
    {
        (_visible, _nextVisible) = (_nextVisible, _visible);
        (_ring, _nextRing) = (_nextRing, _ring);
        TileZoom = tileZoom;
        _draw.Clear();
        _drawSet.Clear();
        _coarser.Clear();
        _coarserSet.Clear();
        Shown = 0;
        _fallbackLevels = fallbackLevels;
    }
}

namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// Tile selection for a rotated, fractionally zoomed viewport.
///
/// <para><b>Coverage rule.</b> The visible set is exactly the tiles whose
/// squares intersect the rotated viewport rectangle in world space, found
/// by bounding the rectangle in tile coordinates and keeping each
/// candidate that passes a separating-axis test against the rectangle.
/// Tiles at one zoom partition the plane, so every visible world point is
/// covered by exactly one tile, and the count stays within the
/// rectangle's area plus its perimeter band: a 45 degree turn costs the
/// rim, not the doubled bounding box. One pass over the ring-grown
/// rectangle tags each tile visible or ring.</para>
///
/// <para><b>Tile zoom.</b> <c>round(zoom)</c> with halves rounding up
/// (Leaflet's rule, so zoom 17.5 draws z18 tiles at 0.71x), clamped to the
/// chart's native maximum. Between native and <see cref="ChartTileSource.MaxZoom"/>
/// the native tiles are stretched (overzoom); a rounded zoom outside
/// <c>MinZoom..MaxZoom</c> hides the chart.</para>
///
/// <para><b>Opacity.</b> The draw list mixes zooms and overlaps (an
/// ancestor under its loaded children), so a stacked chart's opacity
/// (<see cref="Charts.ChartStack"/>) must be applied to the chart as a whole: the
/// renderer draws the chart's tiles opaque into an offscreen target, or
/// with a stencil that lets each pixel be written once, and composites
/// the layer at its opacity. Per-tile alpha would show the overlaps.</para>
/// </summary>
public static class TilePyramid
{
    /// <summary>How many levels up a pending tile may borrow a loaded
    /// ancestor from. Five levels is a 32x stretch: blurry but it keeps a
    /// coastline on screen instead of a hole while tiles load.</summary>
    public const int MaxFallbackLevels = 5;

    /// <summary>Highest tile zoom the pyramid addresses; 2^30 keeps tile
    /// indices inside <see cref="int"/>.</summary>
    public const int MaxTileZoom = 30;

    /// <summary>Upper bound on the candidate tiles one covering examines;
    /// a 4K viewport at 45 degrees with three rings needs a few hundred.</summary>
    public const int MaxCandidates = 1 << 16;

    // In tile units: 1e-7 tile is 2.6e-5 px, far below anything visible
    // and far above double rounding at z30 (tile indices near 1e9).
    private const double SatTolerance = 1e-7;

    // Unwrapped tile indices stay this far inside int so +1 and the world
    // copy arithmetic cannot overflow.
    private const double IndexLimit = int.MaxValue / 2.0;

    /// <summary>
    /// Tile zoom for a camera zoom, or null when the chart is hidden there.
    /// Leaflet's rule: the rounded zoom must lie in
    /// <c>MinZoom..MaxZoom</c>, and is then clamped to the native maximum.
    /// Example (native 18, upscale 2): zoom 19.7 rounds to 20 and draws z18
    /// tiles at 3.2x; zoom 20.5 rounds to 21 and hides.
    /// </summary>
    public static int? TileZoomFor(double cameraZoom, ChartTileSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!double.IsFinite(cameraZoom)) return null;
        double rounded = Math.Floor(cameraZoom + 0.5);
        if (rounded < source.MinZoom || rounded > source.MaxZoom) return null;
        int z = (int)Math.Min(rounded, source.MaxNativeZoom);
        return Math.Clamp(z, 0, MaxTileZoom);
    }

    /// <summary>
    /// Selects the tiles one chart needs into <paramref name="into"/> and
    /// returns it. <paramref name="stateOf"/> reports each tile's residency
    /// (the host's view of the <see cref="TileCache"/> and failed
    /// requests); it decides the draw list only, never the request set.
    /// Pass a delegate created once, not a fresh lambda per frame. Nothing
    /// is selected while the camera is not visible, or when the selection
    /// would exceed <see cref="MaxCandidates"/>.
    /// </summary>
    public static TileSelection Select(MapCamera camera, ChartTileSource source, int rings,
        Func<TileId, TileState> stateOf, TileSelection into)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(stateOf);
        ArgumentNullException.ThrowIfNull(into);
        ArgumentOutOfRangeException.ThrowIfNegative(rings);
        Reselect(camera, source, rings, stateOf, into, keepIfSameTiles: false);
        return into;
    }

    // Covers into the selection's spare lists; with `keepIfSameTiles`, a
    // covering identical to the current one (same tile zoom, same visible
    // and ring tiles) is dropped and false returned: the draw list is a
    // function of those tiles and their states, so it still holds as long
    // as the caller knows no state changed. Otherwise the covering
    // becomes current, the draw list is rebuilt and true returned.
    internal static bool Reselect(MapCamera camera, ChartTileSource source, int rings,
        Func<TileId, TileState> stateOf, TileSelection into, bool keepIfSameTiles)
    {
        var visible = into.NextVisible;
        var ring = into.NextRing;
        visible.Clear();
        ring.Clear();
        int? z = camera.IsVisible ? TileZoomFor(camera.Zoom, source) : null;
        if (z is { } zz && Cover(camera, zz, rings, source, visible, ring) < 0)
        {
            z = null;
            visible.Clear();
            ring.Clear();
        }
        if (keepIfSameTiles && into.NextEqualsCurrent(z)) return false;
        into.CommitNext(z);
        if (z is not null) BuildDrawList(into, source, stateOf);
        return true;
    }

    /// <summary>
    /// The tiles at zoom <paramref name="z"/> intersecting the viewport
    /// grown by <paramref name="rings"/> tile widths on every side, inside
    /// the chart's bounds when <paramref name="source"/> has any. A tile id
    /// may appear in several world copies when the viewport is wider than
    /// the world; each (id, copy) appears once. Allocates its result: for
    /// tests and diagnostics; <see cref="CountCovering"/> counts the same
    /// set without building it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The zoom is out of
    /// range, or so far above the camera's that the covering would exceed
    /// <see cref="MaxCandidates"/>.</exception>
    internal static IReadOnlyList<PlacedTile> Covering(MapCamera camera, int z, int rings, ChartTileSource? source = null)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (z < 0 || z > MaxTileZoom) throw new ArgumentOutOfRangeException(nameof(z), z, $"tile zoom must be 0..{MaxTileZoom}");
        ArgumentOutOfRangeException.ThrowIfNegative(rings);
        var result = new List<PlacedTile>();
        if (Cover(camera, z, rings, source, result, null) < 0)
            throw new ArgumentOutOfRangeException(nameof(z), z, $"tile zoom {z} is too far above camera zoom {camera.Zoom}");
        return result;
    }

    /// <summary>
    /// The number of tiles <see cref="Covering"/> would return, without
    /// allocating: what <see cref="TileBudget.RingsFor"/> prices each ring
    /// count with. Returns -1 when the covering would exceed
    /// <see cref="MaxCandidates"/> (it fits no budget).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The zoom is out of range.</exception>
    public static int CountCovering(MapCamera camera, int z, int rings, ChartTileSource? source = null)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (z < 0 || z > MaxTileZoom) throw new ArgumentOutOfRangeException(nameof(z), z, $"tile zoom must be 0..{MaxTileZoom}");
        ArgumentOutOfRangeException.ThrowIfNegative(rings);
        return Cover(camera, z, rings, source, null, null);
    }

    // One pass over the ring-grown viewport; returns the tiles found, or
    // -1 when there are too many candidates. With `visible` null it only
    // counts; with `ring` null every tile goes to `visible` (a plain
    // covering); otherwise a tile that also meets the bare viewport is
    // visible and the rest are ring tiles.
    private static int Cover(MapCamera camera, int z, int rings, ChartTileSource? source,
        List<PlacedTile>? visible, List<PlacedTile>? ring)
    {
        int dim = 1 << z;
        double tileScreenPx = MapCamera.TileSizePx * Math.Pow(2.0, camera.Zoom - z);
        var outer = SatQuad.Of(camera, dim, rings * tileScreenPx);
        bool split = visible is not null && ring is not null && rings > 0;
        var inner = split ? SatQuad.Of(camera, dim, 0) : outer;

        if (!(outer.MinX > -IndexLimit && outer.MaxX < IndexLimit && outer.MinY > -IndexLimit && outer.MaxY < IndexLimit)) return -1;
        // Half-open ranges: a column whose left edge is exactly the
        // viewport's right edge only touches it and is left out, so an
        // integer zoom north-up view selects the exact grid.
        double candidates = (Math.Ceiling(outer.MaxX) - Math.Floor(outer.MinX)) * (Math.Ceiling(outer.MaxY) - Math.Floor(outer.MinY));
        if (candidates > MaxCandidates) return -1;
        int x0 = (int)Math.Floor(outer.MinX), x1 = (int)Math.Ceiling(outer.MaxX) - 1;
        int y0 = Math.Max(0, (int)Math.Floor(outer.MinY)), y1 = Math.Min(dim - 1, (int)Math.Ceiling(outer.MaxY) - 1);

        // The visible tag uses the same half-open bounding box as a plain
        // covering, so a tile that only touches the viewport edge is a ring
        // tile, exactly as Covering(rings: 0) leaves it out.
        int ix0 = (int)Math.Floor(inner.MinX), ix1 = (int)Math.Ceiling(inner.MaxX) - 1;
        int iy0 = (int)Math.Floor(inner.MinY), iy1 = (int)Math.Ceiling(inner.MaxY) - 1;
        bool bounded = source?.Bounds is { } b && IsValidBounds(b);
        var box = bounded ? BoundsBox.Of(source!.Bounds!.Value, dim) : default;
        int count = 0;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                if (!outer.Intersects(x, y)) continue;
                int wrapped = ((x % dim) + dim) % dim;
                if (bounded && !box.Intersects(wrapped, y, dim)) continue;
                count++;
                if (visible is null) continue;
                var tile = new PlacedTile(new TileId(z, wrapped, y), x);
                if (!split || (x >= ix0 && x <= ix1 && y >= iy0 && y <= iy1 && inner.Intersects(x, y))) visible.Add(tile);
                else ring!.Add(tile);
            }
        }
        return count;
    }

    // Loaded visible tiles draw; a pending tile borrows its loaded
    // children and its nearest loaded ancestor (one draw per ancestor);
    // a failed tile draws nothing.
    private static void BuildDrawList(TileSelection sel, ChartTileSource source, Func<TileId, TileState> stateOf)
    {
        var set = sel.DrawSet;
        int floor = Math.Max(0, source.MinZoom);
        foreach (var t in sel.Visible)
        {
            var state = stateOf(t.Id);
            if (state == TileState.Loaded)
            {
                set.Add(t);
                continue;
            }
            if (state == TileState.Failed) continue;
            if (t.Id.Z < source.MaxNativeZoom && t.Id.Z < MaxTileZoom)
            {
                int cz = t.Id.Z + 1;
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    var child = new PlacedTile(new TileId(cz, t.Id.X * 2 + dx, t.Id.Y * 2 + dy), t.UnwrappedX * 2 + dx);
                    if (stateOf(child.Id) == TileState.Loaded) set.Add(child);
                }
            }
            // Children may cover only part of the tile, so the ancestor
            // still goes underneath them.
            var cur = t;
            for (int level = 1; level <= MaxFallbackLevels && cur.Id.Z - 1 >= floor; level++)
            {
                // Arithmetic shift floors negative unwrapped X too.
                cur = new PlacedTile(cur.Id.Parent(), cur.UnwrappedX >> 1);
                if (stateOf(cur.Id) == TileState.Loaded)
                {
                    set.Add(cur);
                    break;
                }
            }
        }
        var draw = sel.DrawBuffer;
        foreach (var t in set) draw.Add(t);
        draw.Sort(DrawOrder);
    }

    // Lower zoom underneath; within a zoom any stable order. A cached
    // Comparison: List.Sort(IComparer) wraps the comparer in a new
    // delegate on every call.
    private static readonly Comparison<PlacedTile> DrawOrder = static (a, b) =>
        a.Id.Z != b.Id.Z ? a.Id.Z.CompareTo(b.Id.Z)
        : a.Id.Y != b.Id.Y ? a.Id.Y.CompareTo(b.Id.Y)
        : a.UnwrappedX.CompareTo(b.UnwrappedX);

    // Same acceptance rule as chartBoundsBoxes in geoMath.js.
    private static bool IsValidBounds(GeoBounds b) =>
        double.IsFinite(b.West) && double.IsFinite(b.South) && double.IsFinite(b.East) && double.IsFinite(b.North)
        && b.South >= -90 && b.North <= 90 && b.South <= b.North
        && Math.Abs(b.West) <= 540 && Math.Abs(b.East) <= 540;

    // The viewport rectangle (grown by `growPx` on every side) in tile
    // units, with its four separating axes precomputed once per covering.
    // Rounding errs towards keeping a tile: a tile that only touches a
    // rotated edge costs one request, a tile dropped by rounding is a hole
    // in the chart.
    private readonly struct SatQuad
    {
        public readonly double MinX, MaxX, MinY, MaxY;
        private readonly Axis _a0, _a1, _a2, _a3;

        private SatQuad(WorldPoint p0, WorldPoint p1, WorldPoint p2, WorldPoint p3)
        {
            MinX = Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X));
            MaxX = Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X));
            MinY = Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y));
            MaxY = Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y));
            _a0 = new Axis(p0, p1, p0, p1, p2, p3);
            _a1 = new Axis(p1, p2, p0, p1, p2, p3);
            _a2 = new Axis(p2, p3, p0, p1, p2, p3);
            _a3 = new Axis(p3, p0, p0, p1, p2, p3);
        }

        public static SatQuad Of(MapCamera camera, int dim, double growPx)
        {
            double w = camera.ViewportWidth, h = camera.ViewportHeight;
            return new SatQuad(
                Tile(camera, -growPx, -growPx, dim),
                Tile(camera, w + growPx, -growPx, dim),
                Tile(camera, w + growPx, h + growPx, dim),
                Tile(camera, -growPx, h + growPx, dim));
        }

        private static WorldPoint Tile(MapCamera camera, double sx, double sy, int dim)
        {
            var p = camera.ScreenToWorld(new ScreenPoint(sx, sy));
            return new WorldPoint(p.X * dim, p.Y * dim);
        }

        // The square's own axes are the coordinate axes, which the caller's
        // bounding-box loop already satisfies, so only the polygon's edge
        // normals remain.
        public bool Intersects(int x, int y) =>
            !_a0.Separates(x, y) && !_a1.Separates(x, y) && !_a2.Separates(x, y) && !_a3.Separates(x, y);
    }

    // One edge normal of the quad with the quad's projection interval on
    // it and the unit square's corner offsets along it.
    private readonly struct Axis
    {
        private readonly double _nx, _ny, _lo, _hi, _sqLo, _sqHi;

        public Axis(WorldPoint a, WorldPoint b, WorldPoint p0, WorldPoint p1, WorldPoint p2, WorldPoint p3)
        {
            _nx = -(b.Y - a.Y);
            _ny = b.X - a.X;
            double d0 = p0.X * _nx + p0.Y * _ny, d1 = p1.X * _nx + p1.Y * _ny;
            double d2 = p2.X * _nx + p2.Y * _ny, d3 = p3.X * _nx + p3.Y * _ny;
            // Tolerance of 1e-7 tile along the unnormalised normal.
            double eps = SatTolerance * Math.Sqrt(_nx * _nx + _ny * _ny);
            _lo = Math.Min(Math.Min(d0, d1), Math.Min(d2, d3)) - eps;
            _hi = Math.Max(Math.Max(d0, d1), Math.Max(d2, d3)) + eps;
            _sqLo = Math.Min(0, _nx) + Math.Min(0, _ny);
            _sqHi = Math.Max(0, _nx) + Math.Max(0, _ny);
        }

        public bool Separates(int x, int y)
        {
            double d = x * _nx + y * _ny;
            return d + _sqHi < _lo || d + _sqLo > _hi;
        }
    }

    // Chart bounds as one box in tile units, X unwrapped so an
    // antimeridian chart is one interval. Example: West 170, East -170
    // gives the box from lon 170 to lon 190.
    private readonly struct BoundsBox
    {
        private readonly double _x0, _y0, _x1, _y1;

        private BoundsBox(double x0, double y0, double x1, double y1)
        {
            _x0 = x0;
            _y0 = y0;
            _x1 = x1;
            _y1 = y1;
        }

        public static BoundsBox Of(GeoBounds b, int dim)
        {
            double east = b.West <= b.East ? b.East : b.East + 360.0;
            var nw = Projection.ToWorld(b.North, b.West);
            var se = Projection.ToWorld(b.South, east);
            return new BoundsBox(nw.X * dim, nw.Y * dim, se.X * dim, se.Y * dim);
        }

        public bool Intersects(int wrappedX, int y, int dim)
        {
            if (!(y + 1 > _y0 && y < _y1)) return false;
            // The box may sit up to a world and a half off 0..dim (|lon| <= 540),
            // so test the tile in the neighbouring world copies too.
            for (int k = -2; k <= 2; k++)
            {
                double tx = wrappedX + (double)k * dim;
                if (tx + 1 > _x0 && tx < _x1) return true;
            }
            return false;
        }
    }
}

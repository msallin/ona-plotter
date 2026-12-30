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
/// <para><b>Tile zoom.</b> <c>round(zoom)</c> with halves rounding up (so
/// zoom 17.5 draws z18 tiles at 0.71x), clamped to the chart's native
/// maximum. Between native and <see cref="ChartTileSource.MaxZoom"/> the
/// native tiles are stretched (overzoom); a rounded zoom outside
/// <c>MinZoom..MaxZoom</c> hides the chart. A source of tiles made for
/// 512 CSS px takes the zoom below (<see cref="ChartTileSource.ZoomOffset"/>).</para>
///
/// <para><b>Holes.</b> A source with <see cref="MissingTile.Coarser"/> has
/// tiles missing, and gaps in those it has. So under every tile of the view,
/// whatever its state, lies the nearest coarser one there is, and as long as
/// that has gaps itself (<see cref="TileState.Gapped"/>) the next one too, down
/// to the source's first zoom. Until they are here the selection asks for them
/// (<see cref="TileSelection.Coarser"/>), one level at a time, past those the
/// server does not have and those that stalled.</para>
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
    /// ancestor from, except in one that has it under every tile
    /// (<see cref="ChartTileSource.Missing"/>). Five levels is a 32x stretch:
    /// blurry but it keeps a coastline on screen instead of a hole while tiles
    /// load.</summary>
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

    /// <summary>The zoom level a camera zoom counts as, half rounding up: the
    /// one whose tiles are drawn, so whatever speaks of the drawn zoom asks
    /// here.</summary>
    public static double WholeZoom(double cameraZoom) => Math.Floor(cameraZoom + 0.5);

    /// <summary>
    /// Tile zoom for a camera zoom, or null when the chart is hidden there.
    /// The rounded zoom, with the source's offset, must lie in
    /// <c>MinZoom..MaxZoom</c>, and is then clamped to the native maximum.
    /// Example (native 18, upscale 2): zoom 19.7 rounds to 20 and draws z18
    /// tiles at 3.2x; zoom 20.5 rounds to 21 and hides. With offset -1, zoom 9.4
    /// draws z8 tiles.
    /// </summary>
    public static int? TileZoomFor(double cameraZoom, ChartTileSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!double.IsFinite(cameraZoom)) return null;
        double rounded = WholeZoom(cameraZoom) + source.ZoomOffset;
        if (rounded < source.MinZoom || rounded > source.MaxZoom) return null;
        int z = (int)Math.Min(rounded, source.MaxNativeZoom);
        return Math.Clamp(z, 0, MaxTileZoom);
    }

    // Selects the tiles one chart needs into `into`: the visible ones, `rings`
    // rings around them, and the draw list. Nothing is selected while the
    // camera is not visible, or when it would take more than MaxCandidates.
    //
    // `stateOf` reports each tile's residency (the host's view of the
    // TileCache and failed requests); it decides the draw list and which coarser
    // tiles are asked for, never the visible set and the rings. Pass a delegate
    // created once, not a fresh lambda per frame.
    //
    // Returns whether the selection was replaced. With `keepIfSameTiles` it is
    // not when the tile zoom and the tiles are the same as before: the draw
    // list follows from those and their states, so it still holds as long as
    // the caller knows that no state changed.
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
        into.CommitNext(z, source.FallbackLevels);
        if (z is not null) BuildDrawList(into, source, stateOf);
        return true;
    }

    /// <summary>
    /// The number of tiles at zoom <paramref name="z"/> intersecting the
    /// viewport grown by <paramref name="rings"/> tile widths on every side,
    /// inside the chart's bounds when <paramref name="source"/> has any, each
    /// world copy counted, without allocating: what
    /// <see cref="TileBudget.RingsFor"/> prices each ring count with. Returns -1 when the covering would exceed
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
    internal static int Cover(MapCamera camera, int z, int rings, ChartTileSource? source,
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
        // tile, exactly as a covering of the bare viewport leaves it out.
        int ix0 = (int)Math.Floor(inner.MinX), ix1 = (int)Math.Ceiling(inner.MaxX) - 1;
        int iy0 = (int)Math.Floor(inner.MinY), iy1 = (int)Math.Ceiling(inner.MaxY) - 1;
        var corners = source?.WorldBounds;
        bool bounded = corners is not null;
        var box = corners is { } c ? new BoundsBox(c.NorthWest, c.SouthEast, dim) : default;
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

    // Loaded visible tiles draw; a pending tile borrows its loaded children
    // and its nearest loaded ancestor (one draw per ancestor); a failed one
    // draws nothing. With MissingTile.Coarser a failed one borrows like a
    // pending one, and the ancestor lies under a loaded one too.
    private static void BuildDrawList(TileSelection sel, ChartTileSource source, Func<TileId, TileState> stateOf)
    {
        var set = sel.DrawSet;
        int floor = Math.Max(0, source.MinZoom);
        bool fillsHoles = source.Missing == MissingTile.Coarser;
        foreach (var t in sel.Visible)
        {
            var state = stateOf(t.Id);
            bool isHere = IsHere(state);
            if (isHere) set.Add(t);
            if (!fillsHoles && (isHere || state == TileState.Failed))
            {
                if (isHere) sel.Shown++;
                continue;
            }
            if (!isHere && t.Id.Z < source.MaxNativeZoom && t.Id.Z < MaxTileZoom)
            {
                int cz = t.Id.Z + 1;
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    var child = new PlacedTile(new TileId(cz, t.Id.X * 2 + dx, t.Id.Y * 2 + dy), t.UnwrappedX * 2 + dx);
                    if (IsHere(stateOf(child.Id))) set.Add(child);
                }
            }
            // Children may cover only part of the tile, so the ancestor
            // still goes underneath them.
            var ground = AddGround(sel, source, stateOf, t, floor);
            if (isHere ? ground != Ground.Awaited : state == TileState.Failed && ground == Ground.Here) sel.Shown++;
        }
        var draw = sel.DrawBuffer;
        foreach (var t in set) draw.Add(t);
        draw.Sort(DrawOrder);
    }

    private static bool IsHere(TileState state) => state is TileState.Loaded or TileState.Gapped;

    // What lies under a tile: all there is, none as the server has none, or
    // some of it may still come.
    private enum Ground { Here, None, Awaited }

    // Draws the nearest loaded ancestor of a tile. Where holes are filled that
    // is the nearest without gaps, with those that have some on the way to it,
    // and it notes the ancestors on the way that are not here: those that
    // failed or stalled, which must be remembered, and the first that is
    // pending, to be asked for.
    private static Ground AddGround(TileSelection sel, ChartTileSource source, Func<TileId, TileState> stateOf,
        PlacedTile tile, int floor)
    {
        bool fillsHoles = source.Missing == MissingTile.Coarser, asks = fillsHoles;
        bool isAny = false, isAwaited = false;
        int last = Math.Max(floor, tile.Id.Z - source.FallbackLevels);
        while (tile.Id.Z > last)
        {
            // Arithmetic shift floors negative unwrapped X too.
            tile = new PlacedTile(tile.Id.Parent(), tile.UnwrappedX >> 1);
            var state = stateOf(tile.Id);
            if (IsHere(state))
            {
                sel.DrawSet.Add(tile);
                isAny = true;
            }
            if (state == TileState.Loaded || (state == TileState.Gapped && !fillsHoles)) return Ground.Here;
            isAwaited |= state is TileState.Pending or TileState.Stalled;
            if (asks && state != TileState.Gapped) sel.AddCoarser(tile);
            asks &= state != TileState.Pending;
        }
        return isAwaited ? Ground.Awaited : isAny ? Ground.Here : Ground.None;
    }

    // Lower zoom underneath; within a zoom any stable order. A cached
    // Comparison: List.Sort(IComparer) wraps the comparer in a new
    // delegate on every call.
    private static readonly Comparison<PlacedTile> DrawOrder = static (a, b) =>
        a.Id.Z != b.Id.Z ? a.Id.Z.CompareTo(b.Id.Z)
        : a.Id.Y != b.Id.Y ? a.Id.Y.CompareTo(b.Id.Y)
        : a.UnwrappedX.CompareTo(b.UnwrappedX);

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

    // ChartTileSource.WorldBounds in tile units.
    private readonly struct BoundsBox
    {
        private readonly double _x0, _y0, _x1, _y1;

        public BoundsBox(WorldPoint northWest, WorldPoint southEast, int dim)
        {
            _x0 = northWest.X * dim;
            _y0 = northWest.Y * dim;
            _x1 = southEast.X * dim;
            _y1 = southEast.Y * dim;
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

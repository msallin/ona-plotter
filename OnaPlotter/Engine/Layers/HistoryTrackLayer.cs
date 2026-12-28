using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The History page's trip segments: one batch per segment in
/// the <see cref="SceneSlot.Tracks"/> slot (moving: 3.5 px at
/// 0.9; stationary line: 2.5 px at 0.55 dashed 4 4; stationary dot: a
/// 5 px circle marker, stroke 1, fill at 0.6, with a 1 px edge of the
/// theme's line casing around it where there is one), and their hit test behind
/// hover tooltips and segment taps (<see cref="IHitSource"/>: a segment is a
/// line of its drawn width, a dot a single point of its drawn diameter).
/// <para>Geometry is kept in world units (<see cref="Polylines"/>' one
/// storage, a <see cref="WorldPoint"/> array), unwrapped point to point and
/// next to the camera at render, so it is projected once per render, and
/// re-based when the camera moves by whole worlds.</para>
/// </summary>
internal sealed class HistoryTrackLayer : IHitSource
{
    public const float MovingWidthPx = 3.5f;
    public const double MovingOpacity = 0.9;
    public const float StationaryWidthPx = 2.5f;
    public const double StationaryOpacity = 0.55;
    public const float StationaryDashPx = 4;
    public const float StationaryGapPx = 4;
    public const double DotRadiusPx = 5;
    public const double DotStrokePx = 1;
    public const double DotFillOpacity = 0.6;

    internal sealed class Segment
    {
        public required int Index;
        public required string Tooltip;
        public required double?[]? Depths;
        public required Unit DepthUnit;
        public required WorldPoint[] World;
        public required WorldPoint Min;
        public required WorldPoint Max;
        public required bool IsDot;
        public required float WidthPx;
        public required float DashPx;
        public required string ColorCss;
        public Rgba Color;
        /// <summary>A dot's sprite and its edge's, which keep their look
        /// until the atlas has a theme's new one.</summary>
        public AtlasSprite? Sprite, Edge;
        /// <summary>Whether the theme cases lines, so the dot has its edge.</summary>
        public bool HasEdge;
        public required BatchHandle Batch;
        public required int Order;

        /// <summary>Half the drawn width: the dot's radius with half its
        /// stroke, or half the line.</summary>
        public double HalfWidthPx => IsDot ? DotRadiusPx + DotStrokePx / 2 : WidthPx / 2.0;
    }

    private const string Casing = "var(--map-casing, transparent)";

    private readonly List<Segment> _segments = [];
    private float[] _scratch = new float[256];

    /// <summary>Replaces every segment. Colours come resolved
    /// (<paramref name="resolveColor"/>, the live theme); orders start at
    /// <paramref name="firstOrder"/> in payload order, so later segments
    /// paint on top. Returns the next free order.</summary>
    public int Render(SceneBuffers scene, SpriteAtlas atlas, IReadOnlyList<HistorySegmentRender.SegmentPayload> payload,
        Func<string, Rgba> resolveColor, MapCamera camera, int firstOrder)
    {
        Clear(scene);
        var casing = resolveColor(Casing);
        int order = firstOrder;
        foreach (var s in payload)
        {
            if (s.Coords is not { Length: > 0 }) continue;
            var world = new WorldPoint[s.Coords.Length];
            for (int i = 0; i < s.Coords.Length; i++)
            {
                var p = Projection.ToWorld(s.Coords[i][0], s.Coords[i][1]);
                // The first fix in the world copy on screen (zoomed out and
                // turned, not always the one nearest the centre on X), every
                // next one continuing from the one before.
                world[i] = i == 0 ? WorldWrap.NearView(p, camera) : new WorldPoint(WorldWrap.Continue(p.X, world[i - 1].X), p.Y);
            }
            var (min, max) = Polylines.Bounds(world);
            bool dot = s.Style == HistorySegmentRender.StyleStationaryDot;
            bool stationary = s.Style == HistorySegmentRender.StyleStationaryLine;
            if (dot)
            {
                // The dwell is marked at its middle fix.
                int mid = s.Coords.Length / 2;
                world = [world[mid]];
                min = max = world[0];
            }
            var segment = new Segment
            {
                Index = s.Index,
                Tooltip = s.Tooltip,
                Depths = s.Depths,
                DepthUnit = s.DepthUnit,
                World = world,
                Min = min,
                Max = max,
                IsDot = dot,
                WidthPx = dot ? 0 : stationary ? StationaryWidthPx : MovingWidthPx,
                DashPx = stationary ? StationaryDashPx : 0,
                ColorCss = s.Color,
                Batch = scene.Create(SceneSlot.Tracks, dot ? BatchKind.TexturedQuads : BatchKind.Lines),
                Order = order++,
            };
            Paint(segment, atlas, resolveColor(segment.ColorCss), casing);
            _segments.Add(segment);
        }
        return order;
    }

    /// <summary>Gives every segment its colour again, after a theme change;
    /// the next <see cref="Write"/> draws it.</summary>
    public void Recolor(SpriteAtlas atlas, Func<string, Rgba> resolveColor)
    {
        var casing = resolveColor(Casing);
        foreach (var s in _segments) Paint(s, atlas, resolveColor(s.ColorCss), casing);
    }

    private static void Paint(Segment s, SpriteAtlas atlas, Rgba color, Rgba casing)
    {
        if (!s.IsDot)
        {
            s.Color = color.WithOpacity(s.DashPx > 0 ? StationaryOpacity : MovingOpacity);
            return;
        }
        s.Color = color;
        (s.Sprite ??= new AtlasSprite(atlas)).Ask(new SpriteSpec(SpriteShape.Circle, 2 * DotRadiusPx, DotStrokePx,
            color.WithOpacity(DotFillOpacity), color));
        s.HasEdge = casing.A > 0;
        if (s.HasEdge)
        {
            (s.Edge ??= new AtlasSprite(atlas)).Ask(new SpriteSpec(SpriteShape.Circle,
                2 * (DotRadiusPx + DotStrokePx), DotStrokePx, Rgba.Transparent, casing));
        }
    }

    /// <summary>Writes every segment's batch (after a render, a re-base or
    /// an atlas rebuild).</summary>
    public void Write(SceneBuffers scene)
    {
        foreach (var s in _segments)
        {
            var origin = s.World[0];
            if (s.IsDot)
            {
                var rect = s.Sprite!.Rect;
                if (rect.IsEmpty)
                {
                    scene.Remove(s.Batch);
                    continue;
                }
                int quads = 0;
                if (s.HasEdge && s.Edge!.Rect is { IsEmpty: false } edge)
                    QuadRecord.WriteSprite(_scratch.AsSpan(QuadRecord.Floats * quads++), 0, 0, edge, 0, 0, 0, northUp: false, Rgba.White);
                QuadRecord.WriteSprite(_scratch.AsSpan(QuadRecord.Floats * quads++), 0, 0, rect, 0, 0, 0, northUp: false, Rgba.White);
                scene.Set(s.Batch, origin, _scratch.AsSpan(0, quads * QuadRecord.Floats), s.Order);
                continue;
            }
            int need = (s.World.Length - 1) * LineRecord.Floats;
            Buffers.EnsureCapacityDiscarding(ref _scratch, need);
            int n = Polylines.WriteRecords(s.World, origin, s.WidthPx, s.DashPx, s.DashPx > 0 ? StationaryGapPx : 0, s.Color, _scratch);
            scene.Set(s.Batch, origin, _scratch.AsSpan(0, n * LineRecord.Floats), s.Order);
        }
    }

    /// <summary>Shows the segments the viewport touches and hides the rest
    /// (<see cref="SceneBuffers.Show"/>), after a write or a camera
    /// change.</summary>
    public void Cull(SceneBuffers scene, MapCamera camera)
    {
        var view = new ViewBox(camera);
        // One px more: the smoothed edge.
        foreach (var s in _segments) scene.Show(s.Batch, view.Touches(s.Min, s.Max, s.HalfWidthPx + 1));
    }

    /// <summary>Moves every segment by whole worlds (the camera re-based).</summary>
    public void Shift(double worlds)
    {
        foreach (var s in _segments)
        {
            for (int i = 0; i < s.World.Length; i++) s.World[i] = new WorldPoint(s.World[i].X - worlds, s.World[i].Y);
            s.Min = new WorldPoint(s.Min.X - worlds, s.Min.Y);
            s.Max = new WorldPoint(s.Max.X - worlds, s.Max.Y);
        }
    }

    public void Clear(SceneBuffers scene)
    {
        foreach (var s in _segments) scene.Destroy(s.Batch);
        _segments.Clear();
    }

    /// <summary>The bounds of every segment, or false with none.</summary>
    public bool TryBounds(out WorldPoint min, out WorldPoint max)
    {
        min = new WorldPoint(double.PositiveInfinity, double.PositiveInfinity);
        max = new WorldPoint(double.NegativeInfinity, double.NegativeInfinity);
        foreach (var s in _segments)
        {
            min = new WorldPoint(Math.Min(min.X, s.Min.X), Math.Min(min.Y, s.Min.Y));
            max = new WorldPoint(Math.Max(max.X, s.Max.X), Math.Max(max.Y, s.Max.Y));
        }
        return _segments.Count > 0;
    }

    /// <summary>The bounds of the segment with payload index
    /// <paramref name="index"/>.</summary>
    public bool TryBoundsOf(int index, out WorldPoint min, out WorldPoint max)
    {
        foreach (var s in _segments)
        {
            if (s.Index != index) continue;
            min = s.Min;
            max = s.Max;
            return true;
        }
        min = max = default;
        return false;
    }

    /// <summary>
    /// Offers every segment near the query: each is rejected by its box
    /// (grown by the query's reach) first, so a hover far from the track
    /// costs one box test per segment. The key is the segment's
    /// place in the track, so a later one ranks above an earlier
    /// one at equal distance, as it is painted.
    /// </summary>
    public void Test(HitTester tester)
    {
        double scale = tester.Camera.Scale;
        var pw = tester.World;
        for (int i = 0; i < _segments.Count; i++)
        {
            var s = _segments[i];
            double half = s.HalfWidthPx;
            double reachWorld = tester.ReachPx(half) / scale;
            if (pw.X < s.Min.X - reachWorld || pw.X > s.Max.X + reachWorld
                || pw.Y < s.Min.Y - reachWorld || pw.Y > s.Max.Y + reachWorld) continue;
            tester.TestPolyline(new HitTarget(SceneSlot.Tracks, s.Order, s.Batch, i), s.World, (float)(2 * half));
        }
    }

    /// <summary>
    /// The segment a hit names, and its fix nearest to the query point: the
    /// nearer end of the segment the hit was nearest (the line under the
    /// pointer), -1 for a dot. False when the hit is not one of this layer's.
    /// </summary>
    public bool TryResolve(in HitResult hit, HitTester tester, out Segment segment, out int point)
    {
        segment = null!;
        point = -1;
        long key = hit.Target.Key;
        if (!hit.IsHit || key < 0 || key >= _segments.Count || _segments[(int)key].Batch != hit.Target.Batch) return false;
        segment = _segments[(int)key];
        if (segment.IsDot) return true;
        if (hit.Segment < 0)
        {
            point = 0;
            return true;
        }
        var pw = tester.World;
        var a = segment.World[hit.Segment];
        var b = segment.World[hit.Segment + 1];
        point = Distance2(pw, a) <= Distance2(pw, b) ? hit.Segment : hit.Segment + 1;
        return true;
    }

    // Squared world distance, the point's X taken next to the touch.
    private static double Distance2(WorldPoint touch, WorldPoint p)
    {
        double dx = Projection.UnwrapNear(p.X, touch.X) - touch.X, dy = p.Y - touch.Y;
        return dx * dx + dy * dy;
    }

    /// <summary>The tooltip of a hit: the segment's own, plus a "Depth
    /// here" line when it carries a depth at that point.
    /// Example: "&lt;b&gt;Trip&lt;/b&gt;" with 3.14 m at the point gives
    /// "&lt;b&gt;Trip&lt;/b&gt;&lt;br&gt;Depth here: 3.1 m".</summary>
    public static string TooltipAt(Segment s, int point)
    {
        if (s.Depths is null || point < 0 || point >= s.Depths.Length || s.Depths[point] is not { } depth
            || !double.IsFinite(depth))
            return s.Tooltip;
        return $"{s.Tooltip}<br>Depth here: {s.DepthUnit.Text(depth)} {s.DepthUnit.Symbol}";
    }
}

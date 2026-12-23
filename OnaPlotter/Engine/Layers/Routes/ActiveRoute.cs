using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Routes;

/// <summary>
/// The active route as drawn (<c>activeRouteLayer.js</c>), in
/// <c>--map-bearing</c>: the legs already passed, 2 px at 0.5 dotted 2 6;
/// the current leg and the ones after it, 3 px solid at 0.8; a dot per
/// waypoint, radius 5, or 3 at 0.35 with a slate fill once passed; and at
/// the next waypoint the pulse (<see cref="DestinationPulseMarker"/>)
/// instead of a dot. While a Stop Navigation is pending lines and dots are
/// at <see cref="OwnShipLines.StoppingOpacity"/>, the pulse as it was.
/// </summary>
internal sealed class ActiveRoute : IDisposable
{
    public const int PassedOrder = 10;
    public const int PlannedOrder = 11;
    public const int DotOrder = 12;

    /// <summary>The next waypoint's pulse in <see cref="SceneSlot.Icons"/>:
    /// above the waypoints, the AIS targets and the course line's pulse,
    /// under the own boat.</summary>
    public const int NextOrder = 850;

    public const float PassedWidthPx = 2;
    public const float PassedDashPx = 2;
    public const float PassedGapPx = 6;
    public const double PassedOpacity = 0.5;
    public const float PlannedWidthPx = 3;
    public const double PlannedOpacity = 0.8;
    public const double DotRadiusPx = 5;
    public const double DotStrokePx = 1.5;
    public const double PassedDotRadiusPx = 3;
    public const double PassedDotStrokePx = 1;
    public const double PassedDotOpacity = 0.35;

    /// <summary>The largest target about a waypoint: half the line's, so a
    /// tap near the line still opens the route's popup and only one on the
    /// waypoint skips to it.</summary>
    public const double MaxDiscRadiusPx = SavedRoutes.HitWidthPx / 2;

    // The line's key in the planned batch, which stands for the whole route.
    private const long LineKey = 0;

    private readonly SceneBuffers _scene;
    private readonly DestinationPulseMarker _pulse;
    private float[] _records = [];
    // Where the pulse last went: the same destination drawn again, also after
    // the route was off the chart for a while, does not ping again.
    private string? _pingedRoute;
    private int _pingedNext;
    private WorldPoint _pingedAt;
    private readonly AtlasSprite _dotSprite;
    private readonly AtlasSprite _passedSprite;
    private bool _disposed;

    public ActiveRoute(GlEngineHost host)
    {
        _scene = host.Scene;
        _dotSprite = new AtlasSprite(host.Atlas);
        _passedSprite = new AtlasSprite(host.Atlas);
        Passed = _scene.Create(SceneSlot.Routes, BatchKind.Lines);
        Planned = _scene.Create(SceneSlot.Routes, BatchKind.Lines);
        Dots = _scene.Create(SceneSlot.Routes, BatchKind.TexturedQuads);
        _pulse = new DestinationPulseMarker(host, NextOrder);
    }

    public BatchHandle Passed { get; }
    public BatchHandle Planned { get; }
    public BatchHandle Dots { get; }
    public BatchHandle Pulse => _pulse.Batch;

    public RouteShape Shape { get; } = new();

    /// <summary>Whether a route is drawn: set, with a leg, and not taken off
    /// since.</summary>
    public bool IsDrawn { get; private set; }

    /// <summary>The next waypoint's index.</summary>
    public int Next { get; private set; }

    /// <summary>The route resource, or empty for a course without one: it
    /// has nothing to skip in, deactivate, edit or delete.</summary>
    public string RouteId { get; private set; } = "";

    public string? Name { get; private set; }
    public double TotalNm { get; private set; }
    public bool Stopping { get; private set; }

    /// <summary>Where the next waypoint is; meaningful while
    /// <see cref="IsDrawn"/>.</summary>
    public WorldPoint NextWorld => Shape.World[Next];

    /// <summary><see cref="NextWorld"/> in the world copy the route is drawn
    /// in.</summary>
    public WorldPoint NextDrawn => Shape.Drawn(Next);

    /// <summary>What a <see cref="Set"/> changed.</summary>
    [Flags]
    internal enum Change
    {
        None = 0,
        /// <summary>Lines and dots: the points, the progress or the dim.</summary>
        Drawing = 1,
        /// <summary>The next waypoint: another place, index or route.</summary>
        Next = 2,
        /// <summary>A point is no position: nothing is drawn.</summary>
        Invalid = 4,
        /// <summary>What the route is called or how long it is.</summary>
        Text = 8,
    }

    public Change Set(double[][]? coords, int next, string? routeId, string? name, double totalNm, bool stopping)
    {
        bool was = IsDrawn;
        var shape = Shape.Set(coords);
        if (Shape.Count < 2)
        {
            Remove();
            return (was ? Change.Drawing : 0) | (shape == RouteShapeResult.Invalid ? Change.Invalid : 0);
        }
        next = Math.Clamp(next, 0, Shape.Count - 1);
        routeId ??= "";
        if (!double.IsFinite(totalNm)) totalNm = 0;
        var change = Change.None;
        if (!was || shape == RouteShapeResult.Changed || next != Next || stopping != Stopping) change |= Change.Drawing;
        if (next != _pingedNext || Shape.World[next] != _pingedAt || !string.Equals(routeId, _pingedRoute, StringComparison.Ordinal))
            change |= Change.Next;
        if (!string.Equals(name, Name, StringComparison.Ordinal) || totalNm != TotalNm
            || !string.Equals(routeId, RouteId, StringComparison.Ordinal)) change |= Change.Text;
        IsDrawn = true;
        Next = next;
        RouteId = routeId;
        Name = name;
        TotalNm = totalNm;
        Stopping = stopping;
        if ((change & Change.Next) == 0) return change;
        (_pingedRoute, _pingedNext, _pingedAt) = (routeId, next, Shape.World[next]);
        _pulse.Start();
        return change;
    }

    /// <summary>Dims or restores the drawn route; false when it is so already
    /// or none is drawn.</summary>
    public bool SetStopping(bool stopping)
    {
        if (!IsDrawn || stopping == Stopping) return false;
        Stopping = stopping;
        return true;
    }

    /// <summary>Takes the drawing off; false when there is none.</summary>
    public bool Remove()
    {
        Shape.Clear();
        if (!IsDrawn) return false;
        IsDrawn = false;
        RouteId = "";
        Name = null;
        _pulse.Invalidate();
        return true;
    }

    /// <summary>Asks the atlas for the dots in these colours.</summary>
    public void SetColors(Rgba bearing, Rgba passedFill)
    {
        _dotSprite.Ask(new SpriteSpec(SpriteShape.Circle, 2 * DotRadiusPx, DotStrokePx, bearing, bearing));
        _passedSprite.Ask(new SpriteSpec(SpriteShape.Circle, 2 * PassedDotRadiusPx, PassedDotStrokePx, passedFill, bearing));
        _pulse.SetColor(bearing);
    }

    /// <summary>The pulse's origin or sprites changed.</summary>
    public void InvalidatePulse() => _pulse.Invalidate();

    public void WritePulse(double t, WorldPoint origin) => _pulse.Write(t, IsDrawn ? NextDrawn : null, 1, origin);

    public void Write(WorldPoint origin, Rgba bearing)
    {
        if (!IsDrawn)
        {
            _scene.Remove(Passed);
            _scene.Remove(Planned);
            _scene.Remove(Dots);
            return;
        }
        var world = Shape.World;
        int floats = world.Length * Math.Max(LineRecord.Floats, QuadRecord.Floats);
        if (_records.Length < floats) _records = new float[floats];
        var o = new WorldPoint(origin.X - Shape.Shift, origin.Y);
        // The two share the last waypoint reached, so the dotted and the solid
        // line meet; the current leg is solid.
        int reached = Math.Max(0, Next - 1);
        WriteLine(Passed, world[..(reached + 1)], o, origin, PassedOrder, PassedWidthPx, PassedDashPx, PassedGapPx,
            bearing.WithOpacity(Stopping ? OwnShipLines.StoppingOpacity : PassedOpacity));
        WriteLine(Planned, world[reached..], o, origin, PlannedOrder, PlannedWidthPx, 0, 0,
            bearing.WithOpacity(Stopping ? OwnShipLines.StoppingOpacity : PlannedOpacity));
        WriteDots(world, o, origin);
    }

    private void WriteLine(BatchHandle batch, ReadOnlySpan<WorldPoint> world, WorldPoint shifted, WorldPoint origin, int order,
        float widthPx, float dashPx, float gapPx, Rgba color)
    {
        int n = Polylines.WriteRecords(world, shifted, widthPx, dashPx, gapPx, color, _records);
        if (n > 0) _scene.Set(batch, origin, _records.AsSpan(0, n * LineRecord.Floats), order);
        else _scene.Remove(batch);
    }

    private void WriteDots(ReadOnlySpan<WorldPoint> world, WorldPoint shifted, WorldPoint origin)
    {
        var ahead = _dotSprite.Rect;
        var passed = _passedSprite.Rect;
        var aheadTint = Rgba.White.WithOpacity(Stopping ? OwnShipLines.StoppingOpacity : 1);
        var passedTint = Rgba.White.WithOpacity(Stopping ? OwnShipLines.StoppingOpacity : PassedDotOpacity);
        int n = 0;
        for (int i = 0; i < world.Length; i++)
        {
            var rect = i < Next ? passed : ahead;
            // The next waypoint has the pulse; a sprite not built yet comes
            // with the atlas's next version.
            if (i == Next || rect.IsEmpty) continue;
            QuadRecord.WriteSprite(_records.AsSpan(n++ * QuadRecord.Floats), (float)(world[i].X - shifted.X),
                (float)(world[i].Y - shifted.Y), rect, 0, 0, 0, northUp: false, i < Next ? passedTint : aheadTint);
        }
        if (n > 0) _scene.Set(Dots, origin, _records.AsSpan(0, n * QuadRecord.Floats), DotOrder);
        else _scene.Remove(Dots);
    }

    /// <summary>The next waypoint's marker, each other waypoint's disc and,
    /// with a route resource, the line. The marker and the discs reach as far
    /// as <see cref="DiscRadiusPx"/> says for a finger too: the line about
    /// them has its own touch target.</summary>
    public void Test(HitTester tester)
    {
        if (!IsDrawn) return;
        // The marker is no larger than a disc may be.
        if (!Shape.MayHit(tester, MaxDiscRadiusPx)) return;
        double scale = tester.Camera.Scale, shift = Shape.Shift;
        var world = Shape.World;
        var at = new WorldPoint(tester.World.X - shift, tester.World.Y);
        if (Within(at, NextWorld, DestinationPulse.DotRadiusPx / scale))
            TestDot(new HitTarget(SceneSlot.Icons, NextOrder, Pulse, Next), Next, DestinationPulse.DotRadiusPx);
        double most = MaxDiscRadiusPx / scale;
        for (int i = 0; i < world.Length; i++)
        {
            if (i == Next || !Within(at, world[i], most)) continue;
            double radius = DiscRadiusPx(i, scale);
            if (Within(at, world[i], radius / scale))
                TestDot(new HitTarget(SceneSlot.Routes, DotOrder, Dots, i), i, radius);
        }
        if (RouteId.Length > 0)
            tester.TestPlacedPolyline(new HitTarget(SceneSlot.Routes, PlannedOrder, Planned, LineKey), world, shift,
                SavedRoutes.HitWidthPx, PlannedWidthPx);

        // All of a target counts as on the waypoint, so it wins the tap from
        // the line it is on.
        void TestDot(in HitTarget target, int index, double radius) =>
            tester.TestPlacedPolyline(target, Shape.World.Slice(index, 1), shift, (float)(2 * radius), (float)(2 * radius));
    }

    /// <summary>
    /// The radius of waypoint <paramref name="index"/>'s target at
    /// <paramref name="scale"/> CSS px per world unit (<c>hitRadiusFor</c>):
    /// at most <see cref="MaxDiscRadiusPx"/>, at least its dot, and between
    /// them a third of the gap to its neighbours on the route (so a dense
    /// route keeps line to tap) and half the gap to any other waypoint (so a
    /// route coming back past one stacks no two targets). Worked out only for
    /// the waypoints a pointer is near, ending as soon as the dot is reached:
    /// no table to keep.
    /// </summary>
    internal double DiscRadiusPx(int index, double scale)
    {
        var world = Shape.World;
        double dot = index < Next ? PassedDotRadiusPx : DotRadiusPx;
        double limit = MaxDiscRadiusPx;
        if (index > 0) limit = Math.Min(limit, Gap(index - 1) / 3);
        if (index < world.Length - 1) limit = Math.Min(limit, Gap(index + 1) / 3);
        for (int j = 0; j < world.Length && limit > dot; j++)
            if (Math.Abs(j - index) > 1) limit = Math.Min(limit, Gap(j) / 2);
        return Math.Max(dot, limit);

        double Gap(int j) => double.Hypot(Shape.World[j].X - Shape.World[index].X, Shape.World[j].Y - Shape.World[index].Y) * scale;
    }

    private static bool Within(WorldPoint at, WorldPoint p, double reach)
    {
        double dx = p.X - at.X, dy = p.Y - at.Y;
        return dx * dx + dy * dy <= reach * reach;
    }

    public bool IsLine(in HitResult hit) => IsDrawn && hit.IsHit && hit.Target.Batch == Planned;

    /// <summary>The waypoint a hit landed on, the next one's marker
    /// included.</summary>
    public bool TryWaypoint(in HitResult hit, out int index)
    {
        index = (int)hit.Target.Key;
        return IsDrawn && hit.IsHit && (hit.Target.Batch == Dots || hit.Target.Batch == Pulse) && index < Shape.Count;
    }

    /// <summary>Destroys the batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scene.Destroy(Passed);
        _scene.Destroy(Planned);
        _scene.Destroy(Dots);
        _pulse.Dispose();
    }
}

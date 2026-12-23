using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Routes;

/// <summary>
/// The saved routes on the chart (<c>routeLayer.js</c>), all in two batches
/// of <see cref="SceneSlot.Routes"/>: the lines, 2.5 px at 0.8, and the
/// vertices, 9 px dots (Leaflet's radius 4 with a 1 px edge in the same
/// colour), both in <c>--ann-route</c>. A change rewrites both; a frame
/// writes nothing. A tap within 18 px of a line, or the touch floor, is on the
/// route whose line or vertex is nearest; the vertex has the tooltip.
/// </summary>
internal sealed class SavedRoutes : IDisposable
{
    public const int LineOrder = 0;
    public const int DotOrder = 1;
    public const float LineWidthPx = 2.5f;
    public const double LineOpacity = 0.8;
    public const float DotWidthPx = 9;

    /// <summary>A route line's target across (<c>routeLayer.js</c>'s
    /// invisible hit line), shared with the active route.</summary>
    public const float HitWidthPx = 36;

    private readonly SceneBuffers _scene;
    private readonly Dictionary<string, Route> _byId = new(StringComparer.Ordinal);
    // In the order they were added, which is the order they are drawn in.
    private readonly SortedList<long, Route> _byKey = [];
    private long _lastKey;
    private float[] _records = [];
    private bool _disposed;

    public SavedRoutes(SceneBuffers scene)
    {
        _scene = scene;
        Lines = scene.Create(SceneSlot.Routes, BatchKind.Lines);
        Dots = scene.Create(SceneSlot.Routes, BatchKind.Lines);
    }

    /// <summary>One saved route.</summary>
    internal sealed class Route(long key, string id)
    {
        public long Key => key;
        public string Id => id;
        public RouteShape Shape { get; } = new();
        public string? Name { get; private set; }
        public double TotalNm { get; private set; }
        private string?[]? PointLabels { get; set; }

        /// <summary>Takes what the popup and the tooltips say of it; true
        /// when that is something else than before.</summary>
        public bool Describe(string? name, double totalNm, string?[]? pointLabels)
        {
            if (!double.IsFinite(totalNm)) totalNm = 0;
            if (string.Equals(name, Name, StringComparison.Ordinal) && totalNm == TotalNm
                && pointLabels.AsSpan().SequenceEqual(PointLabels)) return false;
            (Name, TotalNm, PointLabels) = (name, totalNm, pointLabels);
            return true;
        }

        public string? PointLabel(int index) => PointLabels is { } l && index < l.Length ? l[index] : null;
    }

    public BatchHandle Lines { get; }
    public BatchHandle Dots { get; }

    private IList<Route> Routes => _byKey.Values;

    public bool TryGet(string id, out Route route) => _byId.TryGetValue(id, out route!);

    /// <summary>Adds the route, or changes the one held under its id.
    /// <see cref="RouteShapeResult.Invalid"/> takes it off the chart.
    /// <paramref name="described"/> says whether its name, length or point
    /// labels are other ones.</summary>
    public RouteShapeResult Put(string id, string? name, double[][]? coords, double totalNm, string?[]? pointLabels,
        out bool described)
    {
        described = false;
        bool added = !_byId.TryGetValue(id, out var route);
        if (added) route = new Route(++_lastKey, id);
        var shape = route!.Shape.Set(coords);
        if (shape == RouteShapeResult.Invalid)
        {
            if (!added) Remove(id);
            return shape;
        }
        if (added)
        {
            _byId.Add(id, route);
            _byKey.Add(route.Key, route);
            shape = RouteShapeResult.Changed;
        }
        described = route.Describe(name, totalNm, pointLabels);
        return shape;
    }

    public bool Remove(string id)
    {
        if (!_byId.Remove(id, out var route)) return false;
        _byKey.Remove(route.Key);
        return true;
    }

    /// <summary>Takes every route's world copy for <paramref name="camera"/>;
    /// true when one is another than before.</summary>
    public bool Place(MapCamera camera)
    {
        bool moved = false;
        for (int r = 0; r < Routes.Count; r++) moved |= Routes[r].Shape.Place(camera);
        return moved;
    }

    public void Write(WorldPoint origin, Rgba color)
    {
        int points = 0;
        for (int r = 0; r < Routes.Count; r++) points += Routes[r].Shape.Count;
        if (points == 0)
        {
            _scene.Remove(Lines);
            _scene.Remove(Dots);
            return;
        }
        if (_records.Length < points * LineRecord.Floats) _records = new float[points * LineRecord.Floats];
        var line = color.WithOpacity(LineOpacity);
        int n = 0;
        for (int r = 0; r < Routes.Count; r++)
        {
            var shape = Routes[r].Shape;
            var o = new WorldPoint(origin.X - shape.Shift, origin.Y);
            n += Polylines.WriteRecords(shape.World, o, LineWidthPx, 0, 0, line, _records.AsSpan(n * LineRecord.Floats));
        }
        if (n > 0) _scene.Set(Lines, origin, _records.AsSpan(0, n * LineRecord.Floats), LineOrder);
        else _scene.Remove(Lines);
        n = 0;
        for (int r = 0; r < Routes.Count; r++)
        {
            var shape = Routes[r].Shape;
            double ox = origin.X - shape.Shift;
            foreach (var p in shape.World)
            {
                float x = (float)(p.X - ox), y = (float)(p.Y - origin.Y);
                // A segment of no length is a round dot of its width.
                LineRecord.Write(_records.AsSpan(n++ * LineRecord.Floats), x, y, x, y, 0, DotWidthPx, 0, 0, color);
            }
        }
        _scene.Set(Dots, origin, _records.AsSpan(0, n * LineRecord.Floats), DotOrder);
    }

    public void Test(HitTester tester)
    {
        double reach = tester.ReachPx(DotWidthPx / 2) / tester.Camera.Scale;
        for (int r = 0; r < Routes.Count; r++)
        {
            var route = Routes[r];
            if (!route.Shape.MayHit(tester, HitWidthPx / 2)) continue;
            double shift = route.Shape.Shift;
            var world = route.Shape.World;
            tester.TestPlacedPolyline(new HitTarget(SceneSlot.Routes, LineOrder, Lines, route.Key), world, shift, HitWidthPx,
                LineWidthPx);
            double x = tester.World.X - shift;
            for (int i = 0; i < world.Length; i++)
            {
                if (Math.Abs(world[i].Y - tester.World.Y) > reach
                    || Math.Abs(world[i].X - x) > reach) continue;
                tester.TestPlacedPolyline(new HitTarget(SceneSlot.Routes, DotOrder, Dots, route.Key << 32 | (uint)i),
                    world.Slice(i, 1), shift, DotWidthPx, DotWidthPx);
            }
        }
    }

    /// <summary>The route a hit landed on, and which vertex (-1: its line).</summary>
    public bool TryResolve(in HitResult hit, out Route route, out int vertex)
    {
        route = null!;
        vertex = -1;
        if (!hit.IsHit) return false;
        if (hit.Target.Batch == Lines) return _byKey.TryGetValue(hit.Target.Key, out route!);
        if (hit.Target.Batch != Dots || !_byKey.TryGetValue(hit.Target.Key >> 32, out route!)) return false;
        vertex = (int)(uint)hit.Target.Key;
        return vertex < route.Shape.Count;
    }

    /// <summary>Destroys the batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scene.Destroy(Lines);
        _scene.Destroy(Dots);
    }
}

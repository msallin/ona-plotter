using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Routes;

/// <summary>What <see cref="RouteShape.Set"/> made of a route's points.</summary>
internal enum RouteShapeResult
{
    /// <summary>The points it already holds.</summary>
    Unchanged,
    /// <summary>New points.</summary>
    Changed,
    /// <summary>A point that is no position: the shape is now empty, since a
    /// route with a point left out is another route.</summary>
    Invalid,
}

/// <summary>
/// A route's points: as given (latitude, longitude) and projected once into
/// one continuous world line (<see cref="WorldWrap.Continue"/>), its bounds,
/// and the whole worlds (<see cref="Shift"/>) it is moved by to be drawn in
/// the copy the camera shows (<see cref="Place"/>); hits, label and popups
/// go by that same copy. Points equal to the ones held cost a comparison and
/// no allocation.
/// </summary>
internal sealed class RouteShape
{
    // Latitude, longitude per point.
    private double[] _geo = [];
    private WorldPoint[] _world = [];
    private WorldPoint _min, _max;

    public int Count { get; private set; }

    /// <summary>The points, continuous from the first; drawn at X +
    /// <see cref="Shift"/>.</summary>
    public ReadOnlySpan<WorldPoint> World => _world.AsSpan(0, Count);

    public double Shift { get; private set; }

    /// <summary>A point in the world copy the shape is drawn in.</summary>
    public WorldPoint Drawn(int index) => new(_world[index].X + Shift, _world[index].Y);

    /// <summary>A point as it was given.</summary>
    public (double Lat, double Lon) Geo(int index) => (_geo[2 * index], _geo[2 * index + 1]);

    /// <summary>The middle of the shape as drawn, X: about the same whichever
    /// way round and from whichever copy its points are given.</summary>
    public double DrawnCenterX => (_min.X + _max.X) / 2 + Shift;

    public RouteShapeResult Set(double[][]? coords)
    {
        if (!IsValid(coords))
        {
            Count = 0;
            return RouteShapeResult.Invalid;
        }
        if (Holds(coords!)) return RouteShapeResult.Unchanged;
        int n = coords!.Length;
        Resize(n);
        for (int i = 0; i < n; i++) Project(i, coords[i][0], coords[i][1]);
        if (n > 0) (_min, _max) = Polylines.Bounds(World);
        return RouteShapeResult.Changed;
    }

    /// <summary>Takes an edit session's vertices, which are positions by
    /// contract. Projects only the ones new or moved, so dragging one vertex
    /// of a long route costs one projection a frame. Each goes on the short
    /// way round from the one before, or, for a shape always set so, with
    /// <paramref name="asGiven"/> where its longitude says.</summary>
    public void Set<T>(ReadOnlySpan<T> vertices, bool asGiven = false) where T : struct, IGeoVertex
    {
        int held = Count, n = vertices.Length;
        Resize(n);
        for (int i = 0; i < n; i++)
        {
            double lat = vertices[i].Lat, lon = vertices[i].Lon;
            if (i >= held || lat != _geo[2 * i] || lon != _geo[2 * i + 1]) Project(i, lat, lon, asGiven);
            // The point before may have crossed the date line.
            else if (i > 0 && !asGiven) _world[i] = new WorldPoint(WorldWrap.Continue(_world[i].X, _world[i - 1].X), _world[i].Y);
        }
        if (n > 0) (_min, _max) = Polylines.Bounds(World);
    }

    public void Clear() => Count = 0;

    // Makes room for n points, keeping the ones held.
    private void Resize(int n)
    {
        if (_world.Length < n)
        {
            int size = Math.Max(n, 2 * _world.Length);
            Array.Resize(ref _world, size);
            Array.Resize(ref _geo, 2 * size);
        }
        Count = n;
    }

    // Point i, in the copy of the world that goes on from the point before,
    // or in the one its longitude says. Taken into the world first: many
    // turns round it the steps are lost in the rounding, and a line worlds
    // long has as many copies to choose from (ShiftFor).
    private void Project(int i, double lat, double lon, bool asGiven = false)
    {
        _geo[2 * i] = lat;
        _geo[2 * i + 1] = lon;
        var p = Projection.ToWorld(lat, lon);
        if (!asGiven)
        {
            double x = Projection.WrapX(p.X);
            p = new WorldPoint(i == 0 ? x : WorldWrap.Continue(x, _world[i - 1].X), p.Y);
        }
        _world[i] = p;
    }

    /// <summary>Takes the world copy <paramref name="camera"/> shows; true
    /// when that is another one than before.</summary>
    public bool Place(MapCamera camera)
    {
        if (Count == 0) return false;
        double shift = ShiftFor(camera);
        if (shift == Shift) return false;
        Shift = shift;
        return true;
    }

    /// <summary>Whether the tester's point is within <paramref name="halfPx"/>
    /// of the shape's bounds as drawn, by the reach the tester applies.</summary>
    public bool MayHit(HitTester tester, double halfPx)
    {
        if (Count == 0) return false;
        double reach = tester.ReachPx(halfPx) / tester.Camera.Scale;
        double x = tester.World.X - Shift, y = tester.World.Y;
        return x >= _min.X - reach && x <= _max.X + reach && y >= _min.Y - reach && y <= _max.Y + reach;
    }

    // The one copy of the whole line: the first point's (WorldWrap.NearView)
    // while that shows it. Off screen, the first point says little about a
    // passage that is long next to the view, so the copy whose bounds are
    // nearest the view's centre is taken, or for a line longer than a world,
    // whose bounds cover the centre in several copies, the copy whose legs
    // are.
    private double ShiftFor(MapCamera camera)
    {
        var first = WorldWrap.NearView(_world[0], camera);
        double shift = first.X - _world[0].X;
        double length = _max.X - _min.X;
        double x = camera.Center.X - shift;
        if (length < 1 && x >= _min.X && x <= _max.X) return shift;
        var s = camera.WorldToScreen(first);
        if (s.X >= 0 && s.Y >= 0 && s.X <= camera.ViewportWidth && s.Y <= camera.ViewportHeight) return shift;
        int copies = Math.Max(1, (int)Math.Ceiling(length));
        double best = Distance(0);
        int chosen = 0;
        for (int k = -copies; k <= copies; k++)
        {
            double d = Distance(k);
            if (d >= best) continue;
            best = d;
            chosen = k;
        }
        return shift + chosen;

        // From the view's centre to the copy k worlds on, squared.
        double Distance(int k)
        {
            if (length < 1)
            {
                double dx = Math.Max(0, Math.Max(_min.X - (x - k), x - k - _max.X));
                return dx * dx;
            }
            var centre = new WorldPoint(x - k, camera.Center.Y);
            double nearest = double.PositiveInfinity;
            for (int i = 1; i < Count; i++)
                nearest = Math.Min(nearest, SegmentMath.DistanceSquaredToSegment(centre, _world[i - 1], _world[i]));
            return nearest;
        }
    }

    private bool Holds(double[][] coords)
    {
        if (coords.Length != Count) return false;
        for (int i = 0; i < coords.Length; i++)
            if (coords[i][0] != _geo[2 * i] || coords[i][1] != _geo[2 * i + 1]) return false;
        return true;
    }

    private static bool IsValid(double[][]? coords)
    {
        if (coords is null) return false;
        foreach (var c in coords)
            if (c is not { Length: >= 2 } || !(Math.Abs(c[0]) <= 90) || !double.IsFinite(c[1])) return false;
        return true;
    }
}

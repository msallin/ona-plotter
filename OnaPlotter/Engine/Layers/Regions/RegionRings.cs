using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Layers.Regions;

/// <summary>
/// Reads a region's rings ([lat, lon] corners, as
/// <see cref="Facades.INotesRegionsLayer.AddRegionAsync"/> hands them) into
/// world points the chart draws, fills and hits alike: unwrapped, the first
/// point in the world 0..1, and closed, the last point the first again,
/// whether or not the ring repeated it.
///
/// <para><b>The antimeridian.</b> Which way round an edge goes is
/// <see cref="RegionRing"/>'s to say, for the hazard alarm too. The points
/// are unwrapped once here; nothing may wrap them again, only move the
/// whole ring.</para>
///
/// <para><b>Bad data.</b> A ring with a corner that is missing or not
/// finite, with fewer than two different corners, or wider than any chart
/// (<see cref="RegionRing.IsUsable"/>) is left out and counted
/// (<see cref="Dropped"/>): a guessed shape would be a wrong one.</para>
///
/// <para>Reuses its buffers: a read allocates only while they grow. Not
/// thread safe.</para>
/// </summary>
internal sealed class RegionRings
{
    private WorldPoint[] _points = [];
    private int[] _ends = [];
    private int _length;

    /// <summary>The rings read.</summary>
    public int Count { get; private set; }

    /// <summary>The rings left out.</summary>
    public int Dropped { get; private set; }

    /// <summary>Ring 0 as given; not to be kept.</summary>
    public double[][] First { get; private set; } = [];

    /// <summary>Ring <paramref name="i"/>'s points, its first repeated at the
    /// end; valid until the next <see cref="Read"/>.</summary>
    public ReadOnlySpan<WorldPoint> this[int i] => _points.AsSpan(i == 0 ? 0 : _ends[i - 1], _ends[i] - (i == 0 ? 0 : _ends[i - 1]));

    /// <summary>Takes a region's rings, replacing the last read.</summary>
    public void Read(IReadOnlyList<double[][]> rings)
    {
        Count = Dropped = _length = 0;
        First = [];
        if (_ends.Length < rings.Count) _ends = new int[Math.Max(rings.Count, 2 * _ends.Length)];
        for (int i = 0; i < rings.Count; i++)
        {
            int start = _length;
            if (!ReadRing(rings[i]))
            {
                _length = start;
                Dropped++;
                continue;
            }
            if (Count == 0) First = rings[i];
            _ends[Count++] = _length;
        }
    }

    private bool ReadRing(double[][]? ring)
    {
        if (ring is null || ring.Length < 2) return false;
        foreach (var corner in ring) if (!RegionRing.IsCorner(corner)) return false;
        var reading = RegionRing.Of(ring);
        if (!reading.IsUsable) return false;
        int start = _length;
        double turn = 0, shift = 0;
        bool different = false;
        for (int i = 0; i < ring.Length; i++)
        {
            if (i > 0) turn += reading.Turn(ring[i][1], ring[i - 1][1]);
            var p = Projection.ToWorld(ring[i][0], ring[i][1] + turn);
            if (i == 0) shift = Projection.WrapX(p.X) - p.X;
            p = new WorldPoint(p.X + shift, p.Y);
            Append(p);
            different |= p != _points[start];
        }
        if (!different) return false;
        // Closed by one copy of the first point, the ring's own or this one.
        if (_points[_length - 1] != _points[start]) Append(_points[start]);
        return true;
    }

    private void Append(WorldPoint p)
    {
        if (_points.Length == _length) Array.Resize(ref _points, Math.Max(64, 2 * _points.Length));
        _points[_length++] = p;
    }
}

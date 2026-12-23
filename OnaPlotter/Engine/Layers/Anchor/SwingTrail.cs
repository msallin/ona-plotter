using System.Diagnostics;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Anchor;

/// <summary>
/// The swing arc while anchored (<c>anchorLayer.js</c> <c>updateAnchorTrail</c>):
/// own-boat fixes sampled every <see cref="SampleSeconds"/> and kept for
/// <see cref="WindowMinutes"/>, so the helm sees how much water the boat
/// has covered on this tide. Between samples the newest point follows the
/// boat once it moved <see cref="TailEpsilonMeters"/> or more, so GPS
/// noise at rest changes nothing.
///
/// <para><b>Time</b> is the fixes' arrival on the monotonic
/// <see cref="TimeProvider.GetTimestamp"/> clock (a sampling cadence, not
/// the age of data), so a wall-clock step (NTP after the Wi-Fi comes back)
/// neither stops the sampling nor wipes the trail.</para>
///
/// <para><b>Numbering.</b> Points are numbered from the first ever taken:
/// <see cref="First"/> is the oldest held, <see cref="End"/> one past the
/// newest; <see cref="DirtyFrom"/> is the oldest point written since the
/// last <see cref="TakeDirty"/>, so a writer re-encodes only from there.</para>
///
/// <para><b>Room.</b> After the trim every held point is younger than the
/// window and later than its predecessor by at least a sample, so at most
/// <c>WindowMinutes * 60 / SampleSeconds</c> are held before a sample and
/// one more after it: <see cref="Capacity"/>. Allocation free.</para>
/// </summary>
internal sealed class SwingTrail
{
    public const int WindowMinutes = 60;
    public const int SampleSeconds = 10;
    public const double TailEpsilonMeters = 0.5;

    /// <summary>The most points ever held.</summary>
    public const int Capacity = WindowMinutes * 60 / SampleSeconds + 1;

    private readonly WorldPoint[] _world = new WorldPoint[Capacity];
    private readonly long[] _stamps = new long[Capacity];
    private readonly long _sampleTicks;
    private readonly long _windowTicks;
    private double _newestLat, _newestLon;

    /// <param name="timestampFrequency">Ticks per second of the timestamps
    /// <see cref="Add"/> takes (<see cref="TimeProvider.TimestampFrequency"/>).</param>
    public SwingTrail(long timestampFrequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampFrequency);
        _sampleTicks = timestampFrequency * SampleSeconds;
        _windowTicks = timestampFrequency * 60 * WindowMinutes;
    }

    /// <summary>The oldest point held.</summary>
    public long First { get; private set; }

    /// <summary>One past the newest point.</summary>
    public long End { get; private set; }

    public int Count => (int)(End - First);

    /// <summary>The oldest point written since the last
    /// <see cref="TakeDirty"/> (<see cref="long.MaxValue"/> for none).</summary>
    public long DirtyFrom { get; private set; } = long.MaxValue;

    /// <summary>Point <paramref name="index"/> (from <see cref="First"/> to
    /// <see cref="End"/>), its X wrapped into [0, 1).</summary>
    public WorldPoint this[long index] => _world[Slot(index)];

    /// <summary>Marks every point as written.</summary>
    public void TakeDirty() => DirtyFrom = long.MaxValue;

    /// <summary>Drops every point; the numbering goes on.</summary>
    public void Clear()
    {
        First = End;
        DirtyFrom = long.MaxValue;
    }

    /// <summary>
    /// A fix arriving at <paramref name="timestamp"/>: the points older than
    /// the window go, then a new point when the newest is a sample old (or
    /// there is none), else the newest moved to the fix when it is
    /// <see cref="TailEpsilonMeters"/> away. True when the trail changed.
    /// </summary>
    public bool Add(double lat, double lon, long timestamp)
    {
        bool changed = false;
        while (End > First && timestamp - _stamps[Slot(First)] > _windowTicks)
        {
            First++;
            changed = true;
        }
        if (End == First || timestamp - _stamps[Slot(End - 1)] >= _sampleTicks)
        {
            Debug.Assert(Count < Capacity, "the trim leaves room for a sample");
            Write(End, lat, lon, timestamp);
            End++;
            return true;
        }
        if ((lat == _newestLat && lon == _newestLon)
            || GeoMath.HaversineMeters(_newestLat, _newestLon, lat, lon) < TailEpsilonMeters) return changed;
        Write(End - 1, lat, lon, _stamps[Slot(End - 1)]);
        return true;
    }

    private static int Slot(long index) => (int)(index % Capacity);

    private void Write(long index, double lat, double lon, long stamp)
    {
        int at = Slot(index);
        _newestLat = lat;
        _newestLon = lon;
        _stamps[at] = stamp;
        var w = Projection.ToWorld(lat, lon);
        _world[at] = new WorldPoint(Projection.WrapX(w.X), w.Y);
        if (index < DirtyFrom) DirtyFrom = index;
    }
}

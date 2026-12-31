using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Anchor;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.Anchor;

/// <summary>
/// <see cref="SwingTrail"/>: the sampling (a point every 10 s, the newest
/// following the boat past 0.5 m, a 60 min window) on monotonic timestamps,
/// in a fixed ring that a day of fixes never overfills.
/// </summary>
public class SwingTrailTests
{
    private const double Lat = 43.2, Lon = -7.6;
    // About 1.1 m of latitude.
    private const double Metre = 1e-5;
    // Timestamp ticks per second, as a TimeProvider might count them.
    private const long Hz = 1000;

    private static long At(double seconds) => (long)(seconds * Hz);

    [Test]
    public async Task A_Point_Every_Ten_Seconds_And_The_Newest_Follows_The_Boat_Between()
    {
        var trail = new SwingTrail(Hz);
        await Assert.That(trail.Add(Lat, Lon, At(0))).IsTrue();

        // Within the window: noise under 0.5 m changes nothing.
        await Assert.That(trail.Add(Lat + 0.3 * Metre, Lon, At(1))).IsFalse();
        await Assert.That(trail.Add(Lat, Lon, At(1.5))).IsFalse();
        // A real move moves the newest point and marks it written.
        trail.TakeDirty();
        await Assert.That(trail.Add(Lat + 2 * Metre, Lon, At(2))).IsTrue();
        await Assert.That(trail.Count).IsEqualTo(1);
        await Assert.That(trail.DirtyFrom).IsEqualTo(0L);
        await Assert.That(trail[0]).IsEqualTo(Wrapped(Lat + 2 * Metre, Lon));

        // Due east or due north alone is a move too.
        await Assert.That(trail.Add(Lat + 2 * Metre, Lon + 2 * Metre, At(3))).IsTrue();
        await Assert.That(trail.Add(Lat + 4 * Metre, Lon + 2 * Metre, At(4))).IsTrue();
        await Assert.That(trail.Add(Lat + 2 * Metre, Lon, At(5))).IsTrue();

        // Ten seconds after the newest point's sample: a new point.
        trail.TakeDirty();
        await Assert.That(trail.Add(Lat + 2 * Metre, Lon, At(10))).IsTrue();
        await Assert.That(trail.Count).IsEqualTo(2);
        await Assert.That(trail.DirtyFrom).IsEqualTo(1L);
    }

    [Test]
    public async Task Points_Older_Than_The_Hour_Go_And_The_Numbering_Goes_On()
    {
        var trail = new SwingTrail(Hz);
        for (int s = 0; s <= 3600; s += 10) trail.Add(Lat + s * Metre, Lon, At(s));
        await Assert.That(trail.Count).IsEqualTo(361);

        trail.Add(Lat, Lon, At(3610));

        // The point at 0 is now older than the hour; 3610 came.
        await Assert.That(trail.Count).IsEqualTo(361);
        await Assert.That(trail.First).IsEqualTo(1L);
        await Assert.That(trail.End).IsEqualTo(362L);
        await Assert.That(trail[trail.First]).IsEqualTo(Wrapped(Lat + 10 * Metre, Lon));

        trail.Clear();
        await Assert.That(trail.Count).IsEqualTo(0);
        trail.Add(Lat, Lon, At(4000));
        await Assert.That(trail.First).IsEqualTo(362L);
    }

    [Test]
    public async Task A_Day_Of_1_Hz_Fixes_Holds_Only_The_Hour_In_Samples_Ten_Seconds_Apart()
    {
        var trail = new SwingTrail(Hz);
        var sampledAt = new Dictionary<long, int>();
        int max = 0, oldest = 0, closest = int.MaxValue;
        for (int s = 0; s < 24 * 3600; s++)
        {
            long end = trail.End;
            trail.Add(Lat + s % 17 * Metre, Lon + s % 13 * Metre, At(s));
            if (trail.End > end) sampledAt[trail.End - 1] = s;
            max = Math.Max(max, trail.Count);
            oldest = Math.Max(oldest, s - sampledAt[trail.First]);
            if (s % 3600 != 0) continue;
            for (long k = trail.First + 1; k < trail.End; k++) closest = Math.Min(closest, sampledAt[k] - sampledAt[k - 1]);
        }

        await Assert.That(max).IsEqualTo(SwingTrail.Capacity);
        await Assert.That(oldest).IsEqualTo(3600);
        await Assert.That(closest).IsEqualTo(SwingTrail.SampleSeconds);
    }

    private static WorldPoint Wrapped(double lat, double lon)
    {
        var w = Projection.ToWorld(lat, lon);
        return new WorldPoint(Projection.WrapX(w.X), w.Y);
    }

    [Test]
    public async Task A_Move_Of_Just_The_Least_Distance_Moves_The_Newest_Point()
    {
        // Half a metre to the bit.
        const double halfMetre = 4.496608029593653e-06;
        await Assert.That(GeoMath.HaversineMeters(0, 8, halfMetre, 8)).IsEqualTo(SwingTrail.TailEpsilonMeters);
        var trail = new SwingTrail(Hz);
        trail.Add(0, 8, At(0));

        await Assert.That(trail.Add(halfMetre, 8, At(1))).IsTrue();
    }
}

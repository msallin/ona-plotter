using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the ~5 km forecast cache: cell matching, the record-count and
/// age gates, replacement and least-recently-used eviction.
/// </summary>
public class PointForecastCacheTests
{
    private static readonly IReadOnlyList<WeatherPoint> Points = [new WeatherPoint(TestClock.FixedUtcNow, WindSpeedMs: 7)];

    private static (PointForecastCache Cache, FakeTimeProvider Time) Create()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        return (new PointForecastCache(time), time);
    }

    internal static void Put(PointForecastCache cache, double lat, double lon, int count, IReadOnlyList<WeatherPoint> points) =>
        cache.Put(lat, lon, new HeldForecast(points, TestClock.FixedUtcNow, count), cache.Generation);

    [Test]
    public async Task TryGet_SameCell_Hits()
    {
        var (cache, _) = Create();
        Put(cache, 47.35, 8.55, 36, Points);

        // 1.5 km further north-east, still the same 0.05 deg cell.
        bool hit = cache.TryGet(47.36, 8.56, 36, TimeSpan.FromMinutes(30), out var held);

        await Assert.That(hit).IsTrue();
        await Assert.That(held.Points).IsSameReferenceAs(Points);
        await Assert.That((held.FetchedUtc, held.Count)).IsEqualTo((TestClock.FixedUtcNow, 36));
    }

    [Test]
    public async Task TryGet_NeighbourCell_Misses()
    {
        var (cache, _) = Create();
        Put(cache, 47.374, 8.541, 36, Points);

        await Assert.That(cache.TryGet(47.45, 8.541, 36, TimeSpan.FromHours(1), out _)).IsFalse();
    }

    [Test]
    public async Task TryGet_FewerRecordsThanAskedFor_Misses()
    {
        var (cache, _) = Create();
        Put(cache, 47.374, 8.541, 36, Points);

        await Assert.That(cache.TryGet(47.374, 8.541, 37, TimeSpan.FromHours(1), out _)).IsFalse();
        await Assert.That(cache.TryGet(47.374, 8.541, 24, TimeSpan.FromHours(1), out _)).IsTrue();
    }

    [Test]
    public async Task TryGet_AtMaxAge_Misses_JustYoungerHits()
    {
        var (cache, time) = Create();
        Put(cache, 47.374, 8.541, 36, Points);

        time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1));
        await Assert.That(cache.TryGet(47.374, 8.541, 36, TimeSpan.FromMinutes(30), out _)).IsTrue();
        time.Advance(TimeSpan.FromTicks(1));
        await Assert.That(cache.TryGet(47.374, 8.541, 36, TimeSpan.FromMinutes(30), out _)).IsFalse();
    }

    [Test]
    public async Task Put_SameCell_Replaces_WithAsManyRecordsOrMore()
    {
        var (cache, _) = Create();
        IReadOnlyList<WeatherPoint> newer = [new WeatherPoint(TestClock.FixedUtcNow, WindSpeedMs: 9)];
        Put(cache, 47.35, 8.55, 36, Points);
        Put(cache, 47.351, 8.549, 36, newer);

        cache.TryGet(47.35, 8.55, 36, TimeSpan.FromHours(1), out var held);

        await Assert.That(held.Points).IsSameReferenceAs(newer);
        await Assert.That(cache.Count).IsEqualTo(1);
    }

    // Two requests for one cell were out, and the shorter one is answered last.
    [Test]
    public async Task Put_FewerRecords_LeavesTheLongerSeries()
    {
        var (cache, _) = Create();
        IReadOnlyList<WeatherPoint> shorter = [new WeatherPoint(TestClock.FixedUtcNow, WindSpeedMs: 9)];
        Put(cache, 47.35, 8.55, 53, Points);
        Put(cache, 47.35, 8.55, 36, shorter);

        cache.TryGet(47.35, 8.55, 53, TimeSpan.FromHours(1), out var held);

        await Assert.That(held.Points).IsSameReferenceAs(Points);
    }

    [Test]
    public async Task Put_BeyondCapacity_EvictsTheLeastRecentlyUsed()
    {
        var (cache, _) = Create();
        for (int i = 0; i < PointForecastCache.Capacity; i++)
            Put(cache, i * 0.1, 0, 36, Points);
        // Touch the oldest so the second-oldest is the eviction victim.
        cache.TryGet(0, 0, 36, TimeSpan.FromHours(1), out _);

        Put(cache, 50, 0, 36, Points);

        await Assert.That(cache.Count).IsEqualTo(PointForecastCache.Capacity);
        await Assert.That(cache.TryGet(0, 0, 36, TimeSpan.FromHours(1), out _)).IsTrue();
        await Assert.That(cache.TryGet(0.1, 0, 36, TimeSpan.FromHours(1), out _)).IsFalse();
        await Assert.That(cache.TryGet(50, 0, 36, TimeSpan.FromHours(1), out _)).IsTrue();
    }

    [Test]
    public async Task Put_AgainForACell_CountsItAsTheLatestUsed()
    {
        var (cache, time) = Create();
        void Put(int cell) => cache.Put(cell, 0, new HeldForecast(Points, time.GetUtcNow().UtcDateTime, 36), cache.Generation);
        bool Holds(int cell) => cache.TryGet(cell, 0, 1, TimeSpan.MaxValue, out _);

        Put(0);
        Put(1);
        Put(0);
        for (int cell = 2; cell <= PointForecastCache.Capacity; cell++) Put(cell);

        await Assert.That((Holds(0), Holds(1))).IsEqualTo((true, false));
    }

    [Test]
    public async Task Clear_ForgetsTheOrderOfUseToo()
    {
        var (cache, time) = Create();
        void Put(int cell) => cache.Put(cell, 0, new HeldForecast(Points, time.GetUtcNow().UtcDateTime, 36), cache.Generation);
        bool Holds(int cell) => cache.TryGet(cell, 0, 1, TimeSpan.MaxValue, out _);
        for (int cell = 0; cell < PointForecastCache.Capacity; cell++) Put(cell);
        cache.Clear();

        Put(1);
        Put(0);
        for (int cell = 2; cell <= PointForecastCache.Capacity; cell++) Put(cell);

        await Assert.That((Holds(0), Holds(1))).IsEqualTo((true, false));
    }

    [Test]
    public async Task Clear_DropsEveryCell()
    {
        var (cache, _) = Create();
        Put(cache, 47.35, 8.55, 36, Points);
        Put(cache, 10, 10, 36, Points);

        cache.Clear();

        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(cache.TryGet(47.35, 8.55, 36, TimeSpan.FromHours(1), out _)).IsFalse();
    }

    [Test]
    [Arguments(47.374, 8.541, 947, 171)]
    [Arguments(47.376, 8.524, 948, 170)]
    [Arguments(0.0, 0.0, 0, 0)]
    [Arguments(-33.86, 151.21, -677, 3024)]
    [Arguments(0.0, 180.0, 0, -3600)]
    [Arguments(0.0, -180.0, 0, -3600)]
    [Arguments(90.0, 179.99, 1800, -3600)]
    [Arguments(0.0, 179.9, 0, 3598)]
    [Arguments(0.0, -180.1, 0, 3598)] // a map panned over the antimeridian
    public async Task CellOf_Examples(double lat, double lon, int cellLat, int cellLon)
    {
        await Assert.That(PointForecastCache.CellOf(lat, lon)).IsEqualTo((cellLat, cellLon));
    }
}

/// <summary>
/// Property checks over random positions: a position always hits the
/// entry stored for it, a position one cell further north never shares
/// its cell, and the cache never grows past its capacity.
/// </summary>
public class PointForecastCacheFuzzTests
{
    [Test]
    public async Task RandomPositions_HoldTheInvariants()
    {
        var rng = new Random(20261213);
        var cache = new PointForecastCache(new FakeTimeProvider(TestClock.FixedUtcNow));
        IReadOnlyList<WeatherPoint> points = [new WeatherPoint(TestClock.FixedUtcNow)];
        for (int i = 0; i < 2000; i++)
        {
            double lat = rng.NextDouble() * 170 - 85;
            double lon = rng.NextDouble() * 360 - 180;
            PointForecastCacheTests.Put(cache, lat, lon, 36, points);
            if (!cache.TryGet(lat, lon, 36, TimeSpan.FromMinutes(1), out var held) || !ReferenceEquals(held.Points, points))
                throw new InvalidOperationException($"miss right after put at ({lat}, {lon})");

            // Half a cell plus a margin north is always another cell.
            var here = PointForecastCache.CellOf(lat, lon);
            var north = PointForecastCache.CellOf(lat + PointForecastCache.CellDegrees * 1.01, lon);
            if (here == north) throw new InvalidOperationException($"cell did not change north of ({lat}, {lon})");

            if (cache.Count > PointForecastCache.Capacity)
                throw new InvalidOperationException($"cache grew to {cache.Count}");
        }
        await Assert.That(cache.Count).IsEqualTo(PointForecastCache.Capacity);
    }
}

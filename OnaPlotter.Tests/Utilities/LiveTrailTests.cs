using OnaPlotter.Models;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Utilities;

/// <summary>The live trail starts where the server track ends.</summary>
public class LiveTrailTests
{
    private static readonly TimeSpan MaxJoin = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(15);

    // A boat sailing north: the latitude is the second.
    private static TrackPoint At(int second) =>
        new(TestClock.FixedUtcNow.AddSeconds(second), second, 8, 1, null, null, null, null, null);

    private static async Task Draws(int[] local, int? serverEnd, params double[][] lines)
    {
        var fixes = LiveTrail.After([.. local.Select(At)], serverEnd is { } s ? At(s) : null, MaxJoin, MaxGap);
        await Assert.That(fixes.Select(f => f.Lat)).IsEquivalentTo(lines.SelectMany(l => l), CollectionOrdering.Matching);
        // A line leads to every fix but the first of each stretch.
        await Assert.That(fixes.Skip(1).Where(f => !f.HasLine).Select(f => f.Lat))
            .IsEquivalentTo(lines.Skip(1).Select(l => l[0]), CollectionOrdering.Matching);
    }

    [Test]
    public Task Joins_The_Points_After_The_Server_Track_To_Its_End() =>
        Draws([0, 5, 10, 15, 20], 12, [12, 15, 20]);

    [Test]
    public Task Joins_Across_The_Longest_Step() => Draws([70, 75], 10, [10, 70, 75]);

    [Test]
    public Task Leaves_A_Longer_Hole_Open() => Draws([71, 76], 10, [71, 76]);

    [Test]
    public Task Is_All_There_Is_Without_A_Server_Track() => Draws([0, 5, 10], null, [0, 5, 10]);

    [Test]
    public Task Draws_Nothing_The_Server_Track_Shows() => Draws([0, 5, 10], 10);

    [Test]
    public Task Breaks_At_An_Outage() => Draws([5, 10, 40, 45], 4, [4, 5, 10], [40, 45]);

    private static TrackPoint At(TimeSpan before, double lat, double lon) =>
        new(TestClock.FixedUtcNow - before, lat, lon, 1, null, null, null, null, null);

    [Test]
    public async Task The_Extent_Is_The_Way_Since_Shortly_Before_The_Track_Was_Shown()
    {
        TrackPoint[] local =
        [
            At(LiveTrail.ExtentLead + TimeSpan.FromSeconds(1), 40, 3),
            At(LiveTrail.ExtentLead, 50, 8),
            At(TimeSpan.FromMinutes(1), 52, 7),
            At(TimeSpan.Zero, 51, 9),
        ];

        var box = LiveTrail.Extent(local, TestClock.FixedUtcNow);

        await Assert.That(box).IsEqualTo(new OnaPlotter.Engine.GeoBounds(50, 7, 52, 9));
        // Two points are a way, the older one at the start of the time or not.
        await Assert.That(LiveTrail.Extent(local[1..3], TestClock.FixedUtcNow - TimeSpan.FromMinutes(1) + LiveTrail.ExtentLead))
            .IsNull();
        await Assert.That(LiveTrail.Extent([local[1], local[3]], TestClock.FixedUtcNow)).IsNotNull();
    }

    [Test]
    public async Task There_Is_No_Extent_Without_A_Way()
    {
        await Assert.That(LiveTrail.Extent([], TestClock.FixedUtcNow)).IsNull();
        await Assert.That(LiveTrail.Extent([At(0)], TestClock.FixedUtcNow)).IsNull();
        await Assert.That(LiveTrail.Extent([At(-3600), At(0)], TestClock.FixedUtcNow)).IsNull();
    }

    [Test]
    [Arguments(179.0, -179.0, -181.0, -179.0)]
    [Arguments(-179.0, 179.0, 179.0, 181.0)]
    public async Task The_Extent_Across_The_Antimeridian_Is_The_Short_One_Around_The_Boat(
        double from, double boat, double west, double east)
    {
        var box = LiveTrail.Extent([At(TimeSpan.FromMinutes(1), 1, from), At(TimeSpan.Zero, 2, boat)], TestClock.FixedUtcNow);

        await Assert.That(box).IsEqualTo(new OnaPlotter.Engine.GeoBounds(1, west, 2, east));
    }
}

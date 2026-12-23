using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Utilities;

/// <summary>The live trail starts where the server track ends.</summary>
public class LiveTrailTests
{
    private static readonly TimeSpan MaxJoin = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(15);

    // A boat sailing north: the latitude is the second.
    private static TrackPoint At(int second) =>
        new(TestClock.FixedUtcNow.AddSeconds(second), second, 8, 1, null, null, null, null, null, null);

    private static async Task Draws(int[] local, int? serverEnd, params double[][] lines)
    {
        var runs = LiveTrail.After([.. local.Select(At)], serverEnd is { } s ? At(s) : null, MaxJoin, MaxGap);
        await Assert.That(runs.Length).IsEqualTo(lines.Length);
        for (int i = 0; i < runs.Length; i++)
            await Assert.That(runs[i].Coords.Select(c => c[0])).IsEquivalentTo(lines[i], TUnit.Assertions.Enums.CollectionOrdering.Matching);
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
}

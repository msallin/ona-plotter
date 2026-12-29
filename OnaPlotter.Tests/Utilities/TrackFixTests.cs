using OnaPlotter.Models;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Utilities;

/// <summary>What of a recorded track the chart gets.</summary>
public sealed class TrackFixTests
{
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(15);

    private static TrackPoint At(int second, double lat, double lon, double? sog) =>
        new(TestClock.FixedUtcNow.AddSeconds(second), lat, lon, sog, null, null, null, null, null);

    [Test]
    public async Task No_Points_Are_No_Fixes() => await Assert.That(TrackFix.Of([], MaxGap)).IsEmpty();

    [Test]
    public async Task Each_Fix_Has_Its_Place_And_The_Bucket_Of_Its_Speed()
    {
        var fixes = TrackFix.Of([At(0, 54.0, 11.0, 0.5), At(5, 54.1, 11.1, null), At(10, 54.2, 11.2, 2.5)], MaxGap);

        await Assert.That(fixes).IsEquivalentTo([new(54.0, 11.0, 0), new(54.1, 11.1, 0), new TrackFix(54.2, 11.2, 2)],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task No_Line_Leads_Across_A_Gap()
    {
        // A step of exactly the longest gap is none.
        var fixes = TrackFix.Of([At(0, 1, 8, 1), At(15, 2, 8, 1), At(31, 3, 8, 1), At(36, 4, 8, 1)], MaxGap);

        await Assert.That(fixes.Select(f => f.HasLine)).IsEquivalentTo([true, true, false, true], CollectionOrdering.Matching);
    }
}

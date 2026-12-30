using OnaPlotter.Models;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="RefreshGapHistory"/>: the estimate is the shortest of
/// the last five gaps, so one late report can't stretch a freshness
/// window, and old gaps age out.
/// </summary>
public class RefreshGapHistoryTests
{
    [Test]
    public async Task Empty_IsNull()
    {
        await Assert.That(new RefreshGapHistory().Shortest).IsNull();
    }

    [Test]
    public async Task OneOutlier_DoesNotStretch()
    {
        var h = new RefreshGapHistory();
        h.Add(TimeSpan.FromSeconds(10));
        h.Add(TimeSpan.FromSeconds(95));
        h.Add(TimeSpan.FromSeconds(10));
        await Assert.That(h.Shortest).IsEqualTo(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task OldGapsAgeOut_AfterFive()
    {
        // The plugin's interval went from 2 s to 60 s.
        var h = new RefreshGapHistory();
        h.Add(TimeSpan.FromSeconds(10));
        for (int i = 0; i < RefreshGapHistory.Capacity; i++) h.Add(TimeSpan.FromSeconds(60));
        await Assert.That(h.Shortest).IsEqualTo(TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task ZeroAndNegative_Ignored_ClearEmpties()
    {
        var h = new RefreshGapHistory();
        h.Add(TimeSpan.Zero);
        h.Add(TimeSpan.FromSeconds(-1));
        await Assert.That(h.Shortest).IsNull();
        h.Add(TimeSpan.FromSeconds(30));
        h.Clear();
        await Assert.That(h.Shortest).IsNull();
    }

    [Test]
    public async Task ALaterShorterGap_Counts()
    {
        var h = new RefreshGapHistory();
        h.Add(TimeSpan.FromSeconds(20));
        h.Add(TimeSpan.FromSeconds(10));
        await Assert.That(h.Shortest).IsEqualTo(TimeSpan.FromSeconds(10));
    }
}

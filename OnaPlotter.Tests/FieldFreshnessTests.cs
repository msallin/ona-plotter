using OnaPlotter.Models;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the depth card's Live / Stale / Dead categorisation
/// (<see cref="NavigationData.DepthFreshness"/>) on the depth channels'
/// freshness, plus the wall-clock fix time POSITION LOST prints. A
/// deterministic clock drives both the wall clock and the monotonic one.
/// </summary>
public class FieldFreshnessTests
{
    private sealed class FakeClock
    {
        public DateTime Now { get; set; } = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        public DateTime Get() => Now;
    }

    private static (NavigationData nav, FakeClock clock) Make()
    {
        var clock = new FakeClock();
        return (new NavigationData(new DelegateTimeProvider(clock.Get)), clock);
    }

    private static FieldFreshness After(NavigationData nav, FakeClock clock, TimeSpan age)
    {
        clock.Now += age;
        nav.RefreshFreshness();
        return nav.DepthFreshness;
    }

    [Test]
    public async Task PositionApply_StampsUpdatedUtc()
    {
        var (nav, clock) = Make();
        nav.ApplyPosition(47.0, 8.0);
        await Assert.That(nav.PositionUpdatedUtc).IsEqualTo(clock.Now);
    }

    [Test]
    public async Task PositionUpdatedUtc_MovesWithLiveFixes_AndOnlyTheFirstCachedOne()
    {
        var (nav, clock) = Make();
        nav.BeginSubscription();
        nav.ApplyPosition(47.0, 8.0, 10, "a");
        var first = clock.Now;
        await Assert.That(nav.PositionUpdatedUtc).IsEqualTo(first);

        clock.Now += TimeSpan.FromSeconds(5);
        nav.ApplyPosition(47.1, 8.0, 20, "b");
        await Assert.That(nav.PositionUpdatedUtc).IsEqualTo(first);

        foreach (var ticks in new long[] { 30, 40 })
        {
            clock.Now += TimeSpan.FromSeconds(5);
            nav.ApplyPosition(47.0 + ticks / 100.0, 8.0, ticks, "b");
            await Assert.That(nav.PositionUpdatedUtc).IsEqualTo(clock.Now);
        }
    }

    [Test]
    public async Task Depth_IsNotDead_WhileOneSounderIsNotYetLost()
    {
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowTransducer", 5.0);
        clock.Now += TimeSpan.FromSeconds(20);
        nav.Apply("environment.depth.belowKeel", 4.0);

        await Assert.That(After(nav, clock, TimeSpan.FromSeconds(16))).IsEqualTo(FieldFreshness.Stale);
    }

    [Test]
    public async Task Depth_TurnsDead_OnlyOnARefresh()
    {
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowTransducer", 5.0);
        nav.Apply("environment.depth.belowTransducer", DeltaValue.Null);
        clock.Now += TimeSpan.FromSeconds(31);

        await Assert.That(nav.DepthFreshness).IsEqualTo(FieldFreshness.Stale);
        nav.RefreshFreshness();
        await Assert.That(nav.DepthFreshness).IsEqualTo(FieldFreshness.Dead);
    }

    [Test]
    public async Task Depth_Missing_WhenNeverSet()
    {
        var (nav, _) = Make();
        await Assert.That(nav.DepthFreshness).IsEqualTo(FieldFreshness.Missing);
    }

    [Test]
    public async Task Depth_Live_Below15s()
    {
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowTransducer", 5.0);
        await Assert.That(After(nav, clock, TimeSpan.FromSeconds(5))).IsEqualTo(FieldFreshness.Live);
        await Assert.That(nav.Depth).IsEqualTo(5.0);
    }

    [Test]
    public async Task Depth_Stale_Between15sAnd30s_ReadsNull_ButStillFeedsShallow()
    {
        // The card shows dashes; SHALLOW rides the gap on the last known
        // depth until it is lost.
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowTransducer", 5.0);
        await Assert.That(After(nav, clock, TimeSpan.FromSeconds(20))).IsEqualTo(FieldFreshness.Stale);
        await Assert.That(nav.Depth).IsNull();
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(5.0);
        await Assert.That(nav.IsDepthLost).IsFalse();
    }

    [Test]
    public async Task Depth_Dead_OnceOver30s_AndLost()
    {
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowTransducer", 5.0);
        await Assert.That(After(nav, clock, TimeSpan.FromSeconds(45))).IsEqualTo(FieldFreshness.Dead);
        await Assert.That(nav.FreshGroundingDepth).IsNull();
        await Assert.That(nav.IsDepthLost).IsTrue();
    }

    [Test]
    public async Task NewApply_RefreshesDepth()
    {
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowTransducer", 5.0);
        await Assert.That(After(nav, clock, TimeSpan.FromSeconds(45))).IsEqualTo(FieldFreshness.Dead);

        nav.Apply("environment.depth.belowTransducer", 5.3);
        await Assert.That(nav.DepthFreshness).IsEqualTo(FieldFreshness.Live);
        await Assert.That(nav.IsDepthLost).IsFalse();
    }

    [Test]
    public async Task Depth_AtExactly15s_IsStale_JustBefore_IsLive()
    {
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowKeel", 5.0);
        await Assert.That(After(nav, clock, TimeSpan.FromSeconds(15) - TimeSpan.FromTicks(1))).IsEqualTo(FieldFreshness.Live);
        await Assert.That(After(nav, clock, TimeSpan.FromTicks(1))).IsEqualTo(FieldFreshness.Stale);
    }

    [Test]
    public async Task Depth_AtExactly30s_IsDead_JustBefore_IsStale()
    {
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowKeel", 5.0);
        await Assert.That(After(nav, clock, TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1))).IsEqualTo(FieldFreshness.Stale);
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(5.0);
        await Assert.That(After(nav, clock, TimeSpan.FromTicks(1))).IsEqualTo(FieldFreshness.Dead);
        await Assert.That(nav.FreshGroundingDepth).IsNull();
    }

    [Test]
    public async Task DeadKeel_FallsBackToALiveTransducer_ForTheCardAndShallow()
    {
        // A dead keel feed isn't masked, and doesn't mask a live one.
        var (nav, clock) = Make();
        nav.Apply("environment.depth.belowKeel", 3.0);
        clock.Now += TimeSpan.FromSeconds(40);
        nav.Apply("environment.depth.belowTransducer", 4.0);
        nav.RefreshFreshness();

        await Assert.That(nav.DepthBelowKeel).IsNull();
        await Assert.That(nav.Depth).IsEqualTo(4.0);
        await Assert.That(nav.DepthFreshness).IsEqualTo(FieldFreshness.Live);
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(4.0);
    }

    [Test]
    public async Task NullDepth_WithdrawsIt()
    {
        var (nav, _) = Make();
        nav.Apply("environment.depth.belowKeel", 3.0);
        nav.Apply("environment.depth.belowKeel", DeltaValue.Null);
        await Assert.That(nav.DepthBelowKeel).IsNull();
        await Assert.That(nav.DepthFreshness).IsEqualTo(FieldFreshness.Stale);
    }
}

using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary><see cref="Backoff.Delay"/>: the doubling ladder and its cap,
/// at the boundaries and on the ladders the map engine uses.</summary>
public class BackoffTests
{
    [Test]
    [Arguments(1, 1000.0)]
    [Arguments(2, 2000.0)]
    [Arguments(5, 16_000.0)]
    [Arguments(6, 30_000.0)]
    [Arguments(7, 30_000.0)]
    public async Task Delay_Doubles_UpToTheCap(int level, double expected)
    {
        // A tile's transient retries: 1, 2, 4, 8, 16 s, then capped at 30 s.
        await Assert.That(Backoff.Delay(1000, level, 30_000)).IsEqualTo(expected);
    }

    [Test]
    public async Task Delay_ExactlyAtTheCap_IsTheCap()
    {
        // A weather refresh: 30 s · 2^4 = 480 s is the cap itself.
        await Assert.That(Backoff.Delay(30_000, 5, 480_000)).IsEqualTo(480_000.0);
        await Assert.That(Backoff.Delay(30_000, 4, 480_000)).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task Delay_AHugeLevel_IsTheCap_NotInfinity()
    {
        // 2^(int.MaxValue - 1) overflows to +inf; the cap still holds.
        await Assert.That(Backoff.Delay(1000, int.MaxValue, 30_000)).IsEqualTo(30_000.0);
    }

    [Test]
    [Arguments(0, 500.0)]
    [Arguments(-1, 250.0)]
    public async Task Delay_BelowLevelOne_KeepsHalving(int level, double expected)
    {
        // Not a level any caller uses; pinned so the formula stays the
        // plain one, with no hidden clamp.
        await Assert.That(Backoff.Delay(1000, level, 30_000)).IsEqualTo(expected);
    }

    [Test]
    public async Task Delay_AllocatesNothing()
    {
        double sum = 0;
        int level = 0;
        Action call = () => sum += Backoff.Delay(1000, level++ % 40 + 1, 30_000);
        await Assert.That(Allocations.MinOf(call, iterations: 1000)).IsEqualTo(0L);
        await Assert.That(sum).IsGreaterThan(0.0);
    }
}

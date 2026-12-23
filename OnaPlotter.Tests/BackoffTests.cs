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
    [Arguments(int.MaxValue, 30_000.0)]
    public async Task Delay_Doubles_UpToTheCap(int level, double expected)
    {
        // A tile's transient retries: 1, 2, 4, 8, 16 s, then capped at 30 s,
        // also where 2^(level - 1) overflows to infinity.
        await Assert.That(Backoff.Delay(1000, level, 30_000)).IsEqualTo(expected);
    }

    [Test]
    public async Task Delay_ExactlyAtTheCap_IsTheCap()
    {
        // A weather refresh: 30 s · 2^4 = 480 s is the cap itself.
        await Assert.That(Backoff.Delay(30_000, 5, 480_000)).IsEqualTo(480_000.0);
        await Assert.That(Backoff.Delay(30_000, 4, 480_000)).IsEqualTo(240_000.0);
    }
}

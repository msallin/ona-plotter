using System.Runtime.InteropServices;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="LogGate"/>: each mode's pass rule, its counts, and what
/// <see cref="LogGate.Recover"/> re-arms.
/// </summary>
public class LogGateTests
{
    [Test]
    public async Task UntilRecovered_PassesTheFirst_ThenNoneUntilRecovered()
    {
        var gate = LogGate.UntilRecovered();
        await Assert.That(gate.ShouldLog()).IsTrue();
        await Assert.That(gate.ShouldLog()).IsFalse();
        await Assert.That(gate.ShouldLog()).IsFalse();
        await Assert.That(gate.Count).IsEqualTo(3L);

        gate.Recover();

        await Assert.That(gate.Count).IsEqualTo(0L);
        await Assert.That(gate.ShouldLog()).IsTrue();
        await Assert.That(gate.Suppressed).IsEqualTo(0L);
    }

    [Test]
    public async Task Default_IsUntilRecovered()
    {
        // A dictionary entry made on first use is a working gate.
        var gates = new Dictionary<string, LogGate>();
        await Assert.That(CollectionsMarshal.GetValueRefOrAddDefault(gates, "applyFrame", out _).ShouldLog()).IsTrue();
        await Assert.That(CollectionsMarshal.GetValueRefOrAddDefault(gates, "applyFrame", out _).ShouldLog()).IsFalse();
        await Assert.That(CollectionsMarshal.GetValueRefOrAddDefault(gates, "panTo", out _).ShouldLog()).IsTrue();
        await Assert.That(gates["applyFrame"].Mode).IsEqualTo(LogGateMode.UntilRecovered);
    }

    [Test]
    public async Task Once_IsNotReArmedByRecover()
    {
        var gate = LogGate.Once();
        await Assert.That(gate.ShouldLog()).IsTrue();
        gate.Recover();
        await Assert.That(gate.ShouldLog()).IsFalse();
        await Assert.That(gate.Count).IsEqualTo(2L);
    }

    [Test]
    public async Task EveryNth_PassesTheFirstFew_ThenEveryNth_WithTheQuietCount()
    {
        var gate = LogGate.EveryNth(3, 100);
        var passed = new List<long>();
        var quiet = new List<long>();
        for (int i = 0; i < 250; i++)
        {
            if (!gate.ShouldLog()) continue;
            passed.Add(gate.Count);
            quiet.Add(gate.Suppressed);
        }
        await Assert.That(passed).IsEquivalentTo(new long[] { 1, 2, 3, 100, 200 });
        await Assert.That(quiet).IsEquivalentTo(new long[] { 0, 0, 0, 96, 99 });
    }

    [Test]
    public async Task EveryNth_WithNoneInFull_PassesOnlyMultiples()
    {
        var gate = LogGate.EveryNth(0, 2);
        await Assert.That(gate.ShouldLog()).IsFalse();
        await Assert.That(gate.ShouldLog()).IsTrue();
        await Assert.That(gate.Suppressed).IsEqualTo(1L);
    }

    [Test]
    public async Task EveryNth_RefusesBadArguments()
    {
        await Assert.That(() => LogGate.EveryNth(-1, 10)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => LogGate.EveryNth(1, 0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Interval_PassesOncePerInterval_OnTheCallersClock()
    {
        // 1000 ticks a second, one per minute: the first, then nothing
        // until a minute after it, and that one counts what it kept quiet.
        var gate = LogGate.Interval(TimeSpan.FromMinutes(1), 1000);
        await Assert.That(gate.ShouldLog(5_000)).IsTrue();
        await Assert.That(gate.ShouldLog(6_000)).IsFalse();
        await Assert.That(gate.ShouldLog(64_999)).IsFalse();
        await Assert.That(gate.ShouldLog(65_000)).IsTrue();
        await Assert.That(gate.Suppressed).IsEqualTo(2L);
        await Assert.That(gate.ShouldLog(65_001)).IsFalse();
    }

    [Test]
    public async Task Interval_WithoutTheTime_Throws()
    {
        // Without a time an interval gate would mute for good after its
        // first event.
        var gate = LogGate.Interval(TimeSpan.FromMinutes(1), 1000);
        await Assert.That(() => gate.ShouldLog()).Throws<InvalidOperationException>();
        var once = LogGate.Once();
        await Assert.That(once.ShouldLog(123)).IsTrue();
    }

    [Test]
    public async Task Interval_ZeroPassesEverything()
    {
        var gate = LogGate.Interval(TimeSpan.Zero, 1000);
        await Assert.That(gate.ShouldLog(1)).IsTrue();
        await Assert.That(gate.ShouldLog(1)).IsTrue();
    }

    [Test]
    public async Task Interval_RecoverPassesTheNextAtOnce()
    {
        var gate = LogGate.Interval(TimeSpan.FromSeconds(10), 1000);
        gate.ShouldLog(0);
        gate.Recover();
        await Assert.That(gate.ShouldLog(1)).IsTrue();
    }

    [Test]
    public async Task Interval_RefusesBadArguments()
    {
        await Assert.That(() => LogGate.Interval(TimeSpan.FromTicks(-1), 1000)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => LogGate.Interval(TimeSpan.FromSeconds(1), 0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ShouldLog_AllocatesNothing()
    {
        var gate = LogGate.EveryNth(3, 100);
        long bytes = Allocations.MinOf(() => gate.ShouldLog(), iterations: 1000);
        await Assert.That(bytes).IsEqualTo(0L);
    }
}

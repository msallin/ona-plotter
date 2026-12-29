using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="StallWatch"/>: the deadline while something is
/// waited for, and one report per spell.</summary>
public class StallWatchTests
{
    private readonly StallWatch _watch = new(100);

    private (double? Deadline, bool Stalled) Check(double t, bool waiting = true)
    {
        double? deadline = _watch.Check(t, waiting, out bool stalled);
        return (deadline, stalled);
    }

    [Test]
    public async Task A_Stall_Is_Told_Once_At_The_Deadline()
    {
        _watch.Restart(1000);

        await Assert.That(Check(1099)).IsEqualTo((1100.0, false));
        await Assert.That(Check(1100)).IsEqualTo((null, true));
        await Assert.That(Check(5000)).IsEqualTo((null, false));
    }

    [Test]
    public async Task Progress_Moves_The_Deadline_And_An_Earlier_Or_Broken_Time_Does_Not()
    {
        _watch.Restart(1000);
        _watch.Progress(1050);
        _watch.Progress(1020);
        _watch.Progress(double.NaN);

        await Assert.That(Check(1100)).IsEqualTo((1150.0, false));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_New_Spell_Has_Its_Whole_Timeout_And_Is_Told_Again(bool restarted)
    {
        await Assert.That(Check(1000)).IsEqualTo((null, true));

        if (restarted) _watch.Restart(2000);
        else await Assert.That(Check(2000, waiting: false)).IsEqualTo((null, false));

        await Assert.That(Check(2050)).IsEqualTo((2100.0, false));
        await Assert.That(Check(2100)).IsEqualTo((null, true));
    }
}

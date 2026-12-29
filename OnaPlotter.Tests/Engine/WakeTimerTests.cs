using OnaPlotter.Engine;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="WakeTimer"/>: when it touches the browser's timer,
/// and with what delay.</summary>
public class WakeTimerTests
{
    private readonly FakeGlBridge _bridge = new() { Clock = 1000 };
    private readonly WakeTimer _timer;

    public WakeTimerTests() => _timer = new WakeTimer(_bridge);

    [Test]
    public async Task Only_An_Earlier_Deadline_Touches_A_Timer_That_Runs()
    {
        _timer.ArmFor(1500);
        _timer.ArmFor(1500);
        _timer.ArmFor(1800);
        await Assert.That(_timer.DueMs).IsEqualTo(1800);
        _timer.ArmFor(1200);

        await Assert.That(_timer.DueMs).IsEqualTo(1200);
        await Assert.That(_bridge.Log).IsEquivalentTo(["armWake 500", "armWake 200"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Restart_Sets_The_Timer_Also_For_A_Later_Deadline()
    {
        _timer.ArmFor(1200);
        _timer.Restart(1800);

        await Assert.That(_timer.DueMs).IsEqualTo(1800);
        await Assert.That(_bridge.Log).IsEquivalentTo(["armWake 200", "armWake 800"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Fired_Before_The_Deadline_It_Runs_Again_For_The_Rest()
    {
        _timer.ArmFor(1500);
        _bridge.Clock = 1497;

        await Assert.That(_timer.Fired(1497)).IsFalse();
        await Assert.That(_bridge.WakeDelayMs).IsEqualTo(3);
        _bridge.ClearLog();
        await Assert.That(_timer.Fired(1500)).IsTrue();

        // Not running any more: any deadline sets it.
        await Assert.That(_bridge.Log).IsEmpty();
        _timer.ArmFor(9000);
        await Assert.That(_bridge.Log.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Fired_With_Nothing_Due_It_Is_A_Wake()
    {
        await Assert.That(_timer.Fired(1000)).IsTrue();
        await Assert.That(_bridge.Log).IsEmpty();
    }

    [Test]
    [Arguments(1000.0)]
    [Arguments(400.0)]
    public async Task A_Deadline_That_Has_Passed_Never_Gives_A_Zero_Delay(double due)
    {
        _timer.ArmFor(due);
        await Assert.That(_bridge.WakeDelayMs).IsEqualTo(1);
    }

    [Test]
    public async Task Clear_Stops_A_Timer_That_Runs_And_Calls_Nothing_Without_One()
    {
        _timer.Clear();
        await Assert.That(_bridge.Log).IsEmpty();

        _timer.ArmFor(1500);
        _timer.Clear();
        _timer.Clear();

        await Assert.That(_timer.DueMs).IsNull();
        await Assert.That(_bridge.Log).IsEquivalentTo(["armWake 500", "clearWake"], CollectionOrdering.Matching);
    }
}

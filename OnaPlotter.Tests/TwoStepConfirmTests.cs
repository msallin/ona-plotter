using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Arm-then-confirm gate behind the M (clear MOB) and A (raise anchor)
/// keyboard shortcuts. Boundaries sit on the 3 s window edge.
/// </summary>
public class TwoStepConfirmTests
{
    private static (TwoStepConfirm Gate, FakeTimeProvider Time) Create()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        return (new TwoStepConfirm(time), time);
    }

    [Test]
    public async Task FirstPress_Arms_DoesNotConfirm()
    {
        var (gate, _) = Create();
        await Assert.That(gate.Press()).IsFalse();
        await Assert.That(gate.IsArmed).IsTrue();
    }

    [Test]
    public async Task SecondPress_JustBeforeWindowEnd_Confirms()
    {
        var (gate, time) = Create();
        gate.Press();
        time.Advance(TwoStepConfirm.Window - TimeSpan.FromMilliseconds(1));
        await Assert.That(gate.Press()).IsTrue();
        await Assert.That(gate.IsArmed).IsFalse();
    }

    [Test]
    public async Task SecondPress_AtWindowEnd_ReArms_Instead_Of_Confirming()
    {
        // A key pressed exactly when the countdown runs out must not
        // complete the action; it starts a fresh arm.
        var (gate, time) = Create();
        gate.Press();
        time.Advance(TwoStepConfirm.Window);
        await Assert.That(gate.Press()).IsFalse();
        await Assert.That(gate.IsArmed).IsTrue();
    }

    [Test]
    public async Task ThirdPress_After_Confirm_Arms_Again()
    {
        // Helm double-taps M to clear, then later presses M once by
        // accident: that single press must only arm.
        var (gate, _) = Create();
        gate.Press();
        gate.Press();
        await Assert.That(gate.Press()).IsFalse();
    }

    [Test]
    public async Task Reset_Drops_Pending_Arm()
    {
        var (gate, _) = Create();
        gate.Press();
        gate.Reset();
        await Assert.That(gate.IsArmed).IsFalse();
        await Assert.That(gate.Press()).IsFalse();
    }

    [Test]
    public async Task Allows_Harmless_Direction_Runs_At_Once()
    {
        // A with no anchor down: drop on the first press.
        var (gate, _) = Create();
        await Assert.That(gate.Allows(destructive: false)).IsTrue();
        await Assert.That(gate.IsArmed).IsFalse();
    }

    [Test]
    public async Task Allows_Destructive_Direction_Needs_Two_Presses()
    {
        // A with the anchor watch on: first press arms, second raises.
        var (gate, _) = Create();
        await Assert.That(gate.Allows(destructive: true)).IsFalse();
        await Assert.That(gate.Allows(destructive: true)).IsTrue();
    }

    [Test]
    public async Task Allows_Harmless_Press_Drops_A_Stale_Arm()
    {
        // M armed against a live MOB, the MOB is cleared on another
        // plotter, M drops a new MOB, then a later M on the new MOB
        // must only arm, not clear it.
        var (gate, _) = Create();
        gate.Allows(destructive: true);
        gate.Allows(destructive: false);
        await Assert.That(gate.Allows(destructive: true)).IsFalse();
    }

    [Test]
    public async Task An_Arm_Left_Alone_Says_So_Once_After_The_Window()
    {
        var time = new FakeTimeProvider();
        int expired = 0;
        var gate = new TwoStepConfirm(time, () => expired++);
        gate.Press();

        time.Advance(TwoStepConfirm.Window - TimeSpan.FromMilliseconds(1));
        await Assert.That(expired).IsEqualTo(0);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That((expired, gate.IsArmed)).IsEqualTo((1, false));
        time.Advance(TwoStepConfirm.Window);
        await Assert.That(expired).IsEqualTo(1);
    }

    [Test]
    [Arguments("confirm")]
    [Arguments("reset")]
    [Arguments("dispose")]
    public async Task An_Arm_That_Ended_Says_Nothing(string end)
    {
        var time = new FakeTimeProvider();
        int expired = 0;
        var gate = new TwoStepConfirm(time, () => expired++);
        gate.Press();

        switch (end)
        {
            case "confirm": gate.Press(); break;
            case "reset": gate.Reset(); break;
            default: gate.Dispose(); break;
        }
        time.Advance(TwoStepConfirm.Window);

        await Assert.That(expired).IsEqualTo(0);
    }

    /// <summary>A clock that stands still, so a timer's callback comes before
    /// the window is over.</summary>
    private sealed class EarlyTimers : TimeProvider
    {
        public Action Fire { get; private set; } = () => { };

        public override long GetTimestamp() => 0;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Fire = () => callback(state);
            return new FakeTimeProvider().CreateTimer(_ => { }, null, dueTime, period);
        }
    }

    [Test]
    public async Task ATimerThatFiresAMomentEarly_StillDisarms()
    {
        var time = new EarlyTimers();
        bool? armed = null;
        TwoStepConfirm gate = null!;
        gate = new TwoStepConfirm(time, () => armed = gate.IsArmed);
        gate.Press();

        time.Fire();

        await Assert.That(armed).IsFalse();
    }
}

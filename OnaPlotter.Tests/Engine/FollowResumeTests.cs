using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="FollowResume"/>: when the wait runs, stands still,
/// starts anew and ends. What arms, touches and ends it on the chart is in
/// <see cref="ViewFollowTests"/>.</summary>
public class FollowResumeTests
{
    private sealed class Rig : IDisposable
    {
        public Rig(int delaySeconds = 10)
        {
            Resume = new FollowResume(Time, () => MayResume, () => Resumed++, () => Armed.Add(Resume!.IsArmed));
            Resume.SetDelay(TimeSpan.FromSeconds(delaySeconds));
        }

        public FakeTimeProvider Time { get; } = new();
        public FollowResume Resume { get; }
        public bool MayResume { get; set; } = true;
        public int Resumed { get; private set; }
        public List<bool> Armed { get; } = [];

        /// <summary>How often it has resumed after this many seconds more.</summary>
        public int After(int seconds)
        {
            Time.Advance(TimeSpan.FromSeconds(seconds));
            return Resumed;
        }

        public void Dispose() => Resume.Dispose();
    }

    [Test]
    public async Task It_Resumes_Once_The_Delay_After_It_Was_Armed()
    {
        using var r = new Rig();
        await Assert.That(r.After(60)).IsEqualTo(0);
        r.Resume.Arm();
        await Assert.That(r.After(9)).IsEqualTo(0);
        await Assert.That(r.After(1)).IsEqualTo(1);
        await Assert.That(r.After(60)).IsEqualTo(1);
        await Assert.That(string.Join(" ", r.Armed)).IsEqualTo("True False");
    }

    [Test]
    public async Task A_Zero_Delay_Never_Resumes()
    {
        using var r = new Rig(0);
        r.Resume.Arm();
        await Assert.That(r.After(1000)).IsEqualTo(0);
        await Assert.That(r.Armed).IsEmpty();
        await Assert.That(() => r.Resume.SetDelay(TimeSpan.FromSeconds(-1))).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0, 0)]
    [Arguments(5, 1)]
    [Arguments(30, 0)]
    public async Task Another_Delay_Counts_At_Once(int seconds, int resumedAfter9)
    {
        using var r = new Rig();
        r.Resume.Arm();
        r.After(8);
        r.Resume.SetDelay(TimeSpan.FromSeconds(seconds));
        await Assert.That(r.Resume.IsArmed).IsEqualTo(seconds > 0);
        await Assert.That(r.After(9)).IsEqualTo(resumedAfter9);
    }

    [Test]
    public async Task A_Hold_Stops_The_Wait_Which_Then_Starts_Anew()
    {
        using var r = new Rig();
        r.Resume.Arm();
        r.After(9);
        r.Resume.Hold(true);
        r.Resume.Restart();
        await Assert.That(r.After(1000)).IsEqualTo(0);
        await Assert.That(r.Resume.IsArmed).IsTrue();
        r.Resume.Hold(false);
        await Assert.That(r.After(9)).IsEqualTo(0);
        await Assert.That(r.After(1)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Chart_That_May_Not_Move_Waits_Once_More()
    {
        using var r = new Rig();
        r.Resume.Arm();
        r.MayResume = false;
        await Assert.That(r.After(10)).IsEqualTo(0);
        r.MayResume = true;
        await Assert.That(r.After(9)).IsEqualTo(0);
        await Assert.That(r.After(1)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Cancelled_Wait_Resumes_Nothing()
    {
        using var r = new Rig();
        r.Resume.Arm();
        r.Resume.Cancel();
        r.Resume.Restart();
        await Assert.That(r.After(60)).IsEqualTo(0);
    }

    // Timers that run out together have their callbacks queued: a touch of the
    // chart may come before one of them.
    [Test]
    public async Task A_Timer_That_Ran_Out_Just_Before_A_Hold_Or_A_Cancel_Resumes_Nothing()
    {
        var time = new LateTimers();
        int resumed = 0;
        using var resume = new FollowResume(time, () => true, () => resumed++, () => { });
        resume.SetDelay(TimeSpan.FromSeconds(10));
        resume.Arm();

        resume.Hold(true);
        time.RunOut();
        await Assert.That((resumed, resume.IsArmed)).IsEqualTo((0, true));

        resume.Hold(false);
        resume.Cancel();
        time.RunOut();
        await Assert.That(resumed).IsEqualTo(0);
    }

    // A timer that runs out when told, whatever it was set to.
    private sealed class LateTimers : TimeProvider
    {
        public Action RunOut { get; private set; } = () => { };

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            RunOut = () => callback(state);
            return base.CreateTimer(static _ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }
}

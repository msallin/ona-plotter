using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests;

/// <summary>Pins when a request may go out again after failures, after an
/// answer to wait for, and after a success.</summary>
public class RetryScheduleTests
{
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static RetrySchedule Create() => new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));

    [Test]
    public async Task EachFailureDoublesTheWait_UpToTheLongest_UntilAReset()
    {
        var schedule = Create();
        await Assert.That(schedule.IsDue(Now)).IsTrue();

        foreach (int minutes in new[] { 1, 2, 4, 5, 5 })
        {
            schedule.Failed(Now);
            await Assert.That(schedule.IsDue(Now.AddMinutes(minutes).AddTicks(-1))).IsFalse();
            await Assert.That(schedule.IsDue(Now.AddMinutes(minutes))).IsTrue();
        }

        schedule.Reset();
        await Assert.That(schedule.IsDue(Now)).IsTrue();
        schedule.Failed(Now);
        await Assert.That(schedule.IsDue(Now.AddMinutes(1))).IsTrue();
    }

    [Test]
    public async Task WaitUntil_IsNoFailure()
    {
        var schedule = Create();

        schedule.WaitUntil(Now.AddMinutes(10));
        await Assert.That(schedule.IsDue(Now.AddMinutes(10).AddTicks(-1))).IsFalse();
        await Assert.That(schedule.IsDue(Now.AddMinutes(10))).IsTrue();

        schedule.Failed(Now);
        await Assert.That(schedule.IsDue(Now.AddMinutes(1))).IsTrue();
    }
}

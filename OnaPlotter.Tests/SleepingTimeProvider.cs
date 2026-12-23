namespace OnaPlotter.Tests;

/// <summary>A clock of a device that can sleep: the wall time goes on,
/// timestamps and timers stand still.</summary>
internal class SleepingTimeProvider() : TimerAwareFakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow))
{
    private TimeSpan _asleep;

    /// <summary>Negative: the wall clock is set back instead.</summary>
    public void Sleeps(TimeSpan time) => _asleep += time;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _asleep;

    public override long GetTimestamp() => base.GetUtcNow().Ticks;
}

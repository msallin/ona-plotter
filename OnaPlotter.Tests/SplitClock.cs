namespace OnaPlotter.Tests;

/// <summary>A clock whose wall time and monotonic time move independently,
/// as on a tablet whose clock is stepped, or that slept. Set
/// <see cref="Wall"/> and <see cref="Monotonic"/> directly.</summary>
internal sealed class SplitClock : TimeProvider
{
    public DateTime Wall = TestClock.FixedUtcNow;
    public TimeSpan Monotonic = TimeSpan.FromHours(1);
    public override DateTimeOffset GetUtcNow() => new(Wall);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Monotonic.Ticks;
}

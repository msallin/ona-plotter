namespace OnaPlotter.Utilities;

/// <summary>
/// One instant on both clocks. While the device sleeps the monotonic one
/// may stand still, and the wall clock may be set at any time, so neither
/// alone tells how old something is.
/// </summary>
public readonly record struct ClockMoment(long Timestamp, DateTimeOffset Utc)
{
    public static ClockMoment Now(TimeProvider time) => new(time.GetTimestamp(), time.GetUtcNow());

    /// <summary>Time since <paramref name="earlier"/> by whichever clock ran
    /// further.</summary>
    public TimeSpan Since(ClockMoment earlier, TimeProvider time)
    {
        TimeSpan monotonic = time.GetElapsedTime(earlier.Timestamp, Timestamp);
        TimeSpan wall = Utc - earlier.Utc;
        return new TimeSpan(Math.Max(wall.Ticks, monotonic.Ticks));
    }

    /// <summary>What the monotonic clock missed since
    /// <paramref name="earlier"/>: the time asleep on a device that stops
    /// it, or the step of a wall clock set forward. Never negative.</summary>
    public TimeSpan MissedSince(ClockMoment earlier, TimeProvider time) =>
        Since(earlier, time) - time.GetElapsedTime(earlier.Timestamp, Timestamp);
}

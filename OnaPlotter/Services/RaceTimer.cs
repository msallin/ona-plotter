using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>The countdown to the start of a race. <paramref name="tick"/>
/// is called when it starts, at each second to the gun and at the gun, and
/// when it is ended: the <see cref="Label"/> has moved on.</summary>
internal sealed class RaceTimer(TimeProvider time, Action tick) : IAsyncDisposable
{
    internal static readonly TimeSpan Countdown = TimeSpan.FromMinutes(5);

    private ClockMoment _started;
    // There while a countdown runs.
    private ITimer? _timer;

    public bool Active => _timer is not null;

    /// <summary>The time left as minutes and seconds, rounded up so that no
    /// time shows as gone before it is; "GO!" from the gun on; empty while
    /// no countdown runs.</summary>
    public string Label
    {
        get
        {
            if (!Active) return "";
            var left = Left();
            if (left <= TimeSpan.Zero) return "GO!";
            long seconds = (left.Ticks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond;
            return $"{seconds / 60}:{seconds % 60:D2}";
        }
    }

    /// <summary>Starts a new countdown, or ends the one that runs.</summary>
    public void Toggle()
    {
        if (_timer is { } running)
        {
            running.Dispose();
            _timer = null;
        }
        else
        {
            _started = ClockMoment.Now(time);
            _timer = time.CreateTimer(_ => Tick(), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        }
        tick();
    }

    public ValueTask DisposeAsync() => _timer?.DisposeAsync() ?? ValueTask.CompletedTask;

    private TimeSpan Left() => Countdown - ClockMoment.Now(time).Since(_started, time);

    // One shot to the next whole second left: a periodic timer drifts from
    // the gun by every late tick. None after the gun, where nothing changes.
    private void Tick()
    {
        var left = Left();
        if (left > TimeSpan.Zero)
        {
            // Whole milliseconds, rounded up: a timer drops the rest and
            // would fire just short of the second.
            long toSecond = (left.Ticks - 1) % TimeSpan.TicksPerSecond + 1;
            double ms = Math.Ceiling(toSecond / (double)TimeSpan.TicksPerMillisecond);
            _timer!.Change(TimeSpan.FromMilliseconds(ms), Timeout.InfiniteTimeSpan);
        }
        tick();
    }
}

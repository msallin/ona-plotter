namespace OnaPlotter.Services;

/// <summary>The countdown to the start of a race. <paramref name="tick"/>
/// is called at the start, every second while it runs and at the end: the
/// <see cref="Label"/> has moved on.</summary>
internal sealed class RaceTimer(TimeProvider time, Action tick) : IAsyncDisposable
{
    internal static readonly TimeSpan Countdown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private DateTimeOffset? _start;
    private ITimer? _timer;

    public bool Active => _start is not null;

    /// <summary>The time left as minutes and seconds, "GO!" from the start
    /// on; empty while no countdown runs.</summary>
    public string Label
    {
        get
        {
            if (_start is not { } start) return "";
            var left = start - time.GetUtcNow();
            return left <= TimeSpan.Zero ? "GO!" : $"{(int)left.TotalMinutes}:{left.Seconds:D2}";
        }
    }

    /// <summary>Starts a new countdown, or ends the one that runs.</summary>
    public void Toggle()
    {
        if (Active)
        {
            _start = null;
            _timer?.Dispose();
            tick();
        }
        else
        {
            _start = time.GetUtcNow() + Countdown;
            _timer = time.CreateTimer(_ => tick(), null, TimeSpan.Zero, TickInterval);
        }
    }

    public ValueTask DisposeAsync() => _timer?.DisposeAsync() ?? ValueTask.CompletedTask;
}

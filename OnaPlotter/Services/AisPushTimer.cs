namespace OnaPlotter.Services;

/// <summary>
/// When the chart page pushes its AIS targets: <see cref="InitialDelay"/>
/// after the page, or a new link, starts it, then every
/// <see cref="Interval"/>. Not at all while the page is hidden: a
/// long-hidden tab would otherwise drain its queued ticks back to back at
/// the show and trip Chrome's "page unresponsive" dialog.
/// </summary>
internal sealed class AisPushTimer : IAsyncDisposable
{
    /// <summary>Room for the page's layout, or for the vessels a new link
    /// replays, before the push.</summary>
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    private readonly ITimer _timer;
    private bool _hidden;

    public AisPushTimer(TimeProvider time, bool hidden, Action push)
    {
        _hidden = hidden;
        _timer = time.CreateTimer(_ => push(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Restart();
    }

    /// <summary>The page was hidden or shown; told the same twice, the
    /// pushes keep their pace.</summary>
    public void SetHidden(bool hidden)
    {
        if (hidden == _hidden) return;
        _hidden = hidden;
        if (hidden) _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        else Restart();
    }

    /// <summary>The next push comes after the initial delay, not up to a
    /// whole interval later.</summary>
    public void Restart()
    {
        if (!_hidden) _timer.Change(InitialDelay, Interval);
    }

    public ValueTask DisposeAsync() => _timer.DisposeAsync();
}

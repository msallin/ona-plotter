namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The wait after which a chart the helm panned off the boat follows it
/// again. It is armed by a pan of the helm's own and counts from the last
/// touch (<see cref="Restart"/>). While the helm reads or works on the chart
/// (<see cref="IsHeld"/>) it stands still, and starts anew after that. At the
/// end it asks whether the chart may move now; if not, it waits once more.
/// <para>A timer on the injected <see cref="TimeProvider"/>: the wait runs no
/// frames.</para>
/// </summary>
public sealed class FollowResume : IDisposable
{
    private readonly Func<bool> _mayResume;
    private readonly Action _resume;
    private readonly Action _armedChanged;
    private readonly ITimer _timer;
    private TimeSpan _delay;

    /// <param name="time">The wait's clock.</param>
    /// <param name="mayResume">Whether nothing moves the chart now.</param>
    /// <param name="resume">Follows the boat again; the wait is over by
    /// then.</param>
    /// <param name="armedChanged">Told when <see cref="IsArmed"/>
    /// changed.</param>
    public FollowResume(TimeProvider time, Func<bool> mayResume, Action resume, Action armedChanged)
    {
        ArgumentNullException.ThrowIfNull(time);
        _mayResume = mayResume ?? throw new ArgumentNullException(nameof(mayResume));
        _resume = resume ?? throw new ArgumentNullException(nameof(resume));
        _armedChanged = armedChanged ?? throw new ArgumentNullException(nameof(armedChanged));
        _timer = time.CreateTimer(static s => ((FollowResume)s!).OnDue(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The boat will be followed again.</summary>
    public bool IsArmed { get; private set; }

    /// <summary>The helm reads or works on the chart: it stays where it
    /// is.</summary>
    public bool IsHeld { get; private set; }

    /// <summary>How long to wait; zero never resumes, and ends a wait under
    /// way.</summary>
    public void SetDelay(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay), delay, "the wait must not be negative");
        if (delay == _delay) return;
        _delay = delay;
        if (delay == TimeSpan.Zero) Cancel();
        else Restart();
    }

    /// <summary>The helm panned the chart off the boat.</summary>
    public void Arm()
    {
        if (_delay == TimeSpan.Zero) return;
        SetArmed(true);
        Restart();
    }

    /// <summary>Counts anew, when armed.</summary>
    public void Restart()
    {
        if (IsArmed) _timer.Change(IsHeld ? Timeout.InfiniteTimeSpan : _delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The boat is not to be followed again by itself.</summary>
    public void Cancel()
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        SetArmed(false);
    }

    /// <summary>Holds the wait, or lets it start anew.</summary>
    public void Hold(bool held)
    {
        if (held == IsHeld) return;
        IsHeld = held;
        Restart();
    }

    public void Dispose() => _timer.Dispose();

    private void OnDue()
    {
        if (!IsArmed || IsHeld) return;
        if (!_mayResume())
        {
            Restart();
            return;
        }
        SetArmed(false);
        _resume();
    }

    private void SetArmed(bool armed)
    {
        if (armed == IsArmed) return;
        IsArmed = armed;
        _armedChanged();
    }
}

namespace OnaPlotter.Services.Map;

/// <summary>
/// The time the forecasts on the chart are shown for: now, or a whole hour up
/// to <see cref="MaxSteps"/> ahead. One for every forecast on the chart, so
/// two of them never show two times. An hour that was chosen and has begun is
/// now again: the chart never shows the past unnoticed.
/// </summary>
public sealed class ForecastTime : IDisposable
{
    /// <summary>The furthest hour, in steps from now.</summary>
    public const int MaxSteps = 48;

    /// <summary>How often "now" moves on while the clock runs
    /// (<see cref="Run"/>), and at each full hour besides: the steps count
    /// from there.</summary>
    internal static readonly TimeSpan Tick = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private DateTime? _chosen;
    private bool _running;

    public ForecastTime(TimeProvider time)
    {
        _time = time;
        _timer = time.CreateTimer(_ => OnTick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Another time is to be shown: the helm chose one, or the clock
    /// went on.</summary>
    public event Action? Changed;

    /// <summary>The hour chosen; null for now.</summary>
    public DateTime? ChosenUtc => _chosen > NowUtc ? _chosen : null;

    /// <summary>The time to show.</summary>
    public DateTime TargetUtc => ChosenUtc ?? NowUtc;

    /// <summary>The steps from now to the time shown: 0 for now, 1 for the
    /// next whole hour.</summary>
    public int Step => ChosenUtc is { } chosen ? (int)Math.Round((chosen - ThisHour).TotalHours) : 0;

    /// <summary>
    /// Shows now (0) or a whole hour, at most <see cref="MaxSteps"/> ahead.
    /// <code>
    /// at 11:50:  0 -> now    1 -> 12:00    3 -> 14:00
    /// </code>
    /// </summary>
    public void Choose(int step)
    {
        step = Math.Clamp(step, 0, MaxSteps);
        DateTime? chosen = step == 0 ? null : ThisHour.AddHours(step);
        if (chosen == ChosenUtc) return;
        _chosen = chosen;
        Schedule();
        Changed?.Invoke();
    }

    /// <summary>Lets the clock move the time shown, or stops it: while no
    /// forecast is on the chart, or nobody sees it. Tells nobody; one who
    /// looks again after a stop calls <see cref="Refresh"/>.</summary>
    public void Run(bool running)
    {
        if (running == _running) return;
        _running = running;
        Schedule();
    }

    /// <summary>Has the time shown brought up to the clock.</summary>
    public void Refresh()
    {
        Schedule();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _running = false;
        _timer.Dispose();
    }

    private DateTime NowUtc => _time.GetUtcNow().UtcDateTime;

    private DateTime ThisHour
    {
        get
        {
            var now = NowUtc;
            return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerHour));
        }
    }

    private void OnTick()
    {
        if (_running) Refresh();
    }

    // The next tick, or the next full hour, when a chosen one may begin.
    private void Schedule()
    {
        var due = Timeout.InfiniteTimeSpan;
        if (_running)
        {
            var toFullHour = TimeSpan.FromTicks(TimeSpan.TicksPerHour - NowUtc.Ticks % TimeSpan.TicksPerHour);
            due = toFullHour < Tick ? toFullHour : Tick;
        }
        _timer.Change(due, Timeout.InfiniteTimeSpan);
    }
}

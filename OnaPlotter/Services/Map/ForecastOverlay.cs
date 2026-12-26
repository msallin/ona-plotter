using OnaPlotter.Engine;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// What the forecasts on the chart have in common: the switch, the view, the
/// time, the link, the page's visibility, the one timer for whatever is due
/// later, and what the helm is told.
///
/// <para><b>One pass</b> (<see cref="Pass"/>) does it all: it draws what is
/// held for the view and the time and asks for the rest. It runs for a new
/// view, another time, a reconnect, the timer and each answer, so it must be
/// cheap when nothing is due. <see cref="NextTryUtc"/> then says when it has
/// something to do without any of these.</para>
///
/// <para>Not thread safe: the page, the timers and the answers share the one
/// WASM thread.</para>
///
/// <para>When adding a forecast: derive its controller from this, make it in
/// <see cref="ForecastOverlays"/>, and give its <see cref="ForecastKind"/> the
/// texts of the bar (<c>ForecastBarText</c>).</para>
/// </summary>
public abstract class ForecastOverlay : IDisposable
{
    private readonly ITimer _due;
    private readonly ILogger _logger;
    private CancellationTokenSource _requests = new();
    private bool _hidden;
    private bool _disposed;

    protected ForecastOverlay(ForecastKind kind, ForecastTime when, TimeProvider time, ILogger logger)
    {
        Kind = kind;
        When = when;
        Time = time;
        _logger = logger;
        _due = time.CreateTimer(_ => ShowUnasked(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        When.Changed += HandleTimeChanged;
    }

    /// <summary>What it forecasts.</summary>
    public ForecastKind Kind { get; }

    /// <summary>Whether it is on the chart.</summary>
    public bool Enabled { get; private set; }

    /// <summary>What the helm should know about it.</summary>
    public ForecastStatus Status { get; private set; }

    /// <summary><see cref="Status"/> is another one.</summary>
    public event Action? StatusChanged;

    /// <summary>The time it is shown for.</summary>
    protected ForecastTime When { get; }

    protected TimeProvider Time { get; }

    protected DateTime NowUtc => Time.GetUtcNow().UtcDateTime;

    /// <summary>What the chart shows; null before it is known.</summary>
    protected GeoBounds? View { get; private set; }

    /// <summary>The zoom of <see cref="View"/>.</summary>
    protected double Zoom { get; private set; }

    /// <summary>Whether the server answers.</summary>
    protected bool Connected { get; private set; } = true;

    /// <summary>Whether anybody sees a forecast that the server would be asked
    /// for: it is on, the page is there and shown, and the link is up.</summary>
    protected bool MayAsk => Enabled && !_disposed && !_hidden && Connected;

    /// <summary>Ends when what was asked is not wanted any more
    /// (<see cref="ForgetRequests"/>).</summary>
    protected CancellationToken Requests => _requests.Token;

    /// <summary>Puts it on the chart or takes it off.</summary>
    public void SetEnabled(bool enabled)
    {
        if (_disposed || enabled == Enabled) return;
        Enabled = enabled;
        if (enabled)
        {
            LayOut();
            Show();
            return;
        }
        ForgetRequests();
        TakeOff();
        UpdateStatus();
    }

    /// <summary>The chart shows another view.</summary>
    public void SetView(GeoBounds view, double zoom)
    {
        View = view;
        Zoom = zoom;
        if (!Enabled) return;
        LayOut();
        Show();
    }

    /// <summary>Whether nobody sees the page. Who shows it again has the time
    /// refreshed (<see cref="ForecastTime.Refresh"/>), which catches
    /// up.</summary>
    public virtual void SetHidden(bool hidden) => _hidden = hidden;

    /// <summary>Whether the server answers. A reconnect asks again at
    /// once, whatever failed before.</summary>
    public void SetConnected(bool connected)
    {
        if (_disposed || (connected == Connected && !HasFailures)) return;
        Connected = connected;
        // The failures of the old link, and those it still has to come.
        if (connected) ForgetRequests();
        Show();
    }

    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        When.Changed -= HandleTimeChanged;
        _requests.Cancel();
        _requests.Dispose();
        _due.Dispose();
    }

    /// <summary>Draws what is held for the view and the time, and asks for
    /// the rest.</summary>
    protected abstract void Pass();

    /// <summary>When the next <see cref="Pass"/> is due without another
    /// event, as of the last one; null for never.</summary>
    protected abstract DateTime? NextTryUtc { get; }

    /// <summary>Whether a request failed since the last success.</summary>
    protected abstract bool HasFailures { get; }

    /// <summary>What the helm should know, while it is on.</summary>
    protected abstract ForecastStatus StatusNow();

    /// <summary>Takes it off the chart.</summary>
    protected abstract void TakeOff();

    /// <summary>The view is another one, or it was just switched on.</summary>
    protected virtual void LayOut() { }

    /// <summary>The time shown is another one, or the clock went on.</summary>
    protected virtual void HandleTimeChanged() => ShowUnasked();

    /// <summary>Drops what is on its way and every failure, so that the next
    /// <see cref="Pass"/> asks at once.</summary>
    protected virtual void ForgetRequests()
    {
        _due.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        CancelRequests();
    }

    /// <summary>Drops what is on its way.</summary>
    protected void CancelRequests()
    {
        _requests.Cancel();
        _requests.Dispose();
        _requests = new CancellationTokenSource();
    }

    /// <summary>Runs a <see cref="Pass"/> for a timer, an event or an answer:
    /// nobody is there to tell the helm that the chart failed.</summary>
    protected void ShowUnasked()
    {
        try
        {
            Show();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Showing the forecast {Kind} failed", Kind);
        }
    }

    protected void UpdateStatus()
    {
        var status = Enabled ? StatusNow() : new ForecastStatus(ForecastState.Off);
        if (status == Status) return;
        Status = status;
        StatusChanged?.Invoke();
    }

    /// <summary>How long to wait after so many failures in a row.</summary>
    protected static TimeSpan Wait(int failures, TimeSpan first, TimeSpan longest) =>
        TimeSpan.FromMilliseconds(Backoff.Delay(first.TotalMilliseconds, failures, longest.TotalMilliseconds));

    private void Show()
    {
        if (!Enabled || _disposed) return;
        Pass();
        var wait = Timeout.InfiniteTimeSpan;
        if (NextTryUtc is { } next)
        {
            // Drawing took time: the moment may have passed meanwhile.
            wait = next - NowUtc;
            if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        }
        _due.Change(wait, Timeout.InfiniteTimeSpan);
        UpdateStatus();
    }
}

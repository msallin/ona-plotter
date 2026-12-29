using OnaPlotter.Engine.Facades;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The rain radar on the chart: the switch, the opacity, the newest picture
/// (<see cref="RainRadarSource"/>) and how old the one drawn is. An empty or
/// an old picture reads as "no rain", so whatever keeps the rain of now off
/// the chart is said, in the Layers panel (<see cref="Status"/>) and in a
/// notice, as the panel may be closed.
///
/// <para>While it is on it looks every <see cref="LookInterval"/>, and reads
/// the index when that is due: every <see cref="ReadInterval"/>, sooner after
/// a failure. The switch stays as the helm set it, whatever comes of
/// that.</para>
///
/// <para>Lifetime: one per visit to the Map page, which disposes it. Not
/// thread safe: the page, the chart's frame and the loop share the one WASM
/// thread.</para>
/// </summary>
public sealed class WeatherOverlayController : IDisposable
{
    /// <summary>How often the age of the picture is looked at. One that is not
    /// in full on the chart after as long is said to be so.</summary>
    public static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(30);

    /// <summary>How often the index is read; also the longest wait after a
    /// failure.</summary>
    public static readonly TimeSpan ReadInterval = TimeSpan.FromMinutes(5);

    /// <summary>The wait after the first failure.</summary>
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);

    /// <summary>A picture older than this is said to be old.</summary>
    public static readonly TimeSpan OldAfter = TimeSpan.FromMinutes(30);

    /// <summary>A picture older than this is taken off the chart. The service
    /// deletes it at about that age, and its tiles would go missing one by
    /// one as the chart moves.</summary>
    public static readonly TimeSpan GoneAfter = TimeSpan.FromHours(2);

    private const string Loading = "Loading the rain radar";

    [Flags]
    private enum Trouble { None = 0, Old = 1, Incomplete = 2, Unavailable = 4 }

    private readonly IMapLayerSource _map;
    private readonly IAppSettings _settings;
    private readonly RainRadarSource _source;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly StandingNotice _notice;
    // While it is on.
    private CancellationTokenSource? _run;
    // What the slider shows: ahead of the setting during a drag.
    private double _opacity;
    // The last try to get a picture onto the chart failed.
    private bool _failed;
    // Since when the picture on the chart is not there in full.
    private ClockMoment? _loadingSince;
    // The picture that last was: a pan does not make it a new one.
    private WeatherFrame? _loaded;
    private Trouble _trouble;
    // What of it the helm tapped away.
    private Trouble _tapped;

    public WeatherOverlayController(IMapLayerSource map, IAppSettings settings, RainRadarSource source,
        IToastService toasts, TimeProvider time, ILogger logger)
    {
        _map = map;
        _settings = settings;
        _source = source;
        _time = time;
        _logger = logger;
        _notice = new StandingNotice(toasts);
    }

    /// <summary>Whether the helm has it on.</summary>
    public bool Visible => _run is not null;

    /// <summary>Of when the rain on the chart is, or why there is none, e.g.
    /// "Rain at 14:20"; null while it is off.</summary>
    public string? Status { get; private set; }

    /// <summary><see cref="Status"/> is another one.</summary>
    public event Action? StatusChanged;

    /// <summary>The loop, or the last one, so tests can await its end.</summary>
    internal Task Running { get; private set; } = Task.CompletedTask;

    /// <summary>Switches it on or off.</summary>
    public void Toggle(bool enabled)
    {
        if (enabled == Visible) return;
        if (enabled)
        {
            _opacity = _settings.WeatherOverlayOpacity;
            _run = new CancellationTokenSource();
            Running = RunAsync(_run.Token);
            return;
        }
        Stop();
        _map.Layers.Weather.ClearWeatherOverlay();
    }

    /// <summary>
    /// Slider drag tick: shows the opacity on the chart without
    /// persisting it, as a drag of one second makes about 20 of them.
    /// <see cref="CommitOpacityAsync"/> lands the final value on release.
    /// </summary>
    public void PreviewOpacity(int percent)
    {
        if (!Visible) return;
        _opacity = WeatherOpacity.PercentToFraction(percent);
        _map.Layers.Weather.SetWeatherOverlayOpacity(_opacity);
    }

    /// <summary>Slider released: persist the final value via
    /// <see cref="IAppSettings"/> (round-trips to localStorage).</summary>
    public Task CommitOpacityAsync(int percent) =>
        _settings.SetWeatherOverlayOpacityAsync(WeatherOpacity.PercentToFraction(percent));

    /// <summary>Says anew how old the picture on the chart is: also for
    /// <see cref="IWeatherLayer.DrawnChanged"/>.</summary>
    public void UpdateStatus()
    {
        if (!Visible) return;
        var weather = _map.Layers.Weather;
        var now = ClockMoment.Now(_time);
        if (weather.Drawn is null || weather.DrawnInFull)
        {
            _loadingSince = null;
            _loaded = weather.Drawn;
        }
        else _loadingSince ??= now;
        bool incomplete = _loadingSince is { } since && now.Since(since, _time) >= LookInterval;
        var (trouble, text) = weather.Drawn is { } drawn ? Of(drawn, now.Utc.UtcDateTime, incomplete)
            : _failed ? (Trouble.Unavailable, "Rain radar unavailable")
            : (Trouble.None, Loading);
        Tell(trouble, text);
    }

    private (Trouble, string) Of(WeatherFrame drawn, DateTime nowUtc, bool incomplete)
    {
        string at = WeatherFormat.Clock(drawn.TimeUtc, nowUtc, _time.LocalTimeZone);
        var age = nowUtc - drawn.TimeUtc;
        var trouble = (age > OldAfter ? Trouble.Old : Trouble.None) | (incomplete ? Trouble.Incomplete : Trouble.None);
        if (trouble == Trouble.None) return (trouble, drawn == _loaded ? $"Rain at {at}" : Loading);
        // In steps of five minutes: each new text is a new toast.
        string old = trouble.HasFlag(Trouble.Old) ? FormattableString.Invariant($" ({(int)age.TotalMinutes / 5 * 5} min old)") : "";
        return (trouble, $"Rain radar from {at}{old}{(incomplete ? ", not loaded in full" : "")}");
    }

    /// <summary>The page leaves: reads nothing more and says nothing more. The
    /// chart goes with the page.</summary>
    public void Dispose()
    {
        StatusChanged = null;
        Stop();
    }

    private void Stop()
    {
        if (_run is not { } run) return;
        _run = null;
        run.Cancel();
        run.Dispose();
        _failed = false;
        _loadingSince = null;
        _loaded = null;
        Tell(Trouble.None, null);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        ClockMoment? readAt = null;
        var wait = TimeSpan.Zero;
        try
        {
            while (true)
            {
                try
                {
                    // Before the read: a newer picture would go with it.
                    if (ClearWhenGone()) readAt = null;
                    UpdateStatus();
                    var now = ClockMoment.Now(_time);
                    if (readAt is not { } last || now.Since(last, _time) >= wait)
                    {
                        readAt = now;
                        var newest = await _source.ReadNewestAsync(ct);
                        ct.ThrowIfCancellationRequested();
                        failures = newest is null ? failures + 1 : 0;
                        wait = failures == 0 ? ReadInterval : TimeSpan.FromMilliseconds(
                            Backoff.Delay(FirstRetry.TotalMilliseconds, failures, ReadInterval.TotalMilliseconds));
                        HandOver(newest);
                        UpdateStatus();
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // The chart failed; the loop must outlive it, and says so
                    // at the next look.
                    _failed = true;
                    _logger.LogError(ex, "Showing the rain radar failed");
                }
                await Task.Delay(LookInterval, _time, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Switched off, or the page left.
        }
    }

    // One the chart has dropped, because it did not load, is handed over again;
    // an index older than the last, from another cache of the service, is not
    // followed back.
    private void HandOver(WeatherFrame? newest)
    {
        _failed = newest is null || IsGone(newest);
        var weather = _map.Layers.Weather;
        if (_failed || newest == weather.Drawn || newest!.TimeUtc < weather.Drawn?.TimeUtc) return;
        weather.SetWeatherOverlay(newest, _opacity);
    }

    private bool ClearWhenGone()
    {
        if (_map.Layers.Weather.Drawn is not { } drawn || !IsGone(drawn)) return false;
        _map.Layers.Weather.ClearWeatherOverlay();
        // Until a read says otherwise.
        _failed = true;
        return true;
    }

    private bool IsGone(WeatherFrame frame) => _time.GetUtcNow().UtcDateTime - frame.TimeUtc > GoneAfter;

    private void Tell(Trouble trouble, string? text)
    {
        // A notice tapped away comes back for another trouble, not for the age.
        if (_notice.ForgetTapped()) _tapped |= _trouble;
        _tapped &= trouble;
        _trouble = trouble;
        _notice.Show(trouble == _tapped ? "" : text!);
        if (text == Status) return;
        Status = text;
        StatusChanged?.Invoke();
    }
}

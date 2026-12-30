using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The tidal current on the chart: the frame of <see cref="TidalCurrentSource"/>
/// for the view and the time of <see cref="ForecastTime"/>.
///
/// <para><b>What is shown</b> is of the time on the bar, now in steps of
/// <see cref="ForecastTime.Tick"/>. While a frame is on its way the one before
/// stays only when it says nothing wrong: the same time after a pan, and for now
/// one that is up to <see cref="NowLastsFor"/> old. Another hour clears the
/// chart until its currents are there.</para>
///
/// <para><b>Requests.</b> One at a time, for a <see cref="CurrentBox"/> around
/// the view; one that is not wanted any more is cancelled. Another time waits
/// <see cref="SettleTime"/>, so that a drag of the slider asks for the hour it
/// ends on. A frame older than <see cref="RefreshAfter"/> is asked for again
/// and stays meanwhile, one with nothing in view sooner
/// (<see cref="RefreshNothingAfter"/>).</para>
///
/// <para><b>Failures.</b> It asks again after a growing wait, which another
/// time or place starts anew unless the plugin itself is what is missing. A
/// reconnect asks again at once, and so does a page that is seen again: the helm
/// may come from downloading the data. A server that wants a login is asked
/// again only after a reconnect. <see cref="ForecastOverlay.Status"/> keeps the
/// failure until a success.</para>
/// </summary>
public sealed class CurrentOverlayController : ForecastOverlay
{
    /// <summary>A frame this old is asked for again: another dataset may have
    /// been downloaded.</summary>
    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(30);

    /// <summary>The same for one with nothing in view: somebody may be
    /// downloading the data at this moment.</summary>
    internal static readonly TimeSpan RefreshNothingAfter = TimeSpan.FromMinutes(2);

    /// <summary>One this old is called old: the refreshes failed.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);

    /// <summary>One this old is not shown any more.</summary>
    internal static readonly TimeSpan KeepFor = TimeSpan.FromHours(24);

    /// <summary>So long after its time a frame may stand for now, when there
    /// is none closer: a stream turns within the hour.</summary>
    internal static readonly TimeSpan NowLastsFor = TimeSpan.FromMinutes(20);

    internal static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(250);

    internal static readonly TimeSpan BackoffMin = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan BackoffMax = TimeSpan.FromMinutes(10);

    private readonly IMapLayerSource _map;
    private readonly TidalCurrentSource _currents;
    private readonly ILogger _logger;
    private readonly List<FlowSymbol> _symbols = [];

    private ViewSpan? _view;
    private CurrentBox _box;
    // What the chart shows, whether it is what it should show, and how much
    // of it is in view.
    private TidalCurrentFrame? _shown;
    private bool _isRightTime;
    private bool _coversView;
    private bool _anyInView;

    // What is on its way.
    private (CurrentBox Box, DateTime Time)? _asked;
    // Another time is asked for from here on.
    private DateTime _settledUtc;

    // The last answer, when it was a failure: for what, how often in a row, and
    // when to ask again.
    private CurrentsFailure? _failure;
    private (CurrentBox Box, DateTime Time) _failedFor;
    private int _failures;
    private DateTime _retryUtc;
    private DateTime? _nextTry;

    public CurrentOverlayController(IMapLayerSource map, TidalCurrentSource currents, ForecastTime when,
        TimeProvider time, ILogger logger) : base(ForecastKind.Current, when, time, logger)
    {
        _map = map;
        _currents = currents;
        _logger = logger;
    }

    protected override DateTime? NextTryUtc => _nextTry;

    protected override bool HasFailures => _failure is not null;

    // The plugin, not the request, is what is wrong.
    private bool IsRefused => _failure is CurrentsFailure.NoPlugin or CurrentsFailure.NoData;

    protected override void LayOut() => _view = View is { } view ? ViewSpan.Of(view) : null;

    protected override void TakeOff()
    {
        _shown = null;
        _map.Layers.Current.Clear();
    }

    public override void SetHidden(bool hidden)
    {
        base.SetHidden(hidden);
        if (hidden) return;
        _failures = 0;
        _retryUtc = NowUtc;
    }

    protected override void HandleTimeChanged()
    {
        _settledUtc = NowUtc + SettleTime;
        base.HandleTimeChanged();
    }

    protected override void ForgetRequests()
    {
        base.ForgetRequests();
        _asked = null;
        ClearFailure();
    }

    protected override void Pass()
    {
        _nextTry = null;
        if (_view is not { } view) return;
        var time = When.ChosenUtc ?? StepOf(NowUtc);
        var held = _currents.GetHeld(view, time, KeepFor);
        if (held is not null)
        {
            _shown = held;
            _box = held.Box;
        }
        else
        {
            if (!_box.Serves(view)) _box = CurrentBox.Around(view, Zoom);
            if (_shown is not null && !MayStay(_shown, time)) _shown = null;
        }
        _isRightTime = _shown?.TimeUtc == time;
        _coversView = _shown?.Box.Serves(view) == true;
        Draw(view);
        Ask(view, time, held);
    }

    // 11:57:30 -> 11:50, the last full step of the clock.
    private static DateTime StepOf(DateTime now) => now.AddTicks(-(now.Ticks % ForecastTime.Tick.Ticks));

    private bool MayStay(TidalCurrentFrame shown, DateTime time)
    {
        if (NowUtc - shown.FetchedUtc >= KeepFor) return false;
        if (shown.TimeUtc == time) return true;
        return When.ChosenUtc is null && shown.TimeUtc <= time && NowUtc - shown.TimeUtc < NowLastsFor;
    }

    private void Draw(in ViewSpan view)
    {
        _symbols.Clear();
        _anyInView = false;
        if (_shown is not null && !IsRefused)
        {
            // By index: a foreach over the interface allocates its enumerator.
            for (int i = 0; i < _shown.Currents.Count; i++)
            {
                var c = _shown.Currents[i];
                _symbols.Add(new FlowSymbol(c.Lat, c.Lon, c.SpeedMs, c.DirectionRad));
                _anyInView = _anyInView || view.Contains(c.Lat, c.Lon);
            }
        }
        _map.Layers.Current.Set(_symbols);
    }

    private void Ask(in ViewSpan view, DateTime time, TidalCurrentFrame? held)
    {
        var now = NowUtc;
        if (_asked is { } asked && (asked.Time != time || !asked.Box.Serves(view)))
        {
            CancelRequests();
            _asked = null;
        }
        // Draw has counted those of the held frame.
        var refresh = held?.FetchedUtc + (_anyInView ? RefreshAfter : RefreshNothingAfter);
        if (refresh > now && !IsRefused)
        {
            // The clock's next tick comes too late for it.
            if (!_anyInView && MayAsk) _nextTry = refresh;
            // All there: the next failure is a new one.
            if (_failure == CurrentsFailure.Transient) ClearFailure();
            return;
        }
        if (_asked is not null || !MayAsk || _failure == CurrentsFailure.Auth) return;

        var next = (_box, time);
        if (_failure == CurrentsFailure.Transient && next != _failedFor)
        {
            _failures = 0;
            _retryUtc = now;
        }
        var due = _failure is not null && _retryUtc > _settledUtc ? _retryUtc : _settledUtc;
        if (due > now) _nextTry = due;
        else _ = AskAsync(_box, time, Requests);
    }

    private async Task AskAsync(CurrentBox box, DateTime time, CancellationToken ct)
    {
        _asked = (box, time);
        try
        {
            var result = await _currents.GetAsync(box, time, ct);
            // Another view or time, or the current is off.
            if (ct.IsCancellationRequested) return;
            _asked = null;
            if (result.Success) ClearFailure();
            else NoteFailure(box, time, CurrentsApi.ClassifyFailure(result.StatusCode));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // A failed request is an answer, so this is a fault.
            _logger.LogWarning(ex, "Tidal current request failed");
            _asked = null;
            NoteFailure(box, time, CurrentsFailure.Transient);
        }
        ShowUnasked();
    }

    private void NoteFailure(CurrentBox box, DateTime time, CurrentsFailure failure)
    {
        _failure = failure;
        _failedFor = (box, time);
        _retryUtc = NowUtc + Wait(++_failures, BackoffMin, BackoffMax);
    }

    private void ClearFailure()
    {
        _failure = null;
        _failures = 0;
    }

    protected override ForecastStatus StatusNow()
    {
        if (_failure == CurrentsFailure.NoPlugin) return new(ForecastState.NoProvider);
        if (_failure == CurrentsFailure.NoData) return new(ForecastState.NoData);
        var fetched = _shown?.FetchedUtc;
        if (_failure == CurrentsFailure.Auth) return new(ForecastState.LoginNeeded, fetched);

        bool stuck = !Connected || _failure is not null;
        bool isRight = _isRightTime && _coversView;
        if (!isRight && !stuck) return new(ForecastState.Loading, fetched);
        if (!_anyInView)
        {
            return new(!isRight ? ForecastState.NotLoaded
                : _shown!.Currents.Count == 0 ? ForecastState.NoForecast : ForecastState.NoneInView, fetched);
        }
        if (!_coversView) return new(ForecastState.Incomplete, fetched);
        // Arrows in view are of the frame shown.
        return new(stuck || NowUtc - _shown!.FetchedUtc > StaleAfter ? ForecastState.Stale : ForecastState.Ready, fetched);
    }
}

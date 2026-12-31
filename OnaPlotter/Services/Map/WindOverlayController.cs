using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Forecast;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The forecast wind on the chart: the wind of <see cref="ForecastTime"/> at
/// the points of <see cref="ForecastLattice"/>, from the shared
/// <see cref="PointForecastSource"/>.
///
/// <para><b>One pass</b> looks each cell of the view up once, draws what is
/// held and lists what is to be asked for. A forecast is a whole series of
/// hours, so another time asks the server nothing.</para>
///
/// <para><b>Requests.</b> The cells nearest the middle of the view first,
/// <see cref="MaxInFlight"/> at a time: the chart's tiles share the
/// connections to the server. Another view changes what is asked for next; what
/// is on its way still lands in the cache. Nothing is asked while the wind is
/// off, the page is hidden, the link is down or the server has no
/// provider.</para>
///
/// <para><b>Failures.</b> One postpones its own cell, for a growing wait: the
/// provider may have nothing for that place. <see cref="FailuresToPause"/> cells
/// that fail in a row are the server's or the provider's fault, and pause the
/// whole queue until the first success. The pause grows while the server does
/// not answer, but not while the provider refuses: the view may lie at the edge
/// of what it covers, with places it knows still to come. The cells that failed
/// go last, so they do not hold up the others. A reconnect asks again at once.
/// A server that wants a login is asked again on a reconnect only. What is held
/// stays on the chart up to <see cref="KeepFor"/>, and
/// <see cref="ForecastOverlay.Status"/> says
/// how old it is.</para>
/// </summary>
public sealed class WindOverlayController : ForecastOverlay
{
    private const int RefreshHours = 3;

    /// <summary>A forecast this old is asked for again. The models behind the
    /// providers run every few hours, and some providers count the requests of
    /// a day: a page left on one view asks for each of its cells eight times in
    /// that (docs/index.md tells the helm how many that is).</summary>
    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(RefreshHours);

    /// <summary>One this old is called old: the refreshes failed.</summary>
    internal static readonly TimeSpan StaleAfter = RefreshAfter + TimeSpan.FromHours(1);

    /// <summary>Hourly records asked for: a series starts at the hour it is
    /// asked in and is used until the next refresh has come, so beside the
    /// furthest step it covers the hours until then, the one it is asked in and
    /// the one the refresh may fall in.</summary>
    internal const int Records = ForecastTime.MaxSteps + RefreshHours + 2;

    internal const int MaxInFlight = 3;

    /// <summary>So many cells that fail in a row pause the queue.</summary>
    internal const int FailuresToPause = 3;

    // Up to which step of the backoff the pause grows for a provider that
    // refuses: 2 minutes. Each cell has its own wait, up to BackoffMax.
    private const int MaxPausesOfRefusals = 2;

    /// <summary>One this old is not shown any more.</summary>
    internal static readonly TimeSpan KeepFor = TimeSpan.FromHours(24);

    internal static readonly TimeSpan BackoffMin = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan BackoffMax = TimeSpan.FromMinutes(30);

    private readonly IMapLayerSource _map;
    private readonly PointForecastSource _forecasts;
    private readonly WeatherForecastStore _weather;
    private readonly ILogger _logger;

    // The view: its points, the cell of each, and the cells, nearest first.
    private readonly List<LatticePoint> _points = [];
    private readonly List<int> _cellOfPoint = [];
    private readonly List<(int Lat, int Lon)> _cells = [];
    private readonly Dictionary<(int Lat, int Lon), int> _cellIndex = [];

    // What the last pass found.
    private readonly List<WeatherPoint?> _windOfCell = [];
    private readonly List<FlowSymbol> _symbols = [];
    private bool _anyMissing;
    private bool _anyOnItsWay;
    private bool _anyGivenUp;
    // A point of the view has no barb.
    private bool _anyBlank;
    private DateTime? _oldest;
    private DateTime? _nextRetry;

    // What is asked for next, and what is on its way.
    private readonly List<(int Lat, int Lon)> _queue = [];
    private readonly List<(int Lat, int Lon)> _failedInQueue = [];
    private int _nextInQueue;
    private readonly HashSet<(int Lat, int Lon)> _inFlight = [];

    // The cells whose last request failed: how often in a row, and when to ask
    // again. The queue: the cells that failed in a row, how far the pause has grown
    // since the last success, and the end of the last one.
    private readonly Dictionary<(int Lat, int Lon), (int Failures, DateTime RetryUtc)> _failed = [];
    private int _failuresInARow;
    private int _pauses;
    private DateTime _pausedUntil;
    private bool _loginNeeded;

    private (WeatherAvailability, string?) _provider;

    public WindOverlayController(IMapLayerSource map, PointForecastSource forecasts, WeatherForecastStore weather,
        ForecastTime when, TimeProvider time, ILogger logger) : base(ForecastKind.Wind, when, time, logger)
    {
        _map = map;
        _forecasts = forecasts;
        _weather = weather;
        _logger = logger;
        _provider = (weather.Availability, weather.ProviderName);
        _weather.Changed += HandleWeatherChanged;
    }

    public override void Dispose()
    {
        _weather.Changed -= HandleWeatherChanged;
        base.Dispose();
    }

    protected override DateTime? NextTryUtc => _nextRetry;

    // A pause and a wanted login each come with a failed cell, and go with it.
    protected override bool HasFailures => _failed.Count > 0;

    protected override void TakeOff() => _map.Layers.Wind.Clear();

    // The points of the view and their cells, nearest first.
    protected override void LayOut()
    {
        if (View is { } view) ForecastLattice.Fill(view, _points);
        _cells.Clear();
        _cellIndex.Clear();
        _cellOfPoint.Clear();
        foreach (var point in _points)
        {
            var cell = ForecastLattice.CellOf(point);
            if (!_cellIndex.TryGetValue(cell, out int index))
            {
                _cellIndex.Add(cell, index = _cells.Count);
                _cells.Add(cell);
            }
            _cellOfPoint.Add(index);
        }
    }

    protected override void Pass()
    {
        LookUp();
        Draw();
        AskNext();
    }

    private void LookUp()
    {
        var now = NowUtc;
        var target = When.TargetUtc;
        _windOfCell.Clear();
        _queue.Clear();
        _failedInQueue.Clear();
        _nextInQueue = 0;
        _anyMissing = _anyOnItsWay = _anyGivenUp = false;
        _oldest = _nextRetry = null;
        DateTime? oldestOfFailed = null;
        bool anyDue = false;
        foreach (var cell in _cells)
        {
            var (lat, lon) = ForecastLattice.PositionOf(cell);
            bool held = _forecasts.TryGetHeld(lat, lon, KeepFor, out var forecast);
            var wind = held ? RouteForecast.NearestPoint(forecast.Points, target) : null;
            _windOfCell.Add(wind);

            // Held for another reader, a series may be too short for the hour shown.
            bool isShort = forecast.Count < Records;
            bool missing = !held || (isShort && wind is null);
            bool failed = _failed.TryGetValue(cell, out var failure);
            if (missing)
            {
                // It has no barb either, which already says the view is incomplete.
                _anyMissing = true;
                if (!failed) _anyOnItsWay = true;
            }
            else if (failed)
            {
                // Its age is not that of the others.
                if (now - forecast.FetchedUtc > StaleAfter) _anyGivenUp = true;
                oldestOfFailed = Earlier(oldestOfFailed, forecast.FetchedUtc);
            }
            else _oldest = Earlier(_oldest, forecast.FetchedUtc);

            if (held && !isShort && now - forecast.FetchedUtc < RefreshAfter) continue;
            anyDue = true;
            if (_inFlight.Contains(cell)) continue;
            if (!failed) _queue.Add(cell);
            else if (failure.RetryUtc <= now) _failedInQueue.Add(cell);
            else _nextRetry = Earlier(_nextRetry, failure.RetryUtc);
        }
        _queue.AddRange(_failedInQueue);
        _oldest ??= oldestOfFailed;
        // All there: the next failure is a new one.
        if (!anyDue) EndPause();
        if (_pausedUntil > now) _nextRetry = _pausedUntil;
    }

    private static DateTime Earlier(DateTime? a, DateTime b) => a < b ? a.Value : b;

    private void Draw()
    {
        _symbols.Clear();
        _anyBlank = false;
        // A provider that is gone takes its forecast with it.
        if (!HasNoProvider)
        {
            for (int i = 0; i < _points.Count; i++)
            {
                if (_windOfCell[_cellOfPoint[i]] is { WindSpeedMs: { } speed } wind)
                {
                    var symbol = new FlowSymbol(_points[i].Lat, _points[i].Lon, (float)speed, (float)(wind.WindDirectionRad ?? double.NaN));
                    if (FlowLayer.IsDrawn(symbol, WindBarbs.Look, out _))
                    {
                        _symbols.Add(symbol);
                        continue;
                    }
                }
                _anyBlank = true;
            }
        }
        _map.Layers.Wind.Set(_symbols);
    }

    private bool HasNoProvider => _weather.Availability is WeatherAvailability.NoProvider or WeatherAvailability.NoWeatherApi;

    private bool MayAskNow => MayAsk && !_loginNeeded
        && _weather.Availability == WeatherAvailability.Available && _pausedUntil <= NowUtc;

    private void AskNext()
    {
        while (MayAskNow && _inFlight.Count < MaxInFlight && _nextInQueue < _queue.Count)
            _ = AskAsync(_queue[_nextInQueue++], Requests);
    }

    private async Task AskAsync((int Lat, int Lon) cell, CancellationToken ct)
    {
        _inFlight.Add(cell);
        try
        {
            var (lat, lon) = ForecastLattice.PositionOf(cell);
            var result = await _forecasts.GetAsync(lat, lon, Records, RefreshAfter, ct);
            // Forgotten: another provider, or the wind is off.
            if (ct.IsCancellationRequested) return;
            _inFlight.Remove(cell);
            if (result.Success) NoteSuccess(cell);
            else NoteFailure(cell, WeatherApi.ClassifyFailure(result.StatusCode, result.Error));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // A failed request is an answer, so this is a fault.
            _logger.LogWarning(ex, "Wind forecast request failed");
            _inFlight.Remove(cell);
            NoteFailure(cell, WeatherFailure.Transient);
        }
        ShowUnasked();
    }

    private void NoteSuccess((int Lat, int Lon) cell)
    {
        _failed.Remove(cell);
        EndPause();
    }

    private void NoteFailure((int Lat, int Lon) cell, WeatherFailure failure)
    {
        if (failure == WeatherFailure.Auth) _loginNeeded = true;
        var now = NowUtc;
        int failures = _failed.GetValueOrDefault(cell).Failures + 1;
        _failed[cell] = (failures, now + Wait(failures));
        // While it pauses, those that were on their way fail for the same reason.
        if (_pausedUntil > now) return;
        // One cell that fails again and again says nothing of the others, but
        // after a pause any failure says that it is not over.
        if (failures == 1) _failuresInARow++;
        if (_pauses == 0 && _failuresInARow < FailuresToPause) return;
        _pauses++;
        if (failure == WeatherFailure.ProviderError) _pauses = Math.Min(_pauses, MaxPausesOfRefusals);
        _pausedUntil = now + Wait(_pauses);
    }

    private static TimeSpan Wait(int failures) => Wait(failures, BackoffMin, BackoffMax);

    private void EndPause()
    {
        _failuresInARow = _pauses = 0;
        _pausedUntil = default;
    }

    protected override void ForgetRequests()
    {
        base.ForgetRequests();
        _failed.Clear();
        _loginNeeded = false;
        EndPause();
        _inFlight.Clear();
    }

    private void HandleWeatherChanged()
    {
        var provider = (_weather.Availability, _weather.ProviderName);
        if (provider != _provider)
        {
            _provider = provider;
            ForgetRequests();
            ShowUnasked();
        }
        else UpdateStatus();
    }

    protected override ForecastStatus StatusNow()
    {
        if (HasNoProvider) return new(ForecastState.NoProvider);
        // Whether there is a provider: the weather poller's question.
        var unasked = _weather.Availability == WeatherAvailability.Unknown ? _weather.LastFailure : null;
        if (_loginNeeded || unasked == WeatherFailure.Auth) return new(ForecastState.LoginNeeded, _oldest);

        // Without a provider yet, the link says nothing: its answer comes over
        // HTTP. Failures count until a success, so also while it asks again.
        bool stuck = unasked is not null
            || (_weather.Availability == WeatherAvailability.Available && (!Connected || _pauses > 0));
        if (!stuck && (_anyOnItsWay || _cells.Count == 0)) return new(ForecastState.Loading, _oldest);
        if (_symbols.Count == 0) return new(_anyMissing || _cells.Count == 0 ? ForecastState.NotLoaded : ForecastState.NoForecast, _oldest);
        // A barb on the chart is of a held forecast, so there is an oldest one.
        bool old = NowUtc - _oldest!.Value > StaleAfter;
        if (stuck || old) return new(ForecastState.Stale, _oldest);
        return new(_anyGivenUp || _anyBlank ? ForecastState.Incomplete : ForecastState.Ready, _oldest);
    }
}

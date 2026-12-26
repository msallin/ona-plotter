using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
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
/// <para><b>One pass</b> (<see cref="Show"/>) does it all: it looks each cell
/// of the view up once, draws what is held and lists what is to be asked for.
/// It runs for a new view, another time and each answer. A forecast is a
/// whole series of hours, so another time asks the server nothing.</para>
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
/// stays on the chart up to <see cref="KeepFor"/>, and <see cref="Status"/> says
/// how old it is.</para>
///
/// <para>Not thread safe: the page, the timers and the answers share the one
/// WASM thread.</para>
/// </summary>
public sealed class WindOverlayController : IDisposable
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
    private readonly ForecastTime _when;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ITimer _retry;

    // The view: its points, the cell of each, and the cells, nearest first.
    private GeoBounds? _view;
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
    private DateTime? _oldest;
    private DateTime? _nextRetry;

    // What is asked for next, and what is on its way.
    private readonly List<(int Lat, int Lon)> _queue = [];
    private readonly List<(int Lat, int Lon)> _failedInQueue = [];
    private int _nextInQueue;
    private readonly HashSet<(int Lat, int Lon)> _inFlight = [];
    private CancellationTokenSource _cts = new();

    // The cells whose last request failed: how often in a row, and when to ask
    // again. The queue: the cells that failed in a row, how far the pause has grown
    // since the last success, and the end of the last one.
    private readonly Dictionary<(int Lat, int Lon), (int Failures, DateTime RetryUtc)> _failed = [];
    private int _failuresInARow;
    private int _pauses;
    private DateTime _pausedUntil;
    private bool _loginNeeded;

    private (WeatherAvailability, string?) _provider;
    private bool _hidden;
    private bool _connected = true;
    private bool _disposed;

    public WindOverlayController(IMapLayerSource map, PointForecastSource forecasts, WeatherForecastStore weather,
        ForecastTime when, TimeProvider time, ILogger logger)
    {
        _map = map;
        _forecasts = forecasts;
        _weather = weather;
        _when = when;
        _time = time;
        _logger = logger;
        _provider = (weather.Availability, weather.ProviderName);
        _retry = time.CreateTimer(_ => ShowUnasked(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _weather.Changed += HandleWeatherChanged;
        _when.Changed += ShowUnasked;
    }

    /// <summary>Whether the wind is on the chart.</summary>
    public bool Enabled { get; private set; }

    /// <summary>What the helm should know about it.</summary>
    public ForecastStatus Status { get; private set; }

    /// <summary><see cref="Status"/> is another one.</summary>
    public event Action? StatusChanged;

    /// <summary>Puts the wind on the chart or takes it off.</summary>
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
        _map.Layers.Wind.Clear();
        UpdateStatus();
    }

    /// <summary>The chart shows another view.</summary>
    public void SetView(GeoBounds view)
    {
        _view = view;
        if (!Enabled) return;
        LayOut();
        Show();
    }

    /// <summary>Whether nobody sees the page. Who shows it again has the time
    /// refreshed (<see cref="ForecastTime.Refresh"/>), which catches
    /// up.</summary>
    public void SetHidden(bool hidden) => _hidden = hidden;

    /// <summary>Whether the server answers. A reconnect asks again at
    /// once, whatever failed before.</summary>
    public void SetConnected(bool connected)
    {
        if (connected == _connected && _pauses == 0 && _failed.Count == 0 && !_loginNeeded) return;
        _connected = connected;
        // The failures of the old link, and those it still has to come.
        if (connected) ForgetRequests();
        Show();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _weather.Changed -= HandleWeatherChanged;
        _when.Changed -= ShowUnasked;
        _cts.Cancel();
        _cts.Dispose();
        _retry.Dispose();
    }

    // The points of the view and their cells, nearest first.
    private void LayOut()
    {
        _points.Clear();
        if (_view is { } view) ForecastLattice.Fill(view, _points);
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

    // Draws what is held for the view and the time, and asks for the rest.
    private void Show()
    {
        if (!Enabled || _disposed) return;
        LookUp();
        Draw();
        AskNext();
        ArmRetry();
        UpdateStatus();
    }

    private void ArmRetry()
    {
        var wait = Timeout.InfiniteTimeSpan;
        if (_nextRetry is { } retry)
        {
            // Drawing took time: the moment may have passed since LookUp.
            wait = retry - _time.GetUtcNow().UtcDateTime;
            if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        }
        _retry.Change(wait, Timeout.InfiniteTimeSpan);
    }

    // For a timer, an event or an answer: nobody is there to tell the helm
    // that the chart failed.
    private void ShowUnasked()
    {
        try
        {
            Show();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Showing the wind forecast failed");
        }
    }

    private void LookUp()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var target = _when.TargetUtc;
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
                _anyMissing = true;
                if (failed) _anyGivenUp = true;
                else _anyOnItsWay = true;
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
        // A provider that is gone takes its forecast with it.
        if (!HasNoProvider)
        {
            for (int i = 0; i < _points.Count; i++)
            {
                if (_windOfCell[_cellOfPoint[i]] is not { WindSpeedMs: { } speed } wind) continue;
                _symbols.Add(new FlowSymbol(_points[i].Lat, _points[i].Lon, (float)speed, (float)(wind.WindDirectionRad ?? double.NaN)));
            }
        }
        _map.Layers.Wind.Set(_symbols);
    }

    private bool HasNoProvider => _weather.Availability is WeatherAvailability.NoProvider or WeatherAvailability.NoWeatherApi;

    private bool MayAsk => Enabled && !_disposed && !_hidden && _connected && !_loginNeeded
        && _weather.Availability == WeatherAvailability.Available && _pausedUntil <= _time.GetUtcNow().UtcDateTime;

    private void AskNext()
    {
        while (MayAsk && _inFlight.Count < MaxInFlight && _nextInQueue < _queue.Count)
            _ = AskAsync(_queue[_nextInQueue++], _cts.Token);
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
        var now = _time.GetUtcNow().UtcDateTime;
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

    private static TimeSpan Wait(int level) =>
        TimeSpan.FromMilliseconds(Backoff.Delay(BackoffMin.TotalMilliseconds, level, BackoffMax.TotalMilliseconds));

    private void EndPause()
    {
        _failuresInARow = _pauses = 0;
        _pausedUntil = default;
    }

    private void ForgetRequests()
    {
        _failed.Clear();
        _loginNeeded = false;
        EndPause();
        _retry.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _cts.Cancel();
        _cts.Dispose();
        _cts = new CancellationTokenSource();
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

    private void UpdateStatus()
    {
        var status = StatusNow();
        if (status == Status) return;
        Status = status;
        StatusChanged?.Invoke();
    }

    private ForecastStatus StatusNow()
    {
        if (!Enabled) return new(ForecastState.Off);
        if (HasNoProvider) return new(ForecastState.NoProvider);
        // Whether there is a provider: the weather poller's question.
        var unasked = _weather.Availability == WeatherAvailability.Unknown ? _weather.LastFailure : null;
        if (_loginNeeded || unasked == WeatherFailure.Auth) return new(ForecastState.LoginNeeded, _oldest);

        // Without a provider yet, the link says nothing: its answer comes over
        // HTTP. Failures count until a success, so also while it asks again.
        bool stuck = unasked is not null
            || (_weather.Availability == WeatherAvailability.Available && (!_connected || _pauses > 0));
        if (!stuck && (_anyOnItsWay || _cells.Count == 0)) return new(ForecastState.Loading, _oldest);
        if (_symbols.Count == 0) return new(_anyMissing || _cells.Count == 0 ? ForecastState.NotLoaded : ForecastState.NoForecast, _oldest);
        bool old = _time.GetUtcNow().UtcDateTime - _oldest > StaleAfter;
        if (stuck || old) return new(ForecastState.Stale, _oldest);
        return new(_anyGivenUp ? ForecastState.Incomplete : ForecastState.Ready, _oldest);
    }
}

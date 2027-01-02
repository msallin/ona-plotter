using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Pois;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The Crow's Nest points of the chart view: which box to ask for, the points
/// held of the last one, and those of the ticked types pushed to
/// <see cref="PoiChart"/>. One per Map page.
///
/// <para>The plugin's sources have 5 s each. One that is slower is missing
/// from the answer without a word and has its data ready for the next, so
/// every box is asked for once more after <see cref="RepeatAfter"/>, also when
/// the helm looked elsewhere in between, and a held point stays while none of
/// its sources answered. A failed request keeps what is drawn and is made again
/// by itself, as a boat at anchor reports no new view; at once when the link
/// comes up, and for a new view no sooner than <see cref="FirstRetry"/> after
/// the last request.</para>
///
/// <para>There is no cache of our own: the server caches on disk and answers
/// without internet.</para>
/// </summary>
public sealed class CrowsNestController : IAsyncDisposable
{
    /// <summary>The largest box asked for, which bounds the answer on any
    /// screen: up to about 5 MB in the busiest area measured.</summary>
    public const double MaxBoxSqDeg = 0.5;

    internal static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(30);

    private readonly ICrowsNestNotesApi _api;
    private readonly CrowsNestPresence _presence;
    private readonly PoiChart _chart;
    private readonly ICrowsNestSettings _settings;
    private readonly ISignalkClient _client;
    private readonly TimeProvider _time;
    private readonly ILogger<CrowsNestController> _logger;

    private GeoBounds? _view;
    private List<CrowsNestPoint> _held = [];
    private Good? _good;
    private Load? _load;
    // The time of the last request.
    private long _askedAt;
    // The ticks that are on the chart.
    private IReadOnlySet<CrowsNestType>? _onChart;
    private bool _isDisposed;

    public CrowsNestController(ICrowsNestNotesApi api, CrowsNestPresence presence, PoiChart chart,
        ICrowsNestSettings settings, ISignalkClient client, TimeProvider time, ILogger<CrowsNestController> logger)
    {
        _api = api;
        _presence = presence;
        _chart = chart;
        _settings = settings;
        _client = client;
        _time = time;
        _logger = logger;
        presence.Changed += HandlePresenceChanged;
        client.OnConnectionChanged += HandleConnectionChanged;
    }

    public CrowsNestStatus Status { get; private set; }

    public event Action? StatusChanged;

    public void OnBoundsChanged(double west, double south, double east, double north, double zoom)
    {
        if (!PoiBox.IsRenderable(west, south, east, north, zoom)) return;
        _view = new GeoBounds(south, west, north, east);
        Update(isNewView: true);
    }

    public void OnSettingsChanged()
    {
        if (!ReferenceEquals(_settings.EnabledCrowsNest, _onChart)) Update(isNewView: false);
    }

    private void HandlePresenceChanged() => Update(isNewView: false);

    private void HandleConnectionChanged()
    {
        if (_client.IsConnected && _load is { IsWaitingToRetry: true } load)
            Start(load.Box, load.Answers, TimeSpan.Zero);
    }

    // What the view, the ticks and the presence now ask for.
    private void Update(bool isNewView)
    {
        if (_isDisposed) return;
        var enabled = _settings.EnabledCrowsNest;
        if (!_presence.IsPresent || enabled.Count == 0)
        {
            CancelLoad();
            _held = [];
            _good = null;
            _chart.SetCrowsNest([]);
            _onChart = enabled;
            SetStatus(CrowsNestStatus.Ready);
            return;
        }
        if (!ReferenceEquals(enabled, _onChart))
        {
            Push();
            _onChart = enabled;
        }
        if (_view is not { } view) return;

        var delay = MarinePoiController.FetchDebounce;
        if (_load is { } load && Serves(load.Box, _good is { IsCut: true } cut && cut.Box == load.Box, view))
        {
            if (load.IsWaitingToRetry && isNewView) Start(load.Box, load.Answers, RetryDelay());
            return;
        }
        if (_good is { } good && Serves(good.Box, good.IsCut, view)
            && ClockMoment.Now(_time).Since(good.At, _time) is var age && age < FreshFor)
        {
            // One under way for elsewhere would drop these points.
            CancelLoad();
            SetStatus(HeldStatus);
            if (!good.IsRepeated) Start(good.Box, 1, Max(delay, RepeatAfter - age));
            return;
        }

        if (AreaOf(view) > MaxBoxSqDeg)
        {
            CancelLoad();
            SetStatus(CrowsNestStatus.ZoomIn);
            return;
        }
        if (_load is { IsWaitingToRetry: true }) delay = RetryDelay();
        SetStatus(CrowsNestStatus.Loading);
        Start(BoxFor(view), 0, delay);
    }

    // A view that moves while a request failed must not ask with every move.
    private TimeSpan RetryDelay() =>
        Max(MarinePoiController.FetchDebounce, FirstRetry - _time.GetElapsedTime(_askedAt));

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static double AreaOf(GeoBounds box)
    {
        double width = box.East - box.West;
        return (box.North - box.South) * (width < 0 ? width + 360 : width);
    }

    private static GeoBounds BoxFor(GeoBounds view) =>
        PoiBox.WithMargin(view, Math.Clamp((Math.Sqrt(MaxBoxSqDeg / AreaOf(view)) - 1) / 2, 0, 0.5));

    // A cut box lacks points: it serves no view that would get a clearly
    // smaller one.
    private static bool Serves(GeoBounds box, bool isCut, GeoBounds view) =>
        PoiBox.Covers(box, view) && !(isCut && AreaOf(BoxFor(view)) < AreaOf(box) / 2);

    private CrowsNestStatus HeldStatus => _good is { IsCut: true } ? CrowsNestStatus.Cut : CrowsNestStatus.Ready;

    private void Start(GeoBounds box, int answers, TimeSpan delay)
    {
        CancelLoad();
        var load = _load = new Load(box) { Answers = answers };
        _ = LoadAsync(load, delay, load.Cancel.Token);
    }

    private void CancelLoad()
    {
        _load?.Cancel.Cancel();
        _load = null;
    }

    private async Task LoadAsync(Load load, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _time, ct);
            int failures = 0;
            while (true)
            {
                _askedAt = _time.GetTimestamp();
                var result = await _api.GetPointsAsync(load.Box, ct);
                if (ct.IsCancellationRequested) return;
                if (result is { Success: true, Value: { } answer })
                {
                    _held = Combine(_held, answer, load.Box);
                    bool isRepeat = ++load.Answers == 2;
                    _good = new(load.Box, ClockMoment.Now(_time), answer.IsCut, isRepeat);
                    failures = 0;
                    Push();
                    SetStatus(HeldStatus);
                    if (isRepeat) break;
                    await Task.Delay(RepeatAfter, _time, ct);
                }
                else
                {
                    if (result.StatusCode == 404)
                    {
                        // May cancel this load.
                        _presence.Refresh();
                        if (ct.IsCancellationRequested) return;
                    }
                    // After a good first answer the points are fresh.
                    if (load.Answers == 0) SetStatus(CrowsNestStatus.Failed);
                    load.IsWaitingToRetry = true;
                    await Task.Delay(TimeSpan.FromMilliseconds(Backoff.Delay(
                        FirstRetry.TotalMilliseconds, ++failures, MaxRetry.TotalMilliseconds)), _time, ct);
                    load.IsWaitingToRetry = false;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Another view, no ticks, or the page is going.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[crows-nest] load failed");
        }
        // One that was cancelled has been replaced already.
        if (!ct.IsCancellationRequested) _load = null;
    }

    /// <summary>The points to hold after <paramref name="answer"/> for
    /// <paramref name="box"/>: all of it, and of those held in the box the ones
    /// none of whose sources answered. So a source that was too slow does not
    /// make its points blink, and one that answered is believed
    /// completely.</summary>
    internal static List<CrowsNestPoint> Combine(
        IReadOnlyList<CrowsNestPoint> held, CrowsNestAnswer answer, GeoBounds box)
    {
        var points = new List<CrowsNestPoint>(answer.Points);
        if (held.Count == 0) return points;
        var ids = answer.Points.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var point in held)
        {
            if (point.Lat >= box.South && point.Lat <= box.North
                && ChartPosition.LongitudesOverlap(box.West, box.East, point.Lon, point.Lon)
                && !ids.Contains(point.Id)
                // A cut answer says nothing of a hazard it does not have.
                && (answer.IsCut && point.Type == CrowsNestType.Hazard
                    || !point.Sources.Split(',').Any(answer.Answered.Contains)))
                points.Add(point);
        }
        return points;
    }

    private void Push()
    {
        var enabled = _settings.EnabledCrowsNest;
        try
        {
            _chart.SetCrowsNest([.. _held.Where(p => enabled.Contains(p.Type))]);
        }
        catch (Exception ex)
        {
            // The load goes on: its repeat draws again.
            _logger.LogWarning(ex, "[crows-nest] draw failed");
        }
    }

    private void SetStatus(CrowsNestStatus status)
    {
        if (status == Status) return;
        Status = status;
        StatusChanged?.Invoke();
    }

    public ValueTask DisposeAsync()
    {
        _isDisposed = true;
        _presence.Changed -= HandlePresenceChanged;
        _client.OnConnectionChanged -= HandleConnectionChanged;
        CancelLoad();
        return ValueTask.CompletedTask;
    }

    // The last good answer.
    private sealed record Good(GeoBounds Box, ClockMoment At, bool IsCut, bool IsRepeated);

    // The load under way.
    private sealed class Load(GeoBounds box)
    {
        public GeoBounds Box { get; } = box;
        public CancellationTokenSource Cancel { get; } = new();
        public int Answers { get; set; }
        public bool IsWaitingToRetry { get; set; }
    }
}

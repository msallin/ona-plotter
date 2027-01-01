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
/// every box is asked for once more after <see cref="RepeatAfter"/>, and a
/// held point stays while none of its sources answered. A failed request keeps
/// what is drawn and is made again by itself, as a boat at anchor reports no
/// new view.</para>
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

    private readonly ICrowsNestApi _api;
    private readonly CrowsNestPresence _presence;
    private readonly PoiChart _chart;
    private readonly ICrowsNestSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<CrowsNestController> _logger;

    private GeoBounds? _view;
    private List<CrowsNestPoint> _held = [];
    private bool _isCut;
    // The box of the last good answer and when it came.
    private (GeoBounds Box, long At)? _good;
    // The load under way.
    private GeoBounds? _loading;
    private CancellationTokenSource? _loadCts;
    // The ticks that are on the chart.
    private IReadOnlySet<CrowsNestType>? _onChart;
    private bool _isDisposed;

    public CrowsNestController(ICrowsNestApi api, CrowsNestPresence presence, PoiChart chart,
        ICrowsNestSettings settings, TimeProvider time, ILogger<CrowsNestController> logger)
    {
        _api = api;
        _presence = presence;
        _chart = chart;
        _settings = settings;
        _time = time;
        _logger = logger;
        presence.Changed += Update;
    }

    public CrowsNestStatus Status { get; private set; }

    public event Action? StatusChanged;

    public void OnBoundsChanged(double west, double south, double east, double north, double zoom)
    {
        if (!PoiBox.IsRenderable(west, south, east, north, zoom)) return;
        _view = new GeoBounds(south, west, north, east);
        Update();
    }

    public void OnSettingsChanged()
    {
        if (!ReferenceEquals(_settings.EnabledCrowsNest, _onChart)) Update();
    }

    // What the view, the ticks and the presence now ask for.
    private void Update()
    {
        if (_isDisposed) return;
        var enabled = _settings.EnabledCrowsNest;
        if (!_presence.IsPresent || enabled.Count == 0)
        {
            CancelLoad();
            _held = [];
            _good = null;
            _isCut = false;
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

        if (_loading is { } loading && PoiBox.Covers(loading, view))
        {
            if (Status == CrowsNestStatus.ZoomIn) SetStatus(CrowsNestStatus.Loading);
            return;
        }
        if (_good is { } good && PoiBox.Covers(good.Box, view) && _time.GetElapsedTime(good.At) < FreshFor)
        {
            // One under way for elsewhere would drop these points.
            CancelLoad();
            SetStatus(HeldStatus);
            return;
        }

        CancelLoad();
        double width = view.East - view.West;
        double area = (view.North - view.South) * (width < 0 ? width + 360 : width);
        if (area > MaxBoxSqDeg)
        {
            SetStatus(CrowsNestStatus.ZoomIn);
            return;
        }
        var box = PoiBox.WithMargin(view, Math.Clamp((Math.Sqrt(MaxBoxSqDeg / area) - 1) / 2, 0, 0.5));
        _loading = box;
        _loadCts = new CancellationTokenSource();
        SetStatus(CrowsNestStatus.Loading);
        _ = LoadAsync(box, _loadCts.Token);
    }

    private CrowsNestStatus HeldStatus => _isCut ? CrowsNestStatus.Cut : CrowsNestStatus.Ready;

    private void CancelLoad()
    {
        _loadCts?.Cancel();
        _loadCts = null;
        _loading = null;
    }

    private async Task LoadAsync(GeoBounds box, CancellationToken ct)
    {
        try
        {
            await Task.Delay(MarinePoiController.FetchDebounce, _time, ct);
            int failures = 0, answers = 0;
            while (true)
            {
                var result = await _api.GetPointsAsync(box, ct);
                if (ct.IsCancellationRequested) return;
                if (result is { Success: true, Value: { } answer })
                {
                    _held = Combine(_held, answer, box);
                    _isCut = answer.IsCut;
                    _good = (box, _time.GetTimestamp());
                    failures = 0;
                    Push();
                    SetStatus(HeldStatus);
                    if (++answers == 2) break;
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
                    if (answers == 0) SetStatus(CrowsNestStatus.Failed);
                    await Task.Delay(TimeSpan.FromMilliseconds(Backoff.Delay(
                        FirstRetry.TotalMilliseconds, ++failures, MaxRetry.TotalMilliseconds)), _time, ct);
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
        if (!ct.IsCancellationRequested) _loading = null;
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
                && !point.Sources.Split(',').Any(answer.Answered.Contains))
                points.Add(point);
        }
        return points;
    }

    private void Push()
    {
        var enabled = _settings.EnabledCrowsNest;
        _chart.SetCrowsNest([.. _held.Where(p => enabled.Contains(p.Type))]);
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
        _presence.Changed -= Update;
        CancelLoad();
        return ValueTask.CompletedTask;
    }
}

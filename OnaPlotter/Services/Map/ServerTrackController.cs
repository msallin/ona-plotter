using System.Globalization;
using System.Xml;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Owns the History-page-driven server-track polyline state: the
/// visibility flag, the helm-picked duration (1h..7d, "all" for the
/// long-term archive), and the "within current view" client-side
/// filter. Two interop paths:
/// <list type="bullet">
/// <item><description>Re-fetch + push coords when the helm enables
/// the layer or changes the duration.</description></item>
/// <item><description>Push the clip-to-bounds flag without
/// re-fetching when the helm toggles the viewport filter; the JS
/// module owns the cached coord array.</description></item>
/// </list>
/// A shown track is fetched again as it ages (<see cref="RefreshIfDueAsync"/>);
/// the live trail covers the time since its end (<see cref="DrawnEnd"/>,
/// <see cref="LiveTrail"/>).
///
/// Lifecycle: instantiated by Map.razor in <c>OnAfterRenderAsync</c>
/// once the JS module reference is available. Disposal is implicit
/// via the wrapper's MarkDisposed. <see cref="ResetAsync"/> re-pushes the
/// drawn track after the chart engine lost its state.
/// </summary>
public sealed class ServerTrackController
{
    /// <summary>Shortest time between two loads of a track that ages as
    /// usual, and the wait after a failed one. A load costs the server's
    /// history database a query over the whole window.</summary>
    internal static readonly TimeSpan MinRefreshInterval = TimeSpan.FromMinutes(5);

    /// <summary>Longest time between two loads, whatever the resolution:
    /// the live trail has to reach back to the end of the drawn track, with
    /// time to spare for failed loads, and <see cref="TrackBuffer"/> holds
    /// about 83 min.</summary>
    internal static readonly TimeSpan MaxRefreshInterval = TimeSpan.FromHours(1);

    /// <summary>A hole in the live trail from this long on is filled from
    /// the server ahead of <see cref="MinRefreshInterval"/>, once this much
    /// time passed since the last load.</summary>
    internal static readonly TimeSpan CatchUpInterval = TimeSpan.FromMinutes(1);

    // The end of a coarser track is loaded at 30 s as well: its own last
    // point is up to a whole step (4 h) behind the boat.
    private static readonly TimeSpan CoarseFrom = TimeSpan.FromMinutes(1);
    private const string RecentResolution = "30s";

    // What "all" asks for: the History API knows no "everything", so a
    // span longer than any cruise.
    private static readonly TimeSpan Everything = TimeSpan.FromDays(36500);

    private readonly IMapOverlaysJs _overlaysJs;
    private readonly ITrackApi _trackApi;
    private readonly TimeProvider _time;
    private readonly Action<string> _emptyResultInfo;

    private bool _visible;
    // Helm-picked history window. Settings-seeded; the JS-side render
    // works the same whichever window applies.
    private string _duration;
    // Sampling resolution sent to the SK History API. Settings-seeded;
    // the History page uses the same ladder (1s..4h) so a helm who
    // picks "5m" on the History page sees the same sampling here.
    private string _resolution;
    private bool _withinBounds;
    // Null while nothing is drawn.
    private DrawnTrack? _drawn;
    // Counts the loads (and the hiding): an answer that isn't the last
    // one's belongs to a window the helm has left.
    private int _load;
    private DateTimeOffset _loadedAt;
    private TimeSpan _refreshAfter;
    // The wait a hole in the live trail asks for, from the last load's
    // start on, until a load that starts after it.
    private TimeSpan _holeWait = TimeSpan.MaxValue;

    /// <param name="Triples">The coordinates pushed, as the same array the
    /// renderer was handed: a reset re-pushes them without a re-fetch (which
    /// could fail offline and clear the track).</param>
    /// <param name="End">The last point.</param>
    /// <param name="EndStep">The time between two points where the track
    /// ends.</param>
    private sealed record DrawnTrack(double[][] Triples, TrackPoint End, TimeSpan EndStep);

    /// <summary>Whether the server-track layer is currently on the
    /// map. Bound by the Layers panel.</summary>
    public bool Visible => _visible;

    /// <summary>Helm-picked history duration: <c>1h</c>, <c>6h</c>,
    /// <c>1d</c>, <c>3d</c>, <c>7d</c>, or <c>all</c> for the
    /// long-term archive.</summary>
    public string Duration => _duration;

    /// <summary>Helm-picked sampling resolution. Same ladder as the
    /// History page: <c>1s</c>, <c>30s</c>, <c>1m</c>, <c>5m</c>,
    /// <c>15m</c>, <c>30m</c>, <c>1h</c>, <c>4h</c>. A coarser
    /// resolution is the tool for taming a very long window
    /// (e.g. 7d / all) when the SK history endpoint times out.</summary>
    public string Resolution => _resolution;

    /// <summary>Whether the helm asked the JS layer to re-clip the
    /// cached coords to the current viewport (re-clips on pan/zoom
    /// without a re-fetch).</summary>
    public bool WithinBounds => _withinBounds;

    /// <summary>The last point of the drawn track, timed by the server's
    /// clock; null while nothing is drawn.</summary>
    public TrackPoint? DrawnEnd => _drawn?.End;

    /// <summary>Longest time a straight line may join
    /// <see cref="DrawnEnd"/> to the live trail: one step of the track
    /// where it ends (a minute for a finer one), as it is drawn with
    /// straight lines that long there itself. A longer hole stays
    /// open.</summary>
    public TimeSpan MaxJoin => Longer(_drawn?.EndStep ?? TimeSpan.Zero, CoarseFrom) + OwnTrackRecorder.MaxTrailGap;

    public ServerTrackController(
        IMapOverlaysJs overlaysJs,
        ITrackApi trackApi,
        TimeProvider time,
        Action<string> emptyResultInfo,
        string initialDuration = "1d",
        string initialResolution = "1m",
        bool initialWithinBounds = false)
    {
        _overlaysJs = overlaysJs ?? throw new ArgumentNullException(nameof(overlaysJs));
        _trackApi = trackApi ?? throw new ArgumentNullException(nameof(trackApi));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _emptyResultInfo = emptyResultInfo ?? throw new ArgumentNullException(nameof(emptyResultInfo));
        _duration = initialDuration;
        _resolution = initialResolution;
        _withinBounds = initialWithinBounds;
    }

    /// <summary>Toggle the server-track layer. Enabling fetches and
    /// pushes the current window, disabling clears it. Returns false when
    /// enabling brought no points: nothing recorded, or the request
    /// failed.</summary>
    public async Task<bool> ToggleAsync(bool enabled)
    {
        _visible = enabled;
        if (enabled) return await ReloadAsync(askedByHelm: true);

        _load++;
        await ClearAsync();
        return true;
    }

    /// <summary>The renderer lost what it drew: re-pushes the drawn track
    /// with the current clip flag, when the layer is on and holds points.
    /// No fetch and no allocation. Idempotent.</summary>
    public Task ResetAsync() =>
        _visible && _drawn is { } drawn
            ? _overlaysJs.SetServerTrackAsync(drawn.Triples, _withinBounds)
            : Task.CompletedTask;

    /// <summary>Helm changed the duration dropdown; re-fetch when the
    /// layer is currently visible. Returns as
    /// <see cref="ToggleAsync"/>.</summary>
    public async Task<bool> SetDurationAsync(string duration)
    {
        if (string.Equals(duration, _duration, StringComparison.Ordinal)) return true;
        _duration = duration;
        if (_visible) return await ReloadAsync(askedByHelm: true);
        return true;
    }

    /// <summary>Helm changed the resolution dropdown; re-fetch when
    /// the layer is currently visible. Same no-op-on-unchanged guard
    /// as <see cref="SetDurationAsync"/>: a re-render on an unrelated
    /// state change shouldn't fire a fresh request.</summary>
    public async Task<bool> SetResolutionAsync(string resolution)
    {
        if (string.Equals(resolution, _resolution, StringComparison.Ordinal)) return true;
        _resolution = resolution;
        if (_visible) return await ReloadAsync(askedByHelm: true);
        return true;
    }

    /// <summary>
    /// Fetches the visible track again when it is due, one step of its
    /// resolution after the last load (within
    /// <see cref="MinRefreshInterval"/> and <see cref="MaxRefreshInterval"/>);
    /// before that there is no new point to draw. A clock set back doesn't
    /// hold it up. Cheap to call on every tick. Without points, or without the fine end the drawn track has,
    /// the drawn track stays and nothing is said: the
    /// helm didn't ask, and an empty answer doesn't mean the past is gone.
    /// The boat's recorded track doesn't vanish while it sails, but a
    /// history provider that restarts or lost its database answers empty,
    /// which <see cref="ITrackApi"/> reports the same way as a failure.
    /// Returns whether a new track was drawn.
    /// </summary>
    public Task<bool> RefreshIfDueAsync() =>
        _visible && (_time.GetUtcNow() - _loadedAt).Duration() >= Shorter(_refreshAfter, _holeWait)
            ? ReloadAsync(askedByHelm: false)
            : Task.FromResult(false);

    /// <summary>The live trail has a hole of <paramref name="missed"/>
    /// (the tab was frozen, the link or the GPS was down): brings the next
    /// refresh forward, as the server may have recorded that time.</summary>
    public void CatchUp(TimeSpan missed) =>
        _holeWait = Shorter(_holeWait, missed >= CatchUpInterval ? CatchUpInterval : MinRefreshInterval);

    /// <summary>Helm flipped the within-current-view toggle. No
    /// re-fetch: the JS module owns the cached coord array and
    /// re-clips on this toggle and on subsequent pan/zoom events.</summary>
    public Task SetWithinBoundsAsync(bool within)
    {
        _withinBounds = within;
        return _overlaysJs.SetServerTrackClipToBoundsAsync(within);
    }

    /// <summary>
    /// Fetches the server track for the current duration and pushes
    /// it to the JS layer as <c>[lat, lon, speedBucket]</c> triples so
    /// the renderer can colour runs from SpeedColor.BucketPalette (same
    /// scheme as the local own-track polyline). Null SOG (e.g.
    /// early-cruise samples before SK derived SOG from the position
    /// delta) lands in bucket 0, the slowest band, visually consistent
    /// with "we did not see the boat moving fast" without dropping the
    /// segment.
    /// The within-bounds flag rides along so the initial
    /// render respects the toggle if it was on before the duration
    /// change.
    /// </summary>
    /// <param name="askedByHelm">True when the helm turned the layer on or
    /// picked another window: without points for it the old track, which
    /// answers another question, is cleared and the helm is told.</param>
    private async Task<bool> ReloadAsync(bool askedByHelm)
    {
        int load = ++_load;
        _loadedAt = _time.GetUtcNow();
        _refreshAfter = MinRefreshInterval;
        _holeWait = TimeSpan.MaxValue;
        var step = SpanOf(_resolution);
        var (points, endStep) = await FetchAsync(step);
        if (load != _load) return false;

        if (points.Count == 0)
        {
            // Nothing recorded, or a failed request. _visible stays true,
            // so the helm's checkbox stays checked and the next refresh
            // tries again.
            if (!askedByHelm) return false;
            await ClearAsync();
            _emptyResultInfo("No history points returned for the selected duration.");
            return false;
        }

        // A coarse track without its fine end: the next try comes soon, and
        // a drawn track that has one is better.
        bool complete = endStep <= CoarseFrom;
        if (!complete && !askedByHelm && _drawn?.EndStep <= CoarseFrom) return false;

        // [lat, lon, speedBucket] triples for the speed-colour renderer.
        var triples = new double[points.Count][];
        for (int i = 0; i < triples.Length; i++)
        {
            triples[i] = [points[i].Latitude, points[i].Longitude,
                          SpeedBuckets.Bucket(points[i].SpeedOverGround)];
        }
        if (complete) _refreshAfter = Shorter(Longer(step, MinRefreshInterval), MaxRefreshInterval);
        _drawn = new(triples, points[^1], endStep);
        await _overlaysJs.SetServerTrackAsync(triples, _withinBounds);
        return true;
    }

    /// <summary>
    /// The window's points, empty when there are none or the request
    /// failed, and the time between two of them at the end. The last two
    /// steps of a coarse track come at <see cref="RecentResolution"/>
    /// instead, so it ends at the boat:
    /// <code>
    /// 15 min steps:      |     |     |     |     |        now
    /// drawn:             |     |     |   |.......................|
    /// </code>
    /// Both requests name a duration, not times: the server counts it back
    /// on its own clock, which may be off this device's. Without points from
    /// the second the coarse track stands alone.
    /// </summary>
    private async Task<(List<TrackPoint> Points, TimeSpan EndStep)> FetchAsync(TimeSpan step)
    {
        var whole = GetAsync(_duration == "all" ? XmlConvert.ToString(Everything) : _duration, _resolution);
        var recent = step > CoarseFrom
            ? GetAsync(XmlConvert.ToString(Shorter(2 * step, SpanOf(_duration))), RecentResolution)
            : Task.FromResult<TrackPoint[]?>(null);
        List<TrackPoint> points = [.. await whole ?? []];
        if (await recent is { Length: > 0 } end && points.Count > 0)
        {
            int kept = points.FindIndex(p => p.Timestamp >= end[0].Timestamp);
            if (kept >= 0) points.RemoveRange(kept, points.Count - kept);
            points.AddRange(end);
            step = SpanOf(RecentResolution);
        }
        return (points, step);
    }

    // MapTrack path set: position + SOG only. The renderer colours by
    // speed bucket; the other columns would be sent and parsed for nothing.
    private Task<TrackPoint[]?> GetAsync(string timespan, string resolution) =>
        _trackApi.GetServerTrackPointsAsync(
            from: null, to: null, timespan, resolution, pathSet: TrackFetchPathSet.MapTrack);

    private Task ClearAsync()
    {
        _drawn = null;
        return _overlaysJs.ClearServerTrackAsync();
    }

    /// <summary>The time a duration or resolution of the settings stands
    /// for: "30s", "15m", "4h", "7d"; 100 years for "all".</summary>
    private static TimeSpan SpanOf(string shorthand)
    {
        if (!int.TryParse(shorthand.AsSpan(0, Math.Max(0, shorthand.Length - 1)), CultureInfo.InvariantCulture, out int n))
            return Everything;
        return shorthand[^1] switch
        {
            's' => TimeSpan.FromSeconds(n),
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            'd' => TimeSpan.FromDays(n),
            _ => Everything,
        };
    }

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;
    private static TimeSpan Longer(TimeSpan a, TimeSpan b) => a > b ? a : b;
}

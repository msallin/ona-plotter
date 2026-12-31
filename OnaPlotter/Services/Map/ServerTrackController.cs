using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The server's track on the chart: whether it is shown, over which window
/// (1h..7d, "all" for the long-term archive), at which resolution and
/// whether only within the current view.
/// The points stay in the <see cref="ServerTrackStore"/>, also from one visit
/// to the next. Mostly only their new end is asked for; the whole window when
/// the helm switches the track on, after a new link and once a day, with the
/// kept points drawn meanwhile. A shown track is refreshed as it ages
/// (<see cref="RefreshIfDueAsync"/>); the live trail covers the time since its end (<see cref="DrawnEnd"/>,
/// <see cref="LiveTrail"/>).
///
/// Lifecycle: instantiated by Map.razor in <c>OnAfterRenderAsync</c> once the
/// chart engine has opened. It needs no disposal: a closed chart draws
/// nothing.
/// </summary>
public sealed class ServerTrackController
{
    /// <summary>Shortest time between two loads of a track that ages as
    /// usual, and the wait after a failed one. A load costs the server a
    /// query of its history database.</summary>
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
    private static readonly TimeSpan RecentResolution = TimeSpan.FromSeconds(30);

    private readonly IMapLayerSource _map;
    private readonly ITrackApi _trackApi;
    private readonly ServerTrackStore _store;
    private readonly TimeProvider _time;
    private readonly Func<DateTime, TimeSpan> _ageOf;
    private readonly IToastService _toasts;

    private bool _visible;
    // Helm-picked history window. Settings-seeded; the chart draws the
    // track the same way whichever window applies.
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

    /// <param name="End">The last point.</param>
    /// <param name="EndStep">The time between two points where the track
    /// ends.</param>
    private sealed record DrawnTrack(TrackPoint End, TimeSpan EndStep);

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

    /// <summary>Whether the helm asked the chart to re-clip the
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

    /// <param name="map">The chart.</param>
    /// <param name="trackApi">The server's history.</param>
    /// <param name="store">The points kept between the visits.</param>
    /// <param name="time">This device's clock.</param>
    /// <param name="ageOf">The age of a time by the server's clock
    /// (<see cref="ServerTime.AgeOf"/>).</param>
    /// <param name="toasts">Tells the helm that a window has no points,
    /// or why it could not be read.</param>
    /// <param name="initialDuration">See <see cref="Duration"/>.</param>
    /// <param name="initialResolution">See <see cref="Resolution"/>.</param>
    /// <param name="initialWithinBounds">See <see cref="WithinBounds"/>.</param>
    public ServerTrackController(
        IMapLayerSource map,
        ITrackApi trackApi,
        ServerTrackStore store,
        TimeProvider time,
        Func<DateTime, TimeSpan> ageOf,
        IToastService toasts,
        string initialDuration,
        string initialResolution,
        bool initialWithinBounds)
    {
        _map = map;
        _trackApi = trackApi;
        _store = store;
        _ageOf = ageOf;
        _time = time;
        _toasts = toasts;
        _duration = initialDuration;
        _resolution = initialResolution;
        _withinBounds = initialWithinBounds;
    }

    /// <summary>Shows the track on a page that opens with it on: the kept
    /// points at once, then what they lack.</summary>
    public Task StartAsync()
    {
        _visible = true;
        var kept = Kept();
        if (kept.Length > 0) Draw(kept, Step);
        return ReloadAsync(askedByHelm: true);
    }

    /// <summary>The helm switches the track on or off. On, it is read whole:
    /// off and on again is what a helm tries on a track that lacks
    /// something.</summary>
    public Task ToggleAsync(bool enabled)
    {
        if (enabled)
        {
            _store.Distrust();
            return StartAsync();
        }

        _visible = false;
        _load++;
        Clear();
        return Task.CompletedTask;
    }

    /// <summary>Helm changed the duration dropdown; re-fetch when the
    /// layer is currently visible.</summary>
    public async Task SetDurationAsync(string duration)
    {
        if (string.Equals(duration, _duration, StringComparison.Ordinal)) return;
        _duration = duration;
        if (_visible) await ReloadAsync(askedByHelm: true);
    }

    /// <summary>Helm changed the resolution dropdown; re-fetch when
    /// the layer is currently visible. Same no-op-on-unchanged guard
    /// as <see cref="SetDurationAsync"/>: a re-render on an unrelated
    /// state change shouldn't fire a fresh request.</summary>
    public async Task SetResolutionAsync(string resolution)
    {
        if (string.Equals(resolution, _resolution, StringComparison.Ordinal)) return;
        _resolution = resolution;
        if (_visible) await ReloadAsync(askedByHelm: true);
    }

    /// <summary>
    /// Fetches the visible track again when it is due, one step of its
    /// resolution after the last load (within
    /// <see cref="MinRefreshInterval"/> and <see cref="MaxRefreshInterval"/>);
    /// before that there is no new point to draw. A clock set back doesn't
    /// hold it up. Cheap to call on every tick. Without points, or without
    /// the fine end the drawn track has, the drawn track stays and nothing
    /// is said: the helm didn't ask, and an empty answer doesn't mean the
    /// past is gone.
    /// The boat's recorded track doesn't vanish while it sails, but a
    /// history provider that restarts or lost its database answers empty.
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

    /// <summary>Helm flipped the within-current-view toggle. No re-fetch: the
    /// chart holds the whole track and re-clips on this toggle and on
    /// subsequent pan/zoom events.</summary>
    public void SetWithinBounds(bool within)
    {
        _withinBounds = within;
        _map.Layers.Track.SetServerTrackClipToBounds(within);
    }

    private TimeSpan Window => TrackChoices.SpanOf(_duration, fallback: TrackChoices.Everything);
    private TimeSpan Step => TrackChoices.SpanOf(_resolution, fallback: TimeSpan.FromMinutes(15));

    /// <summary>Fetches what the track lacks and draws it. Returns whether
    /// it did.</summary>
    /// <param name="askedByHelm">True when the helm turned the layer on or
    /// picked another window: with no points for it at all the old track,
    /// which answers another question, is cleared and the helm is
    /// told.</param>
    private async Task<bool> ReloadAsync(bool askedByHelm)
    {
        int load = ++_load;
        _loadedAt = _time.GetUtcNow();
        _refreshAfter = MinRefreshInterval;
        _holeWait = TimeSpan.MaxValue;
        var step = Step;
        var kept = Kept();
        var (answer, endStep) = await FetchAsync(kept, Window, step);
        if (load != _load) return false;

        if (answer.Value is not { Length: > 0 } points)
        {
            // Nothing recorded, or a failed request. _visible stays true,
            // so the helm's checkbox stays checked and the next refresh
            // tries again.
            if (askedByHelm && kept.Length == 0)
            {
                Clear();
                if (answer.Success) _toasts.Info("No history points returned for the selected duration.");
                else _toasts.Warning($"The ship track could not be read: {answer.Error ?? "no reason given"}");
            }
            return false;
        }

        // A coarse track without its fine end: the next try comes soon, and
        // a drawn track that has one is better.
        bool complete = endStep <= CoarseFrom;
        if (!complete && !askedByHelm && _drawn?.EndStep <= CoarseFrom) return false;

        if (complete) _refreshAfter = Shorter(Longer(step, MinRefreshInterval), MaxRefreshInterval);
        Draw(points, endStep);
        return true;
    }

    // With a line to every fix: a gap in the server's history is drawn straight.
    private void Draw(TrackPoint[] points, TimeSpan endStep)
    {
        _drawn = new(points[^1], endStep);
        _map.Layers.Track.SetServerTrack(TrackFix.Of(points, TimeSpan.MaxValue), _withinBounds);
    }

    /// <summary>
    /// The window's points, or why they could not be read, and the time
    /// between two of them at the end. The last two
    /// steps of a coarse track come at <see cref="RecentResolution"/>
    /// instead, so it ends at the boat:
    /// <code>
    /// 15 min steps:      |     |     |     |     |        now
    /// drawn:             |     |     |   |.......................|
    /// </code>
    /// All requests name a duration, not times: the server counts it back
    /// on its own clock, which may be off this device's. Without points from
    /// the fine one the coarse track stands alone.
    /// </summary>
    private async Task<(ApiResult<TrackPoint[]> Answer, TimeSpan EndStep)> FetchAsync(
        TrackPoint[] kept, TimeSpan window, TimeSpan step)
    {
        var coarse = FetchStepsAsync(kept, window, step);
        var recent = step > CoarseFrom
            ? GetAsync(Shorter(2 * step, window), RecentResolution)
            : NothingAsked;
        var answer = await coarse;
        return (await recent).Value is { Length: > 0 } end && answer.Value is { Length: > 0 } points
            ? (ApiResult<TrackPoint[]>.Ok(Joined(points, end)), RecentResolution)
            : (answer, step);
    }

    /// <summary>
    /// The window's points at the chosen resolution, or why they could not be
    /// read. After <paramref name="kept"/> points only
    /// the time since the last one is asked for, and two steps before it: the
    /// step it stands for was not over when it came.
    /// <code>
    /// kept:     |     |     |     |     |
    /// asked:                |     |     |     |  now
    /// </code>
    /// The whole window is asked for when that is due
    /// (<see cref="ServerTrackStore.WholeIsDue"/>). Its answer may be the
    /// shorter one, so kept points older than its first stay.
    /// </summary>
    private async Task<ApiResult<TrackPoint[]>> FetchStepsAsync(
        TrackPoint[] kept, TimeSpan window, TimeSpan step)
    {
        // An end in the future: the server's clock was set back, and the time
        // it shows twice belongs to both.
        var asked = kept.Length > 0 && !_store.WholeIsDue && WholeSeconds(_ageOf(kept[^1].Timestamp)) is var age && age >= -step
            ? Shorter(age + 2 * step, window)
            : window;
        var question = _store.Ask();
        var answer = await GetAsync(asked, step);
        if (asked < window && answer.Value is { Length: > 0 } end && !Continues(kept, end))
        {
            asked = window;
            answer = await GetAsync(window, step);
        }
        if (answer.Value is not { Length: > 0 } points) return answer;

        if (Continues(kept, points)) points = Joined(kept, points);
        _store.Keep(question, points, whole: asked == window);
        return ApiResult<TrackPoint[]>.Ok(points);
    }

    /// <summary>Whether <paramref name="added"/> holds the last kept point
    /// again. It does not when the server's clock was set or its history lost:
    /// then nothing tells what is missing in between.</summary>
    private static bool Continues(TrackPoint[] kept, TrackPoint[] added) =>
        kept.Length > 0 && added[0].Timestamp <= kept[^1].Timestamp;

    /// <summary>The kept points that are still in the window.</summary>
    private TrackPoint[] Kept()
    {
        var points = _store.Open(_store.KeyOf(_duration, _resolution));
        var window = Window;
        int first = Array.FindIndex(points, p => _ageOf(p.Timestamp) <= window);
        return first < 0 ? [] : points[first..];
    }

    /// <summary><paramref name="end"/> in place of all points from its first
    /// time on.</summary>
    private static TrackPoint[] Joined(TrackPoint[] points, TrackPoint[] end)
    {
        int from = Array.FindIndex(points, p => p.Timestamp >= end[0].Timestamp);
        return [.. from < 0 ? points : points.AsSpan(0, from), .. end];
    }

    private static readonly Task<ApiResult<TrackPoint[]>> NothingAsked = Task.FromResult(ApiResult<TrackPoint[]>.Ok([]));

    // MapTrack path set: position + SOG only. The renderer colours by
    // speed bucket; the other columns would be sent and parsed for nothing.
    private Task<ApiResult<TrackPoint[]>> GetAsync(TimeSpan window, TimeSpan resolution) =>
        _trackApi.GetServerTrackPointsAsync(
            from: null, to: null, window, resolution, pathSet: TrackFetchPathSet.MapTrack);

    private void Clear()
    {
        _drawn = null;
        _map.Layers.Track.ClearServerTrack();
    }

    private static TimeSpan WholeSeconds(TimeSpan span) => TimeSpan.FromSeconds(Math.Ceiling(span.TotalSeconds));
    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;
    private static TimeSpan Longer(TimeSpan a, TimeSpan b) => a > b ? a : b;
}

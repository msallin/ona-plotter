using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// The rules for changing a source's URLs (a weather forecast step, a chart
/// republished): always a new source handle, through
/// <see cref="MapFrame.ReplaceSource"/> only. A swap never reduces what the helm
/// sees.
///
/// <para><b>Staged.</b> The new source selects, requests and retains its
/// visible tiles behind the drawn one, which keeps drawing. It has no rings, so
/// a swap costs at most one viewport of textures, and it does not count as a
/// chart for <see cref="TileBudget.RingsFor"/>.</para>
///
/// <para><b>Taking over.</b> Only when it covers what is drawn, by the source's
/// <see cref="SwapPolicy"/> (set at <see cref="MapFrame.AddChart"/>, inherited
/// by replacements):
/// <list type="bullet">
///   <item><see cref="SwapPolicy.Coverage"/> (charts): at least one visible
///   tile loaded, or filled from a coarser one; at one tile zoom with the drawn
///   chart, every tile loaded on the drawn chart is loaded or 404'd on the
///   staged one, and the staged one has at least as many loaded; at different
///   tile zooms at least the drawn one's loaded share. With
///   <see cref="MissingTile.Coarser"/> it also has at least as many (or that
///   share) that show all there is (<see cref="TileSelection.Shown"/>). A 404
///   alone never counts, and a hole that is filled only against a hole of the
///   drawn chart, or at different tile zooms against a tile no finer than what
///   fills it. So a republish that lost its tiles never replaces a chart that
///   has them, nor one without any tile a blank one.</item>
///   <item><see cref="SwapPolicy.Freshness"/> (the rain radar): its share of
///   visible tiles that are in (loaded or 404'd: "no data here") is at least
///   the drawn one's. A frame with holes, or with no data in view, replaces the
///   previous frame.</item>
/// </list>
/// It goes as soon as it is complete (every visible tile loaded or 404'd) and
/// covers; from <see cref="SwapTimeoutMs"/> after staging also when it covers
/// without being complete. A tile in flight or in a retry backoff is not in:
/// offline, the drawn source stays for as long as the outage lasts.</para>
///
/// <para><b>The swap.</b> <see cref="IMapFrameSink.SourceSwapped"/>, the old
/// source's cancels and frees, and the new one's
/// <see cref="IMapFrameSink.DrawChanged"/> go out in one frame, in that order
/// (no <see cref="IMapFrameSink.SourceRemoved"/>: the chart stays); its rings
/// are restored and the active chart follows.</para>
///
/// <para><b>Stalled</b> (<see cref="MapFrame.IsSwapStalled"/>). A swap that
/// cannot take over stays staged. It is stalled once it is past the deadline
/// and nothing can change that any more: no visible tile in flight, and none
/// waiting for a retry it has not yet failed <see cref="StallAfterFailures"/>
/// times in a row, but for those its origin being offline holds. What is left
/// is loaded, 404'd, failing for good or held by a dead link; a slow tile is no
/// stall. The facade then keeps waiting or drops the replacement with
/// <see cref="MapFrame.CancelReplacement"/>, which keeps the drawn source.</para>
///
/// <para><b>Queued.</b> A replacement while one is staged waits behind it: the
/// staged one keeps loading (none of its requests is cancelled), and a newer
/// replacement takes the queued one's place. When the staged one takes over,
/// the queued one is staged behind it. A weather animation stepping faster than
/// its tiles load therefore shows only complete steps, skipping the ones it
/// outran, at the speed the tiles arrive. A facade should still apply
/// back-pressure: step only while <see cref="MapFrame.IsSwapPending"/> is
/// false.</para>
///
/// <para><b>Handles.</b> <see cref="MapFrame.ReplaceSource"/> takes the drawn
/// one (the one last reported by <see cref="IMapFrameSink.SourceSwapped"/>).
/// <see cref="MapFrame.RemoveChart"/> removes the whole chart and
/// <see cref="MapFrame.CancelReplacement"/> only its pending replacements; both
/// accept any handle of the chart (drawn, staged or queued). A queued handle
/// replaced by a newer one was never announced to JS
/// (<see cref="IMapFrameSink.SourceAdded"/> comes only at staging), so it
/// disappears without an event: the facade simply forgets it.</para>
///
/// <para>It decides and keeps the chain; the frame acts. Staging, the
/// swap and dropping a replacement each come with sink calls, frees and
/// cancels, which stay in <see cref="MapFrame"/>: it asks
/// <see cref="CheckStaged"/> once per tick, completes the swaps in
/// <see cref="Ready"/> (<see cref="Promote"/> moves the chain on), and
/// removes what <see cref="DropPending"/> hands back. The chain lives on
/// the <see cref="ChartTiles"/> themselves; this reads the frame's chart
/// list, cache, failures, link state and requests in flight, and never
/// changes them.</para>
///
/// <para>A readiness check scans the visible sets of the staged and the
/// drawn chart, so it runs only on a reply for either, a re-selection, a
/// link change and once at the deadline (<see cref="ChartTiles.SwapCheck"/>),
/// never per frame.</para>
/// </summary>
internal sealed class SwapCoordinator
{
    /// <summary>How long a staged source waits to be complete before it
    /// may also take over with coverage at least the drawn chart's.</summary>
    public const double SwapTimeoutMs = 10_000;

    /// <summary>Consecutive transient failures after which a staged
    /// tile no longer counts as "may still load" for
    /// <see cref="MapFrame.IsSwapStalled"/> (it keeps being retried):
    /// between the first and the fifth failure lie 1 + 2 + 4 + 8 = 15 s of
    /// backoff plus the four retries' fetch times (each at most
    /// <see cref="MapFrame.FetchTimeoutMs"/>).</summary>
    public const int StallAfterFailures = 5;

    private readonly List<ChartTiles> _charts;
    private readonly TileCache _cache;
    private readonly TileRetryPolicy _retries;
    private readonly OriginLinks _links;
    private readonly HashSet<TileKey> _inFlight;
    // Staged charts that may take over in this tick.
    private readonly List<ChartTiles> _ready = [];

    /// <param name="charts">The frame's charts in retain order (read only
    /// here; a concrete list, so a <c>foreach</c> allocates nothing).</param>
    /// <param name="inFlight">The frame's requests in flight.</param>
    public SwapCoordinator(List<ChartTiles> charts, TileCache cache, TileRetryPolicy retries, OriginLinks links,
        HashSet<TileKey> inFlight)
    {
        _charts = charts;
        _cache = cache;
        _retries = retries;
        _links = links;
        _inFlight = inFlight;
    }

    /// <summary>Staged sources that turned stalled, ever: a change tells the
    /// host a stall arrived in this tick.</summary>
    public long StallCount { get; private set; }

    /// <summary>A replacement source is loading behind a drawn one.</summary>
    public bool IsPending
    {
        get
        {
            foreach (var chart in _charts)
                if (chart.IsStaged) return true;
            return false;
        }
    }

    /// <summary>The drawn chart behind a drawn, staged or queued handle;
    /// null for an unknown one.</summary>
    public ChartTiles? DrawnChartOf(int source)
    {
        foreach (var chart in _charts)
        {
            if (chart.Source == source) return chart.Replaces ?? chart;
            if (chart.Queued?.Source == source) return chart;
        }
        return null;
    }

    /// <summary>The chart behind <paramref name="source"/> (any handle) has
    /// a staged replacement that is stalled.</summary>
    public bool IsStalled(int source) => DrawnChartOf(source)?.ReplacedBy is { Stalled: true };

    /// <summary>The drawn chart has a staged or a queued replacement.</summary>
    public static bool HasPending(ChartTiles drawn) => drawn.ReplacedBy is not null || drawn.Queued is not null;

    /// <summary>The earliest swap deadline not yet checked; +inf with none.</summary>
    public double NextDeadlineMs()
    {
        double next = double.PositiveInfinity;
        foreach (var chart in _charts)
            if (chart.IsStaged && !chart.DeadlineChecked) next = Math.Min(next, chart.SwapDeadlineMs);
        return next;
    }

    /// <summary>A reply for a staged chart's tile, or for the drawn chart
    /// it would replace, may change whether it can take over.</summary>
    public static void MarkCheck(ChartTiles chart)
    {
        if (chart.IsStaged) chart.SwapCheck = true;
        else if (chart.ReplacedBy is { } staged) staged.SwapCheck = true;
    }

    /// <summary>Whether a staged chart is stalled depends on the link
    /// state: every staged chart re-checks.</summary>
    public void MarkStagedChecks()
    {
        foreach (var chart in _charts)
            if (chart.IsStaged) chart.SwapCheck = true;
    }

    /// <summary>A replacement for <paramref name="drawn"/> while one is
    /// staged waits behind it, in place of any older queued step (which
    /// never requested anything). False when nothing is staged: the frame
    /// stages it (<see cref="Stage"/>).</summary>
    public static bool Queue(ChartTiles drawn, ChartTiles next)
    {
        if (drawn.ReplacedBy is null) return false;
        next.IsQueued = true;
        drawn.Queued = next;
        return true;
    }

    /// <summary>Stages <paramref name="next"/> behind <paramref name="drawn"/>,
    /// its deadline <see cref="SwapTimeoutMs"/> from <paramref name="nowMs"/>.
    /// The frame inserts it after the drawn chart and announces it.</summary>
    public static void Stage(ChartTiles drawn, ChartTiles next, double nowMs)
    {
        next.Stage(drawn, nowMs + SwapTimeoutMs);
        drawn.ReplacedBy = next;
    }

    /// <summary>Forgets the drawn chart's queued replacement and returns
    /// its staged one, for the frame to remove; null when none is staged.</summary>
    public static ChartTiles? DropPending(ChartTiles drawn)
    {
        drawn.Queued = null;
        return drawn.ReplacedBy;
    }

    /// <summary>Takes a removed chart out of its chain.</summary>
    public static void Unlink(ChartTiles chart)
    {
        if (chart.Replaces is { } replaced) replaced.ReplacedBy = null;
        if (chart.ReplacedBy is { } replacement) replacement.Replaces = null;
        chart.Replaces = null;
        chart.ReplacedBy = null;
    }

    /// <summary>Checks every staged chart that asks for it
    /// (<see cref="ChartTiles.SwapCheck"/>) or whose deadline has just
    /// passed: the ones that may take over go to <see cref="Ready"/>, the
    /// others' stall flag is set. True when any is ready.</summary>
    public bool CheckStaged(double nowMs)
    {
        foreach (var chart in _charts)
        {
            if (!chart.IsStaged) continue;
            bool overdue = nowMs >= chart.SwapDeadlineMs;
            bool deadlineNow = overdue && !chart.DeadlineChecked;
            if (!chart.SwapCheck && !deadlineNow) continue;
            chart.SwapCheck = false;
            chart.DeadlineChecked |= overdue;
            if (MayTakeOver(chart, overdue)) _ready.Add(chart);
            else
            {
                bool stalled = overdue && NothingLeftToLoad(chart);
                if (stalled && !chart.Stalled) StallCount++;
                chart.Stalled = stalled;
            }
        }
        return _ready.Count > 0;
    }

    /// <summary>The staged charts <see cref="CheckStaged"/> found ready, in
    /// chart order; valid until <see cref="ClearReady"/>.</summary>
    public ReadOnlySpan<ChartTiles> Ready => CollectionsMarshal.AsSpan(_ready);

    public void ClearReady() => _ready.Clear();

    /// <summary>The swap: <paramref name="staged"/> becomes the drawn chart
    /// (its rings restored) and its predecessor leaves the chain. Returns
    /// the predecessor's queued replacement, to be staged behind it next.</summary>
    public static ChartTiles? Promote(ChartTiles staged)
    {
        var old = staged.Replaces!;
        var queued = old.Queued;
        old.Queued = null;
        old.ReplacedBy = null;
        staged.Unstage();
        return queued;
    }

    /// <summary>The share of the chart's visible tiles that show all there is
    /// (<see cref="TileSelection.Shown"/>), 0 to 1; 1 for a chart showing
    /// nothing at this zoom (nothing to wait for).</summary>
    public double Coverage(ChartTiles chart) => ShareOfVisible(chart, Shown(chart));

    /// <summary>Every tile of the chart in the view shows all there is, and
    /// there is one. A 404 is a hole, unless a coarser tile fills it; a file
    /// that came empty is not.</summary>
    public bool CoversView(ChartTiles chart) =>
        chart.Selection.Visible.Length is > 0 and var visible && Shown(chart) == visible;

    // Covers what the drawn chart shows, and is complete or past the
    // deadline.
    private bool MayTakeOver(ChartTiles staged, bool overdue) =>
        (overdue || Complete(staged)) && Covers(staged, staged.Replaces!);

    // No visible tile is in flight or waiting for a retry it has not yet
    // failed StallAfterFailures times: nothing can still change the swap.
    private bool NothingLeftToLoad(ChartTiles staged) =>
        NothingLeftToLoad(staged, staged.Selection.Visible) && NothingLeftToLoad(staged, staged.Selection.Coarser);

    private bool NothingLeftToLoad(ChartTiles staged, ReadOnlySpan<PlacedTile> tiles)
    {
        bool offline = _links.IsOffline(staged.Origin);
        foreach (var t in tiles)
        {
            var key = new TileKey(staged.Source, t.Id);
            if (_retries.StateOf(key) != TileState.Pending) continue;
            if (_retries.HasStalled(key)) continue;
            // Held by its origin's dead link (its probe aside).
            if (offline && !_inFlight.Contains(key)) continue;
            return false;
        }
        return true;
    }

    // By the staged source's policy.
    private bool Covers(ChartTiles staged, ChartTiles drawn)
    {
        if (staged.Policy == SwapPolicy.Freshness) return InShare(staged) >= InShare(drawn);
        int loaded = Loaded(staged), shown = Shown(staged);
        if (staged.Selection.Visible.Length > 0 && loaded + shown == 0) return false;
        // Loaded against loaded, and shown against shown: a hole filled from a
        // coarser tile is no match for a tile, and a tile that waits for what
        // lies under it none for one that has it.
        // At different zooms the tiles do not correspond: the shares. A hole
        // filled from the zoom of the drawn tiles or a finer one loses nothing,
        // so there it is a match for a tile; where none is drawn, any is.
        if (staged.Selection.TileZoom is not { } z || drawn.Selection.TileZoom != z)
        {
            loaded += HolesFilledFrom(staged, drawn.Selection.TileZoom ?? 0);
            return ShareOfVisible(staged, loaded) >= ShareOfVisible(drawn, Loaded(drawn)) && Coverage(staged) >= Coverage(drawn);
        }
        // At one tile zoom also tile by tile: what the drawn chart has loaded
        // is loaded or 404'd on the staged one.
        foreach (var t in drawn.Selection.Visible)
            if (_cache.Contains(new TileKey(drawn.Source, t.Id))
                && _retries.StateOf(new TileKey(staged.Source, t.Id)) == TileState.Pending) return false;
        return loaded >= Loaded(drawn) && shown >= Shown(drawn);
    }

    private static double ShareOfVisible(ChartTiles chart, int tiles) =>
        chart.Selection.Visible.Length is > 0 and var visible ? (double)tiles / visible : 1;

    private int Loaded(ChartTiles chart)
    {
        int loaded = 0;
        foreach (var t in chart.Selection.Visible)
            if (_cache.Contains(new TileKey(chart.Source, t.Id))) loaded++;
        return loaded;
    }

    // The visible tiles the server does not have that show a coarser one of
    // this zoom or finer.
    private int HolesFilledFrom(ChartTiles chart, int coarsestZoom)
    {
        if (chart.Chart.Missing != MissingTile.Coarser) return 0;
        int filled = 0;
        foreach (var t in chart.Selection.Visible)
        {
            if (_retries.StateOf(new TileKey(chart.Source, t.Id)) != TileState.Failed) continue;
            var id = t.Id;
            while (id.Z > coarsestZoom)
            {
                id = id.Parent();
                if (!_cache.Contains(new TileKey(chart.Source, id))) continue;
                filled++;
                break;
            }
        }
        return filled;
    }

    // Without coarser tiles below, that is every loaded one, also before the
    // chart selects again.
    private int Shown(ChartTiles chart) => chart.Chart.Missing == MissingTile.Coarser ? chart.Selection.Shown : Loaded(chart);

    private bool Complete(ChartTiles chart) => !AnyPending(chart, chart.Selection.Visible) && !AnyPending(chart, chart.Selection.Coarser);

    private bool AnyPending(ChartTiles chart, ReadOnlySpan<PlacedTile> tiles)
    {
        foreach (var t in tiles)
            if (_retries.StateOf(new TileKey(chart.Source, t.Id)) == TileState.Pending) return true;
        return false;
    }

    // Share of the visible tiles that are in: loaded or 404'd ("no data").
    private double InShare(ChartTiles chart)
    {
        var visible = chart.Selection.Visible;
        if (visible.Length == 0) return 1;
        int done = 0;
        foreach (var t in visible)
            if (_retries.StateOf(new TileKey(chart.Source, t.Id)) != TileState.Pending) done++;
        return (double)done / visible.Length;
    }
}

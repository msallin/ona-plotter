using System.Diagnostics;
using System.Runtime.InteropServices;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine;

/// <summary>
/// Layout of one tile request in <see cref="IMapFrameSink.RequestTiles"/>:
/// <see cref="Stride"/> ints. JS builds the URL from the source's
/// template (<see cref="IMapFrameSink.SourceAdded"/>) and z/x/y, so no
/// string crosses per tile.
/// </summary>
public static class TileRequest
{
    /// <summary>Ints per request.</summary>
    public const int Stride = 5;

    /// <summary>The request id: JS names the request, and its texture once
    /// it loads, by it (<see cref="MapFrame.OnTileLoaded"/>).</summary>
    public const int Id = 0;
    /// <summary>The source handle (<see cref="TileKey.Source"/>).</summary>
    public const int Source = 1;
    public const int Z = 2;
    /// <summary>Wrapped into <c>0..2^z-1</c>.</summary>
    public const int X = 3;
    public const int Y = 4;
}

/// <summary>
/// What the frame hands to the renderer. The engine host implements it
/// over the bridge; tests record it.
///
/// <para>A callback may read the frame (<see cref="MapFrame.StateOf"/>, a
/// chart's selection) but must not call back into it: every
/// <see cref="MapFrame"/> entry point throws while a callback runs, and
/// the spans handed over alias reused buffers, valid during the call
/// only. JS replies (<see cref="MapFrame.OnTileLoaded"/> and the others)
/// are therefore always asynchronous: never from inside the
/// <c>[JSImport]</c> call that carried the request.</para>
/// </summary>
public interface IMapFrameSink
{
    /// <summary>A tile source exists from now on: JS keeps its URL
    /// template (with <c>{z}</c>, <c>{x}</c>, <c>{y}</c>) under the handle.
    /// Sent once per source: from <see cref="MapFrame.AddChart"/>, or when a
    /// replacement is staged.</summary>
    /// <param name="kind">What JS does with a tile: uploads it and replies
    /// <see cref="MapFrame.OnTileLoaded(int, int, int, int, int, double)"/>, or
    /// hands its bytes over (<see cref="MapFrame.OnTileArrived"/>).</param>
    void SourceAdded(int source, string urlTemplate, TileSourceKind kind);

    /// <summary>The source is gone: JS drops its template, and the host
    /// removes the chart's batch in the same frame. Its textures and
    /// requests have been freed and cancelled already. Also sent for a staged
    /// replacement that is dropped: that source has no batch of its own, and
    /// the drawn chart's stays.</summary>
    void SourceRemoved(int source);

    /// <summary>A replacement (<see cref="MapFrame.ReplaceSource"/>) took
    /// over: <paramref name="next"/> is the chart's handle from now on, and
    /// <paramref name="old"/> is gone. JS drops the old template; the
    /// chart's layer and batch stay (it is the same chart), so this is not
    /// a removal and no <see cref="SourceRemoved"/> follows. The old
    /// source's frees and cancels come next, then
    /// <see cref="DrawChanged"/> for <paramref name="next"/>, all in the
    /// same frame.</summary>
    void SourceSwapped(int old, int next);

    /// <summary>Tiles to fetch, <see cref="TileRequest.Stride"/> ints each,
    /// in priority order: the visible tiles of every chart, then ring tiles
    /// (see the <see cref="MapFrame"/> class remarks on the order of
    /// requests), per chart nearest the viewport centre first. JS keeps the
    /// order, with at most <see cref="MapFrame.FetchesPerOrigin"/> fetches per
    /// origin under way. Every
    /// fetch has a timeout (<see cref="MapFrame.FetchTimeoutMs"/> from when
    /// it is issued) after which JS aborts it and
    /// replies <see cref="MapFrame.OnTileFailed"/> with status 0, so no
    /// request stays in flight for ever.</summary>
    void RequestTiles(ReadOnlySpan<int> requests);

    /// <summary>Requests no longer wanted: JS aborts them (an
    /// <c>AbortController</c> per request), drops any texture it already
    /// decoded for them, and sends no reply. Their ids are retired, so a
    /// reply that races the cancel is stale and its texture freed.</summary>
    void CancelTiles(ReadOnlySpan<int> ids);

    /// <summary>Tile textures to free. An id JS does not hold is a no-op.</summary>
    void FreeTiles(ReadOnlySpan<int> ids);

    /// <summary>The chart's draw list changed: rebuild its batch from
    /// <see cref="TileSelection.Draw"/>.</summary>
    void DrawChanged(ChartTiles chart);
}

/// <summary>
/// The per-frame tile work, without the interop: tile
/// selection, the texture cache, every tile request and its id, failures
/// and retries, the link state per origin and source swaps. The host
/// drives it with JS's replies and one <see cref="Tick"/> per animation
/// frame; everything it must tell JS comes out through the
/// <see cref="IMapFrameSink"/>. The camera export is the host's
/// (<see cref="CameraExporter"/>).
///
/// <para>It is the facade over three internal parts, each with its own
/// tests: <see cref="TileRetryPolicy"/> (404 marks, the retry and refresh
/// ladders, the wake grid), <see cref="OriginLinks"/> (offline, probes,
/// demands) and <see cref="SwapCoordinator"/> (the replacement chain and
/// when a swap goes through). The frame keeps the cache, the ids, the
/// requests in flight and every sink call.</para>
///
/// <para><b>Caching rule.</b> Nothing is recomputed or sent unless one of
/// its inputs changed:
/// <list type="bullet">
///   <item>A chart re-selects only when the camera
///   <see cref="MapCamera.Version"/>, its metadata, its rings or one of its
///   own tiles its draw list depends on changed, and reports a change only
///   when the tile sets or the draw list did (<see cref="ChartTiles"/>): a
///   pan inside the covered tiles changes nothing.</item>
///   <item>Retain, cancels and requests run only in a frame where a
///   selection changed, a chart was added or removed, or the active chart
///   changed.</item>
/// </list>
/// So a frame with an unmoved camera and no tile events does no
/// selection and no retain, and allocates nothing. Tile
/// events only record state; the work they cause happens once, in the
/// next <see cref="Tick"/>, however many arrive in between.</para>
///
/// <para><b>Order per animation frame</b> (host):
/// <list type="number">
///   <item>gestures <c>Process(batch)</c>, then gestures <c>Tick(t)</c>;
///   when an interaction comes to rest the recognizer calls
///   <see cref="MapCamera.Settle"/>, which raises
///   <see cref="MapCamera.WorldRebased"/> (layers re-unwrap) and then
///   <see cref="MapCamera.BoundsChanged"/> (bounds-filtered layers);</item>
///   <item>layers <see cref="SceneBuffers.Set"/> their batches;</item>
///   <item><see cref="Tick"/>(t): the host rebuilds a chart's batch on
///   <see cref="IMapFrameSink.DrawChanged"/> and removes it on
///   <see cref="IMapFrameSink.SourceRemoved"/>, both in this frame; then
///   the host's <see cref="CameraExporter.TryExport"/>;</item>
///   <item><see cref="SceneBuffers.TakeChanges"/> and the uploads;</item>
///   <item>draw.</item>
/// </list></para>
///
/// <para><b>Request ids.</b> The frame assigns one id per request
/// (<see cref="TileRequestIds"/>); it names the texture once loaded and is
/// retired when the texture is freed (evicted, its source removed, lost)
/// or the request failed or was cancelled. A reply for a retired id is
/// stale: a loaded one is freed at once, any other ignored.</para>
///
/// <para><b>Order of requests.</b> What the helm sees comes first: a pass
/// sends the visible tiles of every chart, and ring tiles only when the
/// one rule for them (<c>RingsMayGo</c>) holds:
/// <list type="bullet">
///   <item>the camera has been still for <see cref="RingSettleMs"/>, where
///   only a gesture or an animated move counts as moving (the host tells
///   <see cref="Tick"/>). Following the boat and turning course-up do not,
///   so rings load under way;</item>
///   <item>no visible tile of any chart, staged ones included, is in flight
///   for the first time (a ring tile in flight that came into view is one).
///   A tile that failed before (a retry, a refresh) or sits on an offline
///   origin holds nothing, so a tile that hangs holds the rings once: for
///   its time in JS's fetch queue plus one fetch timeout.</item>
/// </list>
/// Rings go out in portions, at most <see cref="RingPortion"/> ring tiles
/// in flight per origin: JS serves an origin's requests in the order sent,
/// so what a pan or another chart brings into view waits behind one
/// portion, plus tiles that were in view themselves and are still loading.
/// A chart owes its rings until all of them are sent: a later <see cref="Tick"/> sends more, after the reply
/// that makes room or ends the hold, or at <see cref="NextWakeMs"/>.
/// An offline origin's ring tiles are not sent anyway and only compete for
/// its probe, so the rule leaves them alone.</para>
///
/// <para><b>Cancelling.</b> A request whose tile leaves the retained set
/// (Visible, Ring, Draw and Coarser of every chart) before it loaded is
/// cancelled in that frame's retain: panning on, or changing tile zoom,
/// aborts what is no longer wanted.</para>
///
/// <para><b>Failures.</b> Only an HTTP 404 means "no such tile":
/// <list type="bullet">
///   <item>A visible tile's 404 marks it failed: it draws nothing, and
///   nothing is borrowed for it unless its source has
///   <see cref="MissingTile.Coarser"/>. Of that every visible tile needs the
///   nearest coarser one (<see cref="TileSelection.Coarser"/>), which counts
///   as visible in all of this. Under
///   <see cref="SwapPolicy.Coverage"/> it is not requested again while it
///   stays retained and counts towards the chart's downshift (applied by the
///   chart, see <see cref="ChartTiles.Chart"/>);
///   under <see cref="SwapPolicy.Freshness"/> it never downshifts and is
///   asked again by a refresh in the retry backoff (so
///   <see cref="NextWakeMs"/> covers it): first <see cref="TileRetryPolicy.RefreshBaseMs"/>,
///   doubling per further 404 up to <see cref="TileRetryPolicy.RefreshMaxMs"/>, reset by a
///   load, on the wake grid (below). A transient failure of a refresh
///   keeps its level: the next one is due at the same interval. The
///   refresh is served while the tile is retained, in the view or in the
///   ring.</item>
///   <item>A ring prefetch's 404 is not trusted for the draw list (the
///   tile stays pending) and only stops re-requests while it remains a
///   ring tile; once it becomes visible it is requested again.</item>
///   <item>Anything else (0 for a network failure or a fetch timeout,
///   5xx, 429, 403 ...) is transient: the tile stays pending (a coarser one
///   is passed over after <see cref="SwapCoordinator.StallAfterFailures"/>
///   in a row, for the next one up) and is
///   retried after a backoff of <see cref="TileRetryPolicy.RetryBaseMs"/> doubling per
///   failure, measured from the failure's own time (the
///   <c>performance.now()</c> JS reports it with), never by a wall clock;
///   once the doubling reaches <see cref="TileRetryPolicy.RetryMaxMs"/> the retry is due
///   at the next <see cref="TileRetryPolicy.RetryMaxMs"/> point of the wake grid.</item>
///   <item><see cref="TileReply.Unusable"/> (the server's tile is damaged or
///   too large) marks the tile failed too, a ring tile as well, and it is not
///   requested again while it stays retained. It says nothing about the
///   pyramid, so it never downshifts.</item>
/// </list>
/// <b>The wake grid.</b> Every long wait (a capped retry, a refresh, a
/// link probe) is due at the next point after the failure of a grid of
/// its interval: <c>phase + k · interval</c>, never the failure's own
/// time. Every interval is <see cref="TileRetryPolicy.RetryMaxMs"/> · 2^n, so the grids
/// nest and the waits of a view coalesce into one wake per interval,
/// across sources and backoff levels. The phase is one random offset per
/// frame (<see cref="GridPhaseMs"/>), so devices reloaded together do not
/// hit a server in step.
/// <b>Link down</b> is per origin: the scheme, host and port of a
/// source's URL template (<see cref="UrlOrigin"/>), resolved once when
/// the source is added, so the boat's Signal K server answering says
/// nothing about an internet weather server. After
/// <see cref="OriginLinks.OfflineAfterFailures"/> status 0 failures in a row from one
/// origin, with no load or HTTP answer from it in between, that origin is
/// offline (<see cref="IsOffline"/>): nothing of it is requested, neither
/// waits nor tiles coming into view, except one probe at a time, its
/// nearest pending tile across its charts, on the grid: first
/// <see cref="TileRetryPolicy.RetryMaxMs"/>, doubling per failed probe up to
/// <see cref="OriginLinks.OfflineProbeMaxMs"/> while the view is still. A visible
/// tile held for the first time in the offline spell that never failed
/// (no retry entry, no 404) is a demand: the next probe is due at the
/// next <see cref="TileRetryPolicy.RetryMaxMs"/> point and is the nearest such tile (a
/// demand probe), so a router that regains the internet without the
/// browser noticing shows a new area within 30 s. Ring tiles, tiles held
/// in view before in the spell (a zoom inside one tile zoom, fewer rings,
/// a context restore) and tiles that already failed make no demand; a
/// tile that left the retained set is forgotten and is new when it comes
/// back. A probe that ends without an answer (cancelled by a pan,
/// <see cref="RemoveChart"/>, <see cref="CancelReplacement"/> or a
/// completed swap, or lost with the context) is followed by the next one
/// at the next <see cref="TileRetryPolicy.RetryMaxMs"/> point. Every probe is due on the
/// grid at least <see cref="TileRetryPolicy.RetryMaxMs"/> after the previous one was
/// sent, so an offline origin costs at most one request per grid
/// interval, at least 30 s apart, while the view changes. When an origin
/// goes offline, all but its <see cref="FetchesPerOrigin"/> oldest requests
/// are cancelled: those still wait in JS's queue, where each batch would
/// take a fetch timeout and the probe would come after them. They are held
/// like the origin's other tiles, without a demand; the oldest, whose
/// fetches run, may still answer. A load or HTTP
/// answer (404, 5xx ...) from the origin ends its offline state: what it
/// held goes out on the next <see cref="Tick"/>. The host calls <see cref="OnNetworkOnline"/> on the
/// browser's <c>online</c> event and when the page is shown again: that
/// ends it for every origin, pulls every transient wait in to now
/// (refreshes after a 404 keep theirs) and asks anew for the tiles in
/// flight, whose requests may hang in a dead link.
/// A failure or backoff is forgotten once its tile leaves the retained
/// set, so the tile is requested afresh when it comes back. A failure
/// reported for a tile already out of the retained set is not recorded
/// at all.</para>
///
/// <para><b>Tiles of data</b> (<see cref="TileSourceKind.Bytes"/>). Their
/// files reach the engine as they came (<see cref="OnTileArrived"/>) and are
/// loaded once decoded (<see cref="OnTileLoaded(int, long, double, bool)"/>), some
/// frames later. In between such a tile is in flight, so it can be cancelled,
/// holds the rings and is not asked for again; but its origin has answered, so
/// a dead link found meanwhile does not drop it, and its decoding says nothing
/// about the link. What outlived a lost GPU context is given back with
/// <see cref="Restore"/>.</para>
///
/// <para><b>Time and waking.</b> Every entry point that can be late
/// (<see cref="Tick"/>, the JS replies, <see cref="OnNetworkOnline"/>) takes JS's
/// <c>performance.now()</c>; the frame keeps the latest it has seen, so
/// its clock never runs backwards. Nothing in the frame wakes itself: the
/// host requests an animation frame after every JS reply, camera mutation
/// and layer change (and <see cref="OnNetworkOnline"/>), and keeps one
/// timer for <see cref="NextWakeMs"/> (checked after every
/// <see cref="Tick"/>), so a retry, a probe or a swap
/// deadline is served on time with the screen untouched. On a context
/// loss the host disarms the timer; after <see cref="Invalidate"/> the
/// frame reports no wake until its next <see cref="Tick"/>, after which the
/// host re-arms it.</para>
///
/// <para><b>Changing a source's URLs</b> (a weather forecast step, a
/// chart republished) is a new source handle, through
/// <see cref="ReplaceSource"/> only. The rule is that a swap never reduces
/// what the helm sees:
/// <list type="bullet">
///   <item>The new source is staged: it selects, requests and retains its
///   visible tiles (no rings, so a swap costs at most one viewport of
///   textures) behind the drawn one, which keeps drawing.</item>
///   <item>It takes over only when it covers what is drawn, by the
///   source's <see cref="SwapPolicy"/> (set at <see cref="AddChart"/>,
///   inherited by replacements):
///   <list type="bullet">
///     <item><see cref="SwapPolicy.Coverage"/> (charts): at least one
///     visible tile loaded, or filled from a coarser one; at one tile zoom
///     with the drawn chart, every tile loaded on the drawn chart is loaded
///     or 404'd on the staged one, and the staged one has at least as many
///     loaded; at different tile zooms at least the drawn one's loaded share.
///     With <see cref="MissingTile.Coarser"/> it also has at least as many
///     (or that share) that show all there is
///     (<see cref="TileSelection.Shown"/>). A 404 alone never counts, and a
///     hole that is filled only against a hole of the drawn chart, or at
///     different tile zooms against a tile no finer than what fills it. So a
///     republish that lost its tiles never replaces a chart that has
///     them, nor one without any tile a blank one.</item>
///     <item><see cref="SwapPolicy.Freshness"/> (the rain radar): its share of
///     visible tiles that are in (loaded or 404'd: "no data here") is at
///     least the drawn one's. A frame with holes, or with no data in
///     view, replaces the previous frame.</item>
///   </list></item>
///   <item>It takes over as soon as it is complete (every visible tile
///   loaded or 404'd) and covers; from <see cref="SwapCoordinator.SwapTimeoutMs"/> after
///   staging also when it covers without being complete. A tile in
///   flight or in a retry backoff is not in: offline, the drawn source
///   stays for as long as the outage lasts. The check runs on replies
///   for either source and once at the deadline, never per frame.</item>
///   <item>A swap that cannot take over stays staged. It is stalled
///   (<see cref="IsSwapStalled"/>) once it is past the deadline and nothing
///   can change that any more: no visible tile in flight, and none
///   waiting for a retry it has not yet failed
///   <see cref="SwapCoordinator.StallAfterFailures"/> times in a row, and none held by
///   its origin being offline (<see cref="IsOffline"/>); what is left is
///   loaded, 404'd, failing for good or held by a dead link. A slow tile is therefore not a
///   stall. The facade then keeps waiting or drops the replacement with
///   <see cref="CancelReplacement"/>, which keeps the drawn source.</item>
///   <item>At the swap <see cref="IMapFrameSink.SourceSwapped"/>, the old
///   source's cancels and frees, and the new one's
///   <see cref="IMapFrameSink.DrawChanged"/> go out in one frame, in that
///   order (no <see cref="IMapFrameSink.SourceRemoved"/>: the chart
///   stays); its rings are restored and the active chart follows.</item>
///   <item>A replacement while one is staged is queued, not staged: the
///   staged one keeps loading (none of its requests is cancelled), and a
///   newer replacement takes the queued one's place. When the staged one
///   takes over, the queued one is staged behind it. A weather animation
///   stepping faster than its tiles load therefore shows only complete
///   steps, skipping the ones it outran, one after another at the speed
///   the tiles arrive. A facade should still apply back-pressure: step
///   only while <see cref="IsSwapPending"/> is false.</item>
///   <item><see cref="ReplaceSource"/> takes the drawn handle (the one
///   last reported by <see cref="IMapFrameSink.SourceSwapped"/>).
///   <see cref="RemoveChart"/> removes the whole chart and
///   <see cref="CancelReplacement"/> only its pending replacements; both
///   accept any handle of the chart (drawn, staged or queued). A queued
///   handle replaced by a newer one was never announced to JS
///   (<see cref="IMapFrameSink.SourceAdded"/> comes only at staging), so
///   it disappears without an event: the facade simply forgets it.</item>
/// </list>
/// A staged source does not count as a chart for
/// <see cref="TileBudget.RingsFor"/>: it has no rings.</para>
///
/// <para><b>Context loss.</b> While the context is lost the host stops
/// ticking and JS sends no replies (its textures are gone; URL templates
/// survive). On restore the host calls <see cref="SceneBuffers.MarkAllDirty"/>,
/// <see cref="Invalidate"/> (and <see cref="CameraExporter.Invalidate"/>)
/// and <see cref="MapCamera.ReportBounds"/>, then requests a frame: it
/// re-selects, re-requests, re-uploads and re-exports everything, and
/// replies from before the loss are stale. Tiles of data whose records or
/// file the engine still has are given back between the two
/// (<see cref="Restore"/>) and are not requested.</para>
/// </summary>
public sealed class MapFrame
{
    /// <summary>The fetch timeout JS applies to every tile request before
    /// it replies with status 0 (a contract value; the frame never waits on
    /// a fetch itself).</summary>
    public const double FetchTimeoutMs = 15_000;

    /// <summary>How long the camera is still before ring tiles go out: more
    /// than the pause between two wheel steps, so a zoom does not ask for
    /// the rings of every level it passes.</summary>
    public const double RingSettleMs = 250;

    /// <summary>Ring tiles in flight at a time per origin. Fewer than
    /// <see cref="FetchesPerOrigin"/>, so tiles that come into view find
    /// fetches free.</summary>
    public const int RingPortion = 12;

    /// <summary>The fetches JS has under way at a time per origin (a
    /// contract value); an origin's later requests queue there.</summary>
    public const int FetchesPerOrigin = 24;

    private readonly MapCamera _camera;
    private readonly TileCache _cache;
    private readonly TileRequestIds _ids = new();
    private readonly IMapFrameSink _sink;
    private readonly List<ChartTiles> _charts = [];
    // 404 marks, waits and the wake grid.
    private readonly TileRetryPolicy _retries;
    // Link state per origin (ChartTiles.Origin).
    private readonly OriginLinks _links;
    // The drawn / staged / queued chains and when a swap goes through.
    private readonly SwapCoordinator _swaps;
    private readonly HashSet<TileKey> _inFlight = [];
    // Those of _inFlight whose bytes are here and wait to be decoded.
    private readonly HashSet<TileKey> _arrived = [];
    private readonly List<TileKey> _retainKeys = [];
    private readonly List<int> _requests = [];
    private readonly List<int> _cancels = [];
    private readonly List<int> _frees = [];
    private readonly List<Candidate> _candidates = [];
    private readonly List<int> _originIds = [];
    // Created once: Select and RemoveWhere take delegates, and a lambda
    // per frame would allocate.
    private readonly Func<TileId, TileState> _stateOf;
    private readonly Predicate<TileKey> _cancelIfNotRetained;
    private readonly Predicate<TileKey> _cancelIfOfRemoved;
    private readonly Predicate<TileKey> _cancelIfNotArrived;
    private readonly Predicate<TileKey> _notRetained;
    private readonly Predicate<TileKey> _isForgottenOnRestore;
    // The chart _stateOf answers for during its Update; the source being
    // removed for _cancelIfOfRemoved.
    private int _stateSource;
    private int _removedSource;
    // The latest performance.now() seen (Tick and replies): monotonic.
    private double _nowMs;
    // The earliest wake of the waits (+inf with none), null when a wait, a
    // request in flight or a link changed since it was worked out.
    private double? _retryWakeMs;
    // No ring tile goes out before this: the camera's last move by a
    // gesture or animation plus RingSettleMs.
    private double _ringsFromMs;
    private bool _retainStale;
    // An origin came back, or requests were dropped: request what is
    // missing on the next tick.
    private bool _resumeRequests;
    // Between Invalidate and the next Tick.
    private bool _invalidated;
    private bool _inSink;

    /// <param name="budget">The texture budget the frame's cache keeps to.</param>
    /// <param name="gridPhaseMs">The wake grid's offset (see the class
    /// remarks on failures), 0 to <see cref="TileRetryPolicy.RefreshMaxMs"/>; null (the
    /// default) draws a random one. Tests pin it.</param>
    public MapFrame(MapCamera camera, TileBudget budget, IMapFrameSink sink, double? gridPhaseMs = null)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(sink);
        _camera = camera;
        _cache = new TileCache(budget);
        _retries = new TileRetryPolicy(_cache, gridPhaseMs);
        _links = new OriginLinks(_retries);
        _swaps = new SwapCoordinator(_charts, _cache, _retries, _links, _inFlight);
        _sink = sink;
        _stateOf = id => _retries.SelectionStateOf(new TileKey(_stateSource, id));
        _isForgottenOnRestore = key => ChartOf(key.Source) is not { Chart.Missing: MissingTile.Coarser };
        _cancelIfNotRetained = key =>
        {
            if (_cache.IsRetained(key)) return false;
            Cancel(key);
            return true;
        };
        _notRetained = key => !_cache.IsRetained(key);
        _cancelIfOfRemoved = key =>
        {
            if (key.Source != _removedSource) return false;
            Cancel(key);
            return true;
        };
        _cancelIfNotArrived = key =>
        {
            if (_arrived.Contains(key)) return false;
            Cancel(key);
            return true;
        };
    }

    /// <summary>The wake grid's offset on the <c>performance.now()</c>
    /// clock (see the class remarks on failures).</summary>
    internal double GridPhaseMs => _retries.GridPhaseMs;

    /// <summary>The link to the origin of <paramref name="source"/>'s URL
    /// template (a drawn or staged handle) is down: its tiles wait for a
    /// probe (see the class remarks on failures). False for an unknown
    /// handle. A facade may show it per layer.</summary>
    internal bool IsOffline(int source) => ChartOf(source) is { } chart && _links.IsOffline(chart.Origin);

    /// <summary><see cref="IsOffline"/> for a URL template no source need
    /// have.</summary>
    internal bool IsOriginOffline(string urlTemplate) => _links.IsOffline(_links.IdOf(urlTemplate));

    // The link state (tests read a demand).
    internal OriginLinks Links => _links;

    // Retry and refresh entries (fuzz liveness check).
    internal int WaitingTiles => _retries.Count;

    /// <summary>The charts in retain order (later charts' tiles more
    /// recently used).</summary>
    public IReadOnlyList<ChartTiles> Charts => _charts;

    /// <summary>Another number whenever <see cref="HasTrouble"/> may answer
    /// otherwise without a change of what is drawn.</summary>
    internal long TroubleVersion { get; private set; }

    /// <summary>Selections that changed (tests).</summary>
    internal long SelectCount { get; private set; }

    /// <summary>Retain passes run (tests).</summary>
    internal long RetainCount { get; private set; }

    /// <summary>What the tiles take, textures by whole pages.</summary>
    internal long TextureBytes => _cache.AllocatedBytes;

    /// <summary>Textures resident.</summary>
    internal int ResidentTiles => _cache.Count;

    /// <summary>Requests sent and not yet answered or cancelled.</summary>
    public int InFlightTiles => _inFlight.Count;

    /// <summary>True when the texture pages of retained tiles exceed the
    /// budget.</summary>
    internal bool IsOverBudget => _cache.IsOverBudget;

    /// <summary>
    /// When the frame next has work no event will announce, on the
    /// <c>performance.now()</c> clock: the earliest due retry (while
    /// offline: the next probe), the end of the settle time when rings are
    /// owed, or a swap deadline. Null when there is none;
    /// after a <see cref="Tick"/> it is null or later than that tick. The host keeps one timer for it
    /// and requests a frame when it fires (see the class remarks on waking).
    /// </summary>
    public double? NextWakeMs
    {
        get
        {
            // Restored but not yet ticked: the first Tick redoes everything,
            // and the host arms the timer after it.
            if (_invalidated) return null;
            double next = _retryWakeMs ??= RetryWakeMs();
            // An offline origin holding tiles that never failed.
            next = Math.Min(next, _links.HeldWakeMs());
            next = Math.Min(next, _swaps.NextDeadlineMs());
            // Rings held by a visible tile, or by a full portion, go out on
            // a reply instead.
            if (_ringsFromMs > _nowMs && AnyRingsOwed()) next = Math.Min(next, _ringsFromMs);
            return double.IsPositiveInfinity(next) ? null : next;
        }
    }

    private double RetryWakeMs()
    {
        double next = double.PositiveInfinity;
        foreach (var (key, retry) in _retries)
        {
            if (_inFlight.Contains(key)) continue;
            // A held ring tile's wait is served when the rings go out.
            if (ChartOf(key.Source) is { RingsOwed: true } chart && !chart.Selection.IsWanted(key.Tile)) continue;
            next = Math.Min(next, _links.WakeFor(retry.Origin, retry.DueMs));
        }
        return next;
    }

    /// <summary>
    /// The share of a chart's visible tiles that show all there is
    /// (<see cref="TileSelection.Shown"/>), 0 to 1 (1 when it shows nothing at
    /// this zoom); null for an unknown handle. What a swap compares, and what a
    /// rain radar layer may show as progress. Scans the visible set.
    /// </summary>
    public double? CoverageOf(int source) => ChartOf(source) is { } chart ? _swaps.Coverage(chart) : null;

    /// <summary>Whether a chart shows all there is in every tile of the view:
    /// what is below it can go without a gap. Not one that shows nothing at
    /// this zoom, nor before a <see cref="Tick"/> has selected for the camera as
    /// it is: the tiles of the view before a pan say nothing of the one after
    /// it. Scans the visible set.</summary>
    public bool CoversView(int source) =>
        ChartOf(source) is { } chart && chart.ComputedForVersion == _camera.Version && _swaps.CoversView(chart);

    /// <summary>Whether the chart behind <paramref name="source"/> (any of
    /// its handles) has a staged replacement that is stalled (see the class
    /// remarks). It can become true only at the deadline (a tick
    /// <see cref="NextWakeMs"/> guarantees) or on a reply or
    /// <see cref="OnNetworkOnline"/> (after which the host ticks), so
    /// polling it after each <see cref="Tick"/> is enough;
    /// reading it costs nothing.</summary>
    public bool IsSwapStalled(int source) => _swaps.IsStalled(source);

    /// <summary>A replacement source is loading behind a drawn one.</summary>
    internal bool IsSwapPending => _swaps.IsPending;

    /// <summary>Staged sources that took over or turned stalled
    /// (<see cref="IsSwapStalled"/>), ever. It changes only in a
    /// <see cref="Tick"/>; the host asks for one more frame when it did, so
    /// the layer that staged the source sees the outcome without waiting for
    /// another event.</summary>
    public long SwapOutcomes => _swaps.StallCount + _swapsDone;

    /// <summary>Adds a chart and registers its URL template with JS; it
    /// selects on the next <see cref="Tick"/>.</summary>
    /// <param name="source">A handle never used before (handles are not
    /// reused, so a reply can never be taken for another source's tile).</param>
    /// <param name="policy">When its replacements may take over:
    /// <see cref="SwapPolicy.Coverage"/> for charts,
    /// <see cref="SwapPolicy.Freshness"/> for rain radar frames.</param>
    /// <param name="kind">What its tiles are, and its replacements'.</param>
    /// <exception cref="ArgumentException">The handle is in use.</exception>
    public ChartTiles AddChart(int source, ChartTileSource chart, int rings, string urlTemplate,
        SwapPolicy policy = SwapPolicy.Coverage, TileSourceKind kind = TileSourceKind.Texture)
    {
        ThrowIfInSink();
        ArgumentNullException.ThrowIfNull(urlTemplate);
        if (ChartOf(source) is not null) throw new ArgumentException($"source {source} is already a chart", nameof(source));
        var tiles = new ChartTiles(source, chart, rings, urlTemplate, policy, kind) { Origin = _links.IdOf(urlTemplate) };
        _charts.Add(tiles);
        CallSink(SinkCall.SourceAdded, tiles);
        return tiles;
    }

    /// <summary>Removes a chart: frees its textures, cancels its requests,
    /// and tells JS the source is gone. During a swap either handle
    /// removes both (the replacement first). Returns false when there was
    /// no such chart.</summary>
    public bool RemoveChart(int source)
    {
        ThrowIfInSink();
        var drawn = _swaps.DrawnChartOf(source);
        if (drawn is null) return false;
        if (SwapCoordinator.DropPending(drawn) is { } staged) RemoveCore(staged);
        RemoveCore(drawn);
        return true;
    }

    /// <summary>Drops the chart's pending replacements, the staged one and
    /// any queued one, and keeps the drawn chart: frees and cancels what the
    /// staged one holds and reports <see cref="IMapFrameSink.SourceRemoved"/>
    /// for it (a queued one was never announced). <paramref name="source"/>
    /// is any handle of the chart. Returns false when it has none pending.</summary>
    public bool CancelReplacement(int source)
    {
        ThrowIfInSink();
        var drawn = _swaps.DrawnChartOf(source);
        if (drawn is null || !SwapCoordinator.HasPending(drawn)) return false;
        if (SwapCoordinator.DropPending(drawn) is { } staged) RemoveCore(staged);
        return true;
    }

    /// <summary>
    /// Changes a source's URLs: stages source <paramref name="next"/> with
    /// <paramref name="urlTemplate"/> and <paramref name="chart"/> behind
    /// <paramref name="current"/>, which keeps drawing until the swap (see
    /// the class remarks). While one is staged, the new source is queued
    /// behind it, replacing any older queued one. Returns the new chart.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="current"/> is not
    /// a drawn chart, or <paramref name="next"/> is in use.</exception>
    /// <param name="nowMs">JS's <c>performance.now()</c>: the swap deadline
    /// runs from it, not from the last frame, which on an idle map can be
    /// minutes old.</param>
    /// <param name="chart">The new source's metadata. Null (the same
    /// edition, new URLs) keeps the drawn chart's as it stands, downshifted
    /// cap included: a server that proved to stop at z15 is asked for z15
    /// again. Pass metadata when the edition's metadata changed.</param>
    public ChartTiles ReplaceSource(int current, int next, string urlTemplate, double nowMs, ChartTileSource? chart = null)
    {
        ThrowIfInSink();
        Advance(nowMs);
        ArgumentNullException.ThrowIfNull(urlTemplate);
        var old = ChartOf(current);
        if (old is null || old.IsStaged) throw new ArgumentException($"source {current} is not a drawn chart", nameof(current));
        if (_swaps.DrawnChartOf(next) is not null) throw new ArgumentException($"source {next} is already a chart", nameof(next));
        var tiles = new ChartTiles(next, chart ?? old.Chart, old.Rings, urlTemplate, old.Policy, old.Kind) { Origin = _links.IdOf(urlTemplate) };
        // While one is staged, it keeps loading and this waits behind it.
        if (!SwapCoordinator.Queue(old, tiles)) StageBehind(old, tiles);
        return tiles;
    }

    private void StageBehind(ChartTiles drawn, ChartTiles tiles)
    {
        SwapCoordinator.Stage(drawn, tiles, _nowMs);
        _charts.Insert(_charts.IndexOf(drawn) + 1, tiles);
        CallSink(SinkCall.SourceAdded, tiles);
    }

    // Removes a chart: frees its textures, cancels its requests, and tells
    // JS the source is gone unless a swap already did (SourceSwapped).
    private void RemoveCore(ChartTiles chart, bool reportRemoved = true)
    {
        int source = chart.Source;
        _charts.Remove(chart);
        SwapCoordinator.Unlink(chart);
        if (_cache.ActiveSource == source) _cache.ActiveSource = null;
        _frees.Clear();
        foreach (var key in _cache.RemoveSource(source)) Retire(key, _frees);
        _retryWakeMs = null;
        _cancels.Clear();
        _removedSource = source;
        _inFlight.RemoveWhere(_cancelIfOfRemoved);
        CallSink(SinkCall.Cancel, null);
        CallSink(SinkCall.Free, null);
        if (reportRemoved) CallSink(SinkCall.SourceRemoved, chart);
        // Only a source's tiles probe its origin: with none left, an offline
        // spell would never end, and whoever waits for it to (§8.4) would
        // wait for good.
        if (!HasSourceOf(chart.Origin)) _links.OnUnused(chart.Origin);
        _retainStale = true;
    }

    private bool HasSourceOf(int origin)
    {
        foreach (var chart in _charts)
            if (chart.Origin == origin) return true;
        return false;
    }

    /// <summary>The source <see cref="SetActiveChart"/> named last (tests).</summary>
    internal int? ActiveSource => _cache.ActiveSource;

    /// <summary>The top base chart, which gets the cache's active share;
    /// null for none. The host calls it whenever the chart order or the
    /// set of base charts changes.</summary>
    public void SetActiveChart(int? source)
    {
        ThrowIfInSink();
        if (_cache.ActiveSource == source) return;
        _cache.ActiveSource = source;
        _retainStale = true;
    }

    /// <summary>Whether the tile is on screen, or to lie under one that is, not
    /// only near it.</summary>
    public bool IsWanted(TileKey key) => ChartOf(key.Source) is { } chart && chart.Selection.IsWanted(key.Tile);

    /// <summary>A tile's residency: loaded, gapped, failed, or pending (not yet
    /// requested, or in flight).</summary>
    internal TileState StateOf(TileKey key) => _retries.StateOf(key);

    /// <summary>A tile that is not here is missing for another reason than that
    /// the server has none: it cannot be used, its last request failed, or the
    /// link to its origin is down. It may exist, and nobody knows what it
    /// shows.</summary>
    internal bool HasTrouble(TileKey key) =>
        _retries.HasTrouble(key) || (StateOf(key) == TileState.Pending && IsOffline(key.Source));

    /// <summary>The tile a request is for; false for a stale id.</summary>
    internal bool TryGetRequested(int id, out TileKey key) => _ids.TryGetKey(id, out key) && _inFlight.Contains(key);

    /// <summary>The id that names a loaded tile's texture in JS (the id of
    /// the request that loaded it); false for a tile that is not loaded.
    /// The host writes it into the tile's draw record on
    /// <see cref="IMapFrameSink.DrawChanged"/>, so a texture crosses the
    /// bridge as an int and never as a key. Allowed inside a sink callback.</summary>
    public bool TryGetTextureId(TileKey key, out int id)
    {
        id = 0;
        return _cache.Contains(key) && _ids.TryGetId(key, out id);
    }

    /// <summary>JS uploaded the texture of request <paramref name="id"/>.
    /// A stale id (cancelled, its source removed, from before a context
    /// loss) has its texture freed at once.</summary>
    /// <param name="page">The texture page the tile is a layer of.</param>
    /// <param name="pageLayers">Layers that page was allocated with.</param>
    /// <param name="nowMs">JS's <c>performance.now()</c> at the reply.</param>
    public void OnTileLoaded(int id, int widthPx, int heightPx, int page, int pageLayers, double nowMs)
    {
        // A stale texture is freed whatever its size.
        if (_ids.TryGetKey(id, out _))
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthPx);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightPx);
        }
        OnTileLoaded(id, (long)widthPx * heightPx * 4, page, pageLayers, nowMs, hasGaps: false);
    }

    /// <summary>The tile of request <paramref name="id"/>, of a
    /// <see cref="TileSourceKind.Bytes"/> source, is decoded and can be drawn
    /// from the next <see cref="Tick"/> on. A stale id is freed, as for a
    /// texture.</summary>
    /// <param name="bytes">The memory its records take, in every copy; 0 for
    /// one with nothing to draw.</param>
    /// <param name="nowMs">Frame time.</param>
    /// <param name="hasGaps">It is <see cref="TileState.Gapped"/>.</param>
    // Counted as a page of its own: JS numbers its pages from 1.
    public void OnTileLoaded(int id, long bytes, double nowMs, bool hasGaps = false) => OnTileLoaded(id, bytes, page: -id, pageLayers: 1, nowMs, hasGaps);

    private void OnTileLoaded(int id, long bytes, int page, int pageLayers, double nowMs, bool hasGaps)
    {
        ThrowIfInSink();
        Advance(nowMs);
        _frees.Clear();
        if (!_ids.TryGetKey(id, out var key) || !_inFlight.Remove(key))
        {
            if (!_ids.TryGetKey(id, out _)) _frees.Add(id);
            CallSink(SinkCall.Free, null);
            return;
        }
        _retryWakeMs = null;
        _arrived.Remove(key);
        // Decoded data says nothing about the link: its file did, when it came.
        if (ChartOf(key.Source) is { Kind: TileSourceKind.Texture } answered) LinkAnswered(answered.Origin, key);
        else _links.ForgetProbe(key, _nowMs);
        _retries.OnLoaded(key);
        foreach (var evicted in _cache.Add(key, bytes, page, pageLayers, hasGaps)) Retire(evicted, _frees);
        if (ChartOf(key.Source) is { } chart)
        {
            chart.OnTileLoaded(key.Tile);
            chart.MarkTileChanged(key.Tile);
            SwapCoordinator.MarkCheck(chart);
        }
        CallSink(SinkCall.Free, null);
    }

    /// <summary>The file of request <paramref name="id"/>, of a
    /// <see cref="TileSourceKind.Bytes"/> source, is here: its origin answers,
    /// and the tile stays in flight until
    /// <see cref="OnTileLoaded(int, long, double, bool)"/> or
    /// <see cref="OnTileFailed"/>. False for a stale id, whose bytes nobody
    /// wants.</summary>
    /// <param name="key">The tile it is of.</param>
    /// <param name="nowMs">JS's <c>performance.now()</c> at the reply.</param>
    public bool OnTileArrived(int id, out TileKey key, double nowMs)
    {
        ThrowIfInSink();
        Advance(nowMs);
        if (!_ids.TryGetKey(id, out key) || !_inFlight.Contains(key)) return false;
        if (_arrived.Add(key) && ChartOf(key.Source) is { } chart) LinkAnswered(chart.Origin, key);
        _retryWakeMs = null;
        return true;
    }

    /// <summary>Request <paramref name="id"/> failed with HTTP
    /// <paramref name="httpStatus"/> (0 for a network failure,
    /// <see cref="TileReply.Unusable"/> for a tile that is no use); see the
    /// class remarks for what each status does. Its id is retired. A tile
    /// the frame no longer retains is not marked: pruning would have
    /// forgotten the failure, and a mark that outlived the tile's return
    /// would blank it for good.</summary>
    /// <param name="nowMs">JS's <c>performance.now()</c> at the failure;
    /// the backoff runs from it.</param>
    public void OnTileFailed(int id, int httpStatus, double nowMs)
    {
        ThrowIfInSink();
        Advance(nowMs);
        if (!_ids.TryGetKey(id, out var key) || !_inFlight.Remove(key)) return;
        _retryWakeMs = null;
        TroubleVersion++;
        _ids.Release(key, out _);
        bool arrived = _arrived.Remove(key);
        // Every request in flight is retained: requests come only from the
        // current selections, and every retain cancels (retires) those
        // whose tile left. A reply for a tile that left is therefore stale.
        bool retained = _cache.IsRetained(key);
        Debug.Assert(retained, "an in-flight request outside the retained set");
        // Defence in depth for Release builds, where the assert is gone;
        // a probe answered here is lost, never left in flight.
        var chart = retained ? ChartOf(key.Source) : null;
        if (chart is null)
        {
            _links.ForgetProbe(key, _nowMs);
            return;
        }
        // For a file that came, the link was told then.
        if (!arrived) TellLink(chart.Origin, key, httpStatus);
        SwapCoordinator.MarkCheck(chart);
        if (httpStatus == TileReply.Unusable)
        {
            _retries.OnUnusable(key);
            chart.MarkTileChanged(key.Tile);
            return;
        }
        if (httpStatus != 404)
        {
            _retries.OnTransientFailure(key, chart.Origin, _nowMs);
            // What it was to lie under asks for the next one up.
            if (_retries.HasStalled(key) && chart.Selection.IsCoarser(key.Tile)) chart.MarkTileChanged(key.Tile);
            return;
        }
        bool visible = chart.Selection.IsWanted(key.Tile);
        _retries.OnNotFound(key, visible, chart.Policy == SwapPolicy.Freshness, chart.Origin, _nowMs);
        if (visible) chart.MarkTileChanged(key.Tile);
        chart.OnTileFailed(key.Tile, httpStatus, visible);
    }

    private void TellLink(int origin, TileKey key, int httpStatus)
    {
        if (httpStatus != 0) LinkAnswered(origin, key);
        else if (_links.OnZeroFailure(origin, key, _nowMs))
        {
            CancelQueued(origin);
            LinkChanged(origin);
        }
    }

    // A load or an HTTP answer from an origin: its link works.
    private void LinkAnswered(int origin, TileKey key)
    {
        if (_links.OnAnswer(origin, key)) LinkChanged(origin);
    }

    // An origin went offline or came back: its charts take a request pass
    // on the next tick. Offline, that holds their pending tiles for the
    // probe. Back online, it sends what was held and the due waits, and
    // lowers the retry bound to the waits not yet due (which the bound left
    // out while the origin was offline).
    private void LinkChanged(int origin)
    {
        TroubleVersion++;
        foreach (var chart in _charts)
            if (chart.Origin == origin) chart.RequestsStale = true;
        _resumeRequests = true;
        _swaps.MarkStagedChecks();
    }

    // The origin just went offline: cancels its requests that wait in JS's
    // queue. JS fetches in the order sent, so they are the latest ones (ids
    // grow with every request).
    private void CancelQueued(int origin)
    {
        _originIds.Clear();
        foreach (var key in _inFlight)
            if (!_arrived.Contains(key) && ChartOf(key.Source) is { } chart && chart.Origin == origin && _ids.TryGetId(key, out int id)) _originIds.Add(id);
        if (_originIds.Count <= FetchesPerOrigin) return;
        _originIds.Sort();
        _cancels.Clear();
        for (int i = FetchesPerOrigin; i < _originIds.Count; i++)
        {
            if (!_ids.TryGetKey(_originIds[i], out var key)) continue;
            _inFlight.Remove(key);
            Cancel(key);
            // The view did not just bring it, so it makes no demand.
            if (ChartOf(key.Source)!.Selection.IsWanted(key.Tile)) _links.NoteHeldInView(origin, key);
        }
        CallSink(SinkCall.Cancel, null);
    }

    /// <summary>The browser reports the network back (its <c>online</c>
    /// event), or the page is shown again: no origin is offline any more
    /// and every wait after a transient failure is due now (a refresh after
    /// a 404 keeps its time). The requests in flight are dropped for new
    /// ones, but for a tile of data whose file has arrived, whose decoding
    /// goes on: one into a link that died hangs until its timeout, and those
    /// would take the origin offline again. One that is only slow can't be
    /// told from it. The host requests a frame after it, as after a
    /// reply.</summary>
    /// <param name="nowMs">JS's <c>performance.now()</c> at the event.</param>
    public void OnNetworkOnline(double nowMs)
    {
        ThrowIfInSink();
        Advance(nowMs);
        _retryWakeMs = null;
        for (int origin = 0; origin < _links.Count; origin++)
            if (_links.OnNetworkOnline(origin)) LinkChanged(origin);
        _retries.PullTransientIn(_nowMs);
        if (_inFlight.Count == 0) return;
        _cancels.Clear();
        _inFlight.RemoveWhere(_cancelIfNotArrived);
        CallSink(SinkCall.Cancel, null);
        foreach (var chart in _charts) chart.RequestsStale = true;
        _resumeRequests = true;
    }

    /// <summary>The GPU context was restored and holds nothing: forget
    /// every texture, request, id and failure, and redo everything on the
    /// next <see cref="Tick"/>. A source with
    /// <see cref="MissingTile.Coarser"/> keeps its failures: which coarser tile
    /// is wanted follows from those, and one that is given back
    /// (<see cref="Restore"/>) would be dropped without them, and be gone
    /// offline.</summary>
    public void Invalidate()
    {
        ThrowIfInSink();
        _retryWakeMs = null;
        _cache.Clear();
        _ids.Clear();
        _inFlight.Clear();
        _arrived.Clear();
        // The link state survives: the context is the GPU's, not the network's.
        _links.LoseProbes(_nowMs);
        // The view's tiles come back pending, and the failures are
        // forgotten: an offline origin knows them all (the view's, and the
        // ones that failed, which come into view later as fresh-looking
        // tiles), so the restore and a pan onto them make no demand.
        foreach (var chart in _charts)
        {
            if (!_links.IsOffline(chart.Origin)) continue;
            foreach (var t in chart.Selection.Visible) _links.NoteHeldInView(chart.Origin, new TileKey(chart.Source, t.Id));
            foreach (var t in chart.Selection.Coarser) _links.NoteHeldInView(chart.Origin, new TileKey(chart.Source, t.Id));
        }
        foreach (var (key, retry) in _retries) _links.NoteHeldInView(retry.Origin, key);
        foreach (var key in _retries.NotFoundKeys)
            if (ChartOf(key.Source) is { } failedChart) _links.NoteHeldInView(failedChart.Origin, key);
        _retries.Forget(_isForgottenOnRestore);
        foreach (var chart in _charts) chart.Invalidate();
        _retainStale = true;
        _invalidated = true;
    }

    /// <summary>
    /// Takes back a tile of a <see cref="TileSourceKind.Bytes"/> source that
    /// outlived the lost context, between <see cref="Invalidate"/> and the next
    /// <see cref="Tick"/>: it is loaded, or in flight with its file here, under
    /// a new id and without a request, so it shows also while its origin is
    /// offline. It counts towards the budget and is evicted like any other.
    /// </summary>
    /// <param name="bytes">The memory its records take, in every copy; they
    /// must be uploaded with the next frame. Null for a tile not decoded
    /// yet.</param>
    /// <param name="hasGaps">It is <see cref="TileState.Gapped"/>.</param>
    /// <returns>False when the frame does not want it: its source is gone, or
    /// there is no room for it.</returns>
    /// <exception cref="InvalidOperationException">Not after a restore: what
    /// was uploaded before a loss is no longer there.</exception>
    public bool Restore(TileKey key, long? bytes, out int id, bool hasGaps = false)
    {
        ThrowIfInSink();
        if (!_invalidated) throw new InvalidOperationException("tiles are taken back only after a context restore, before the next tick");
        id = 0;
        if (ChartOf(key.Source) is not { Kind: TileSourceKind.Bytes } chart) return false;
        id = _ids.Acquire(key, out _);
        _retryWakeMs = null;
        _retries.OnLoaded(key);
        _links.ForgetHeld(chart.Origin, key);
        SwapCoordinator.MarkCheck(chart);
        if (bytes is not { } records)
        {
            _inFlight.Add(key);
            _arrived.Add(key);
            return true;
        }
        _frees.Clear();
        foreach (var evicted in _cache.Add(key, records, page: -id, pageLayers: 1, hasGaps)) Retire(evicted, _frees);
        CallSink(SinkCall.Free, null);
        return _cache.Contains(key);
    }

    /// <summary>Runs the frame's tile work, as the class remarks describe:
    /// selections (<see cref="IMapFrameSink.DrawChanged"/>), the swap
    /// checks, then retain with its frees and cancels, then requests
    /// (including retries and probes that came due).</summary>
    /// <param name="nowMs">Frame time on the <c>performance.now()</c>
    /// clock, the one the gestures tick on; it times retries.</param>
    /// <param name="cameraBusy">A gesture or an animated move runs: ring
    /// tiles wait until it is over (see the class remarks on the order of
    /// requests). Following the boat and turning are not one.</param>
    public void Tick(double nowMs, bool cameraBusy = false)
    {
        ThrowIfInSink();
        Advance(nowMs);
        if (cameraBusy) _ringsFromMs = _nowMs + RingSettleMs;
        _invalidated = false;
        bool selected = false;
        foreach (var chart in _charts)
        {
            _stateSource = chart.Source;
            if (!chart.Update(_camera, _stateOf)) continue;
            SelectCount++;
            selected = true;
            chart.RequestsStale = true;
            if (!chart.IsStaged) CallSink(SinkCall.DrawChanged, chart);
            else chart.SwapCheck = true;
        }
        if (_swaps.CheckStaged(_nowMs)) CompleteSwaps();
        if (selected || _retainStale) Retain();
        // An offline origin whose probe is due: its charts' next pass sends
        // their nearest pending tile.
        bool probing = _links.ArmDueProbes(_nowMs);
        if (probing)
        {
            foreach (var chart in _charts)
                if (_links.IsArmed(chart.Origin)) chart.RequestsStale = true;
            selected = true;
        }
        if (_retries.MayBeDue(_nowMs) && MarkChartsWithDueRetries()) selected = true;
        if (selected || _resumeRequests || MoreRingsMayGo()) Request();
        _resumeRequests = false;
        // An origin still armed had nothing pending.
        if (probing) _links.DisarmUnserved(_nowMs);
    }

    private void Advance(double nowMs)
    {
        if (double.IsFinite(nowMs)) _nowMs = Math.Max(_nowMs, nowMs);
    }

    // Marks for a request pass only the charts with a retry now due (the
    // policy moves its bound to the earliest one still waiting). The pass
    // holds the waits of an offline origin.
    private bool MarkChartsWithDueRetries()
    {
        bool any = false;
        foreach (var key in _retries.TakeDue(_nowMs, _inFlight))
        {
            if (ChartOf(key.Source) is not { } chart) continue;
            chart.RequestsStale = true;
            any = true;
        }
        return any;
    }

    // Swaps completed, ever (SwapOutcomes).
    private long _swapsDone;

    // The swaps the coordinator found ready, each in one frame: the swap,
    // the old source's cancels and frees, the new one's draw list, and
    // the queued step staged next.
    private void CompleteSwaps()
    {
        foreach (var chart in _swaps.Ready)
        {
            var old = chart.Replaces!;
            bool wasActive = _cache.ActiveSource == old.Source;
            var queued = SwapCoordinator.Promote(chart);
            _swapsDone++;
            CallSink(SinkCall.SourceSwapped, chart, old);
            RemoveCore(old, reportRemoved: false);
            if (wasActive) _cache.ActiveSource = chart.Source;
            CallSink(SinkCall.DrawChanged, chart);
            if (queued is not null) StageBehind(chart, queued);
        }
        _swaps.ClearReady();
    }

    private void Retain()
    {
        _retainKeys.Clear();
        foreach (var chart in _charts) chart.Selection.AppendRetainKeys(chart.Source, _retainKeys);
        _frees.Clear();
        foreach (var evicted in _cache.Retain(CollectionsMarshal.AsSpan(_retainKeys))) Retire(evicted, _frees);
        RetainCount++;
        _retainStale = false;
        _retryWakeMs = null;
        _retries.ForgetUnretained();
        _links.ForgetUnretained(_notRetained);
        _cancels.Clear();
        if (_inFlight.Count > 0) _inFlight.RemoveWhere(_cancelIfNotRetained);
        CallSink(SinkCall.Cancel, null);
        CallSink(SinkCall.Free, null);
    }

    private bool AnyRingsOwed()
    {
        foreach (var chart in _charts)
            if (chart.RingsOwed) return true;
        return false;
    }

    // A chart owes rings, they may go, and its origin has room for some.
    private bool MoreRingsMayGo()
    {
        if (!AnyRingsOwed() || !RingsMayGo()) return false;
        foreach (var chart in _charts)
            if (chart.RingsOwed && RingRoom(chart.Origin) > 0) return true;
        return false;
    }

    // How many more ring tiles an origin may have in flight now.
    private int RingRoom(int origin)
    {
        int room = RingPortion;
        foreach (var key in _inFlight)
            if (ChartOf(key.Source) is { } chart && chart.Origin == origin && !chart.Selection.IsWanted(key.Tile)) room--;
        return Math.Max(room, 0);
    }

    // The one rule for sending ring tiles (see the class remarks on the
    // order of requests).
    private bool RingsMayGo()
    {
        if (_nowMs < _ringsFromMs) return false;
        foreach (var key in _inFlight)
        {
            if (_retries.TryGet(key, out _)) continue;
            if (ChartOf(key.Source) is { } chart && !_links.IsOffline(chart.Origin) && chart.Selection.IsWanted(key.Tile)) return false;
        }
        return true;
    }

    // Requests the pending visible tiles of every chart whose selection
    // changed, with the coarser ones they need, then, once they may go,
    // ring tiles of the charts that owe them, as far as their origin has room;
    // each chart's nearest the centre first. An offline origin's tiles hold;
    // each armed one sends its one probe, chosen across all its charts.
    private void Request()
    {
        _retryWakeMs = null;
        _requests.Clear();
        _links.BeginPass();
        foreach (var chart in _charts)
        {
            if (!chart.RequestsStale) continue;
            chart.RequestsStale = false;
            chart.RingsOwed = !chart.Selection.Ring.IsEmpty;
            AppendRequests(chart, chart.Selection.Visible, visible: true);
            AppendRequests(chart, chart.Selection.Coarser, visible: true);
        }
        bool ringsMayGo = AnyRingsOwed() && RingsMayGo();
        foreach (var chart in _charts)
        {
            if (!chart.RingsOwed) continue;
            int room = int.MaxValue;
            if (!_links.IsOffline(chart.Origin) && (!ringsMayGo || (room = RingRoom(chart.Origin)) == 0)) continue;
            chart.RingsOwed = !AppendRequests(chart, chart.Selection.Ring, visible: false, room);
        }
        for (int origin = 0; origin < _links.Count; origin++)
            if (_links.EndPass(origin, _nowMs, out var probe)) AddRequest(probe);
        CallSink(SinkCall.Request, null);
    }

    // Requests the pending ones of `tiles`, at most `room`; false when some
    // are left for a later pass.
    private bool AppendRequests(ChartTiles chart, ReadOnlySpan<PlacedTile> tiles, bool visible, int room = int.MaxValue)
    {
        if (chart.Selection.TileZoom is not { } z) return true;
        double dim = 1 << z;
        double cx = _camera.Center.X * dim, cy = _camera.Center.Y * dim;
        int source = chart.Source;
        bool offline = _links.IsOffline(chart.Origin);
        _candidates.Clear();
        foreach (var t in tiles)
        {
            var key = new TileKey(source, t.Id);
            if (_cache.Contains(key) || _inFlight.Contains(key)) continue;
            bool hasRetry = _retries.TryGet(key, out var retry);
            bool failed = _retries.TryGetNotFound(key, out bool failedVisible);
            if (failed)
            {
                // A Freshness tile with a refresh entry asks again when it
                // comes due, in the view or in the ring (a refresh never
                // served would leave NextWakeMs in the past); it stays
                // Failed (draws nothing) until the answer. Otherwise a ring
                // prefetch's 404 is retried once the tile is on screen,
                // and a visible tile's 404 stands.
                bool refresh = failedVisible && chart.Policy == SwapPolicy.Freshness && hasRetry;
                if (!refresh)
                {
                    if (!visible || failedVisible) continue;
                    _retries.ForgetNotFound(key);
                }
            }
            // A wait not yet due (an offline origin's waits all go to its
            // probe).
            if (!offline && hasRetry && retry.DueMs > _nowMs)
            {
                _retries.NoteWaiting(retry.DueMs);
                continue;
            }
            // In tiles of the tile zoom, of which a coarser one spans several.
            double span = dim / t.Id.Dimension;
            double dx = (t.UnwrappedX + 0.5) * span - cx, dy = (t.Id.Y + 0.5) * span - cy;
            _candidates.Add(new Candidate(dx * dx + dy * dy, t.Id, Fresh: !hasRetry && !failed));
        }
        if (offline)
        {
            // Held for the probe (see the class remarks on link down).
            foreach (var c in _candidates) _links.Hold(chart.Origin, new TileKey(source, c.Tile), c.Distance2, dim, c.Fresh, visible);
            return true;
        }
        _candidates.Sort(NearestFirst);
        foreach (var c in _candidates)
        {
            var key = new TileKey(source, c.Tile);
            // A tile shown in two world copies is one request.
            if (_inFlight.Contains(key)) continue;
            if (room-- == 0) return false;
            AddRequest(key);
        }
        return true;
    }

    private void AddRequest(TileKey key)
    {
        _inFlight.Add(key);
        int id = _ids.Acquire(key, out _);
        // One record, in TileRequest's order.
        _requests.Add(id);
        _requests.Add(key.Source);
        _requests.Add(key.Tile.Z);
        _requests.Add(key.Tile.X);
        _requests.Add(key.Tile.Y);
    }

    // Cancels an in-flight request (a lost probe among them: the next one
    // at the next 30 s point).
    private void Cancel(TileKey key)
    {
        _arrived.Remove(key);
        _links.ForgetProbe(key, _nowMs);
        Retire(key, _cancels);
    }

    // Retires a key's id into `ids` (to free or cancel).
    private void Retire(TileKey key, List<int> ids)
    {
        if (_ids.Release(key, out int id)) ids.Add(id);
    }

    private enum SinkCall { SourceAdded, SourceRemoved, SourceSwapped, Request, Cancel, Free, DrawChanged }

    // Every sink call goes through here, so a callback that calls back
    // into the frame is caught (ThrowIfInSink) and empty lists are not sent.
    private void CallSink(SinkCall call, ChartTiles? chart, ChartTiles? old = null)
    {
        switch (call)
        {
            case SinkCall.Request when _requests.Count == 0:
            case SinkCall.Cancel when _cancels.Count == 0:
            case SinkCall.Free when _frees.Count == 0:
                return;
        }
        _inSink = true;
        try
        {
            switch (call)
            {
                case SinkCall.SourceAdded: _sink.SourceAdded(chart!.Source, chart.UrlTemplate, chart.Kind); break;
                case SinkCall.SourceRemoved: _sink.SourceRemoved(chart!.Source); break;
                case SinkCall.SourceSwapped: _sink.SourceSwapped(old!.Source, chart!.Source); break;
                case SinkCall.Request: _sink.RequestTiles(CollectionsMarshal.AsSpan(_requests)); break;
                case SinkCall.Cancel: _sink.CancelTiles(CollectionsMarshal.AsSpan(_cancels)); break;
                case SinkCall.Free: _sink.FreeTiles(CollectionsMarshal.AsSpan(_frees)); break;
                case SinkCall.DrawChanged: _sink.DrawChanged(chart!); break;
            }
        }
        finally
        {
            _inSink = false;
        }
    }

    private void ThrowIfInSink()
    {
        if (_inSink) throw new InvalidOperationException("an IMapFrameSink callback must not call back into the MapFrame; JS replies are asynchronous");
    }

    private ChartTiles? ChartOf(int source)
    {
        foreach (var chart in _charts)
            if (chart.Source == source) return chart;
        return null;
    }

    // Fresh: no retry entry and no 404, so never asked in this retained
    // stretch (what makes a held tile a demand).
    private readonly record struct Candidate(double Distance2, TileId Tile, bool Fresh);

    // Nearest first; ties by row then column, so the order is stable.
    private static readonly Comparison<Candidate> NearestFirst = static (a, b) =>
        a.Distance2 != b.Distance2 ? a.Distance2.CompareTo(b.Distance2)
        : a.Tile.Y != b.Tile.Y ? a.Tile.Y.CompareTo(b.Tile.Y)
        : a.Tile.X.CompareTo(b.Tile.X);
}

using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// Owns the radar overlay's session state (the device list with live
/// status and range, the per-radar capabilities cache, which overlays
/// are currently being painted, which ones the user ticked or unticked, the
/// last range pushed to the chart, the spoke-stream state the
/// chart reports) and the orchestration that ties them together. The
/// page is a thin wiring layer that injects this manager, starts it and
/// forwards UI callbacks into it.
/// <para><b>Where live state comes from.</b> The Signal K stream
/// (<see cref="RadarStateStore"/>, fed by <c>radars.*.controls.power|range|antenna*</c>)
/// is primary: a Transmit pressed on another display reaches the
/// auto-toggle as it happens. <c>GET /radars</c> (with
/// each radar's <c>/state</c>) seeds the list. Status, range and antenna offset each
/// carry the instant they were known (a REST value: when its read
/// started; a stream value: its Signal K timestamp), and the newest
/// wins. A value nothing confirmed for <see cref="StreamLiveWindow"/>
/// stops counting unless the stream covers that radar.</para>
/// <para><b>Polling only as fallback.</b> mayara publishes a control
/// only when its value changes (<c>Control::set</c> broadcasts only a
/// changed value; its stream sends <c>instant</c> and <c>ideal</c>
/// subscriptions on change and repeats only <c>fixed</c> ones), and the
/// plugin relays it with an <c>instant</c> subscription, so a steady
/// radar is silent on the stream and silence proves nothing. Neither
/// signalk-server policy adds a heartbeat (<c>fixed</c> only buffers
/// changes). What does prove the stream follows a radar is the server's
/// replay of its cached values on every subscribe: a radar the replay
/// (or any later value) named on the current connection is covered,
/// and every change of it reaches the subscription. The poll loop
/// started by <see cref="Start"/> reads <c>/state</c> only for listed
/// radars the stream does not cover (a plugin without the relay, a
/// dropped connection until its replay arrives) or whose status or
/// range nothing has supplied yet. With every radar followed it only
/// retries overlay starts and range pushes an earlier pass left
/// undone.</para>
/// <para><b>Ordering.</b> Every pass that changes overlays or the list
/// (list applied, stream change, poll result, user toggle, token change)
/// runs under one gate, so an untick can't interleave with an enable
/// that is awaiting the chart. HTTP never runs under the gate: list,
/// <c>/state</c> and capability reads happen before a pass takes it.
/// List reads carry a sequence number; an older list never replaces a
/// newer one.</para>
/// <para><b>Lifecycle.</b> Singleton: session-only state (the user's
/// ticks, range cache) is cleared on reload by design; nothing here
/// belongs in IAppSettings. The collections behind the public views are
/// replaced on every mutation (Blazor parameter change detection is
/// reference equality).</para>
/// </summary>
public sealed class RadarOverlayManager
{
    /// <summary>REST poll period for radars the stream doesn't cover
    /// (or whose status or range is unknown); also the retry pace of
    /// overlay starts that failed.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    /// <summary>How long a status or range counts as current with nothing
    /// confirming it, for a radar the stream doesn't cover: an older
    /// stream value no longer fills what a REST read left unknown, and an
    /// older held value no longer stands in for a failed read.</summary>
    public static readonly TimeSpan StreamLiveWindow = TimeSpan.FromSeconds(30);

    /// <summary>While polling, the whole list is re-read when it is older
    /// than this (a radar may have appeared); otherwise only each radar's
    /// <c>/state</c>. Also the pace of list re-reads while a list that
    /// named radars earlier in the session is empty.</summary>
    public static readonly TimeSpan ListMaxAge = TimeSpan.FromSeconds(60);

    /// <summary>Minimum spacing of capability fetches for one radar whose
    /// last fetch failed or came back provisional.</summary>
    public static readonly TimeSpan CapabilitiesRetrySpacing = TimeSpan.FromSeconds(5);

    /// <summary>Delay before re-reading the list after the stream named a
    /// radar the list doesn't have; coalesces a burst of its values.</summary>
    public static readonly TimeSpan DiscoveryDelay = TimeSpan.FromSeconds(2);

    /// <summary>When the list is read a second time after a power write: a
    /// radar changing between standby and transmit passes through
    /// "warming" for about a second.</summary>
    public static readonly TimeSpan PowerSettleDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>A radar missing from a list is dropped only when a list
    /// read at least this long after the first miss still lacks it: a
    /// provider restart answers with an empty list for a few seconds.</summary>
    public static readonly TimeSpan PruneAfter = TimeSpan.FromSeconds(10);

    // The overlay's opacity. 0.50 keeps the chart underneath
    // readable (depth contours, soundings, labels) while strong radar
    // returns still draw the eye.
    private const double OverlayOpacity = 0.50;

    private readonly IRadarApi _radarApi;
    private readonly IRadarOverlayHost _host;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly IMapDisplaySettings _settings;
    private readonly RadarStateStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ITokenStore _tokens;
    // The server all radars held here are of.
    private string _server;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _listSeq;
    private int _appliedListSeq;
    private DateTime? _listFailedAt;
    private DateTime? _lastListUtc;
    private DateTime? _lastListFetchStart;
    private bool _radarsSeen;

    private List<RadarInfo> _radars = [];
    // When each published radar's live fields were known.
    private readonly Dictionary<string, FieldTimes> _fieldTimes = new(StringComparer.Ordinal);
    // The store entry each radar last merged, so a stream pass merges
    // only the entries that changed since.
    private readonly Dictionary<string, RadarLiveEntry> _mergedEntries = new(StringComparer.Ordinal);
    // The stream's losses when the last /state read that answered was started.
    // Until there is one since the last loss, the antenna offset may be missing or
    // old with nothing to tell so.
    private readonly Dictionary<string, int> _stateRead = new(StringComparer.Ordinal);
    // First list read that lacked a still-published radar.
    private readonly Dictionary<string, DateTime> _missingSince = new(StringComparer.Ordinal);
    private Dictionary<string, RadarCapabilities?> _capabilities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _capsFailedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<RadarCapabilities?>> _capsFetches = new(StringComparer.Ordinal);
    private HashSet<string> _enabled = new(StringComparer.Ordinal);
    // Overlays the helm ticked (true) or unticked (false) in this session.
    private readonly Dictionary<string, bool> _userChoice = new(StringComparer.Ordinal);
    // What the chart was last given for each open overlay.
    private readonly Dictionary<string, int> _lastRange = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RadarAntennaOffset> _lastOffset = new(StringComparer.Ordinal);
    private Dictionary<string, RadarStreamState> _streamStates = new(StringComparer.Ordinal);
    // Radars whose failed overlay start already toasted in the current
    // failure episode.
    private readonly HashSet<string> _failureToasted = new(StringComparer.Ordinal);
    private string? _startingId;

    private string? _serverVersion;
    private bool _unsupportedServer;
    private bool _unsupportedToastShown;
    private DateTime? _noHeadingToastAt;
    // Since when each overlay in NoHeading has been in it.
    private readonly Dictionary<string, DateTime> _noHeadingSince = new(StringComparer.Ordinal);

    private CancellationTokenSource? _loopCts;
    private bool _discoveryPending;
    private bool _livePassPending;

    public IReadOnlyList<RadarInfo> Radars => _radars;
    public IReadOnlyDictionary<string, RadarCapabilities?> Capabilities => _capabilities;
    public IReadOnlySet<string> EnabledRadarIds => _enabled;

    /// <summary>Last spoke-stream state the chart reported per radar
    /// (<see cref="RadarStreamState"/>), only for overlays that are open
    /// or opening. Empty for overlays that haven't reported; cleared when
    /// an overlay stops. A reconnect that follows a stale or closed
    /// stream keeps that state until spokes flow again: the attempt has
    /// brought no data yet.</summary>
    public IReadOnlyDictionary<string, RadarStreamState> SpokeStreamStates => _streamStates;

    /// <summary>Radar API version from the last radar list; null when
    /// the server reported none.</summary>
    public string? ServerVersion => _serverVersion;

    /// <summary>True when the last radar list listed radars but reported
    /// a Radar API older than <see cref="RadarApiVersion.Minimum"/> (or
    /// none). Overlays are never started then; status and controls still
    /// work.</summary>
    public bool IsServerUnsupported => _unsupportedServer;

    /// <summary>Raised after any change to the public views, outside the
    /// gate. The page re-renders on it.</summary>
    public event Action? OnChanged;

    /// <summary>Optional sink for user-facing error messages (toasts).
    /// Null in tests that assert on the captured fake-host calls
    /// instead.</summary>
    public Action<string>? OnError { get; set; }

    /// <summary>Optional sink for user-facing warnings (toasts): the
    /// overlay is open but can't paint for a reason on the boat's side
    /// (no true heading).</summary>
    public Action<string>? OnWarning { get; set; }

    /// <summary>Shortest spacing of two <see cref="NoHeadingMessage"/>
    /// toasts: a heading lost mid-passage is announced, a flickering
    /// compass doesn't toast on every dropout (the NO HDG chip shows
    /// each one).</summary>
    public static readonly TimeSpan NoHeadingToastSpacing = TimeSpan.FromMinutes(10);

    /// <summary>How long an overlay is without a heading before it is
    /// announced. After a resume the true heading is missing until the
    /// compass sent its second value, and the spokes may be there
    /// before.</summary>
    public static readonly TimeSpan NoHeadingToastDelay = TimeSpan.FromSeconds(5);

    /// <summary>Toast text when an overlay stays in
    /// <see cref="RadarStreamState.NoHeading"/> for
    /// <see cref="NoHeadingToastDelay"/>, at most every
    /// <see cref="NoHeadingToastSpacing"/>.</summary>
    public const string NoHeadingMessage =
        "Radar overlay needs a true heading (navigation.headingTrue, or headingMagnetic + magneticVariation)";

    public RadarOverlayManager(IRadarApi radarApi, IRadarOverlayHost host,
                               ISignalKBaseUrl baseUrl, IMapDisplaySettings settings,
                               RadarStateStore store, TimeProvider time,
                               ILogger<RadarOverlayManager> logger,
                               ITokenStore tokens)
    {
        _radarApi = radarApi;
        _host = host;
        _baseUrl = baseUrl;
        _settings = settings;
        _store = store;
        _time = time;
        _logger = logger;
        _tokens = tokens;
        _server = baseUrl.BaseUrl;
        // For the manager's lifetime: the address changes on the Settings
        // page, where no map follows the radars.
        _baseUrl.OnBaseUrlChanged += HandleServerChanged;
    }

    // --- public entry points -------------------------------------------

    /// <summary>Starts following live radar state for the page's
    /// lifetime: the REST poll fallback loop, the stream store's change
    /// event, the host's spoke-stream reports and session-token changes.
    /// Stops when <paramref name="pageCt"/> is cancelled. Calling it again
    /// replaces the previous run; a call with an already-cancelled token
    /// (a page that went away before its setup finished) changes
    /// nothing.</summary>
    public void Start(CancellationToken pageCt)
    {
        if (pageCt.IsCancellationRequested) return;
        StopFollowing();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(pageCt);
        _loopCts = cts;
        _store.OnChanged += HandleStoreChanged;
        _host.SpokeStreamStateChanged += HandleSpokeStreamState;
        _tokens.OnTokenChanged += HandleTokenChanged;
        // Page teardown: stop listening. The source is not disposed from
        // inside its own cancellation callback; it holds nothing once
        // cancelled.
        cts.Token.Register(() =>
        {
            if (!ReferenceEquals(_loopCts, cts)) return;
            _loopCts = null;
            Unsubscribe();
        });
        _ = PollLoopAsync(cts.Token);
    }

    /// <summary>Re-reads the radar list (with each radar's
    /// <c>/state</c>) and applies it. A failed read keeps the radars and
    /// overlays; their status and range read as unknown once nothing has
    /// confirmed them for <see cref="StreamLiveWindow"/>.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        int seq = ++_listSeq;
        var fetchStart = UtcNow();
        int losses = _store.Losses;
        var list = await _radarApi.GetAllAsync(ct);
        await ApplyListAsync(list, seq, fetchStart, losses, ct);
    }

    /// <summary>Switches a radar's power and reads the list at once and
    /// again after <see cref="PowerSettleDelay"/>, so the views follow the
    /// write even where the stream doesn't carry radar state. Only
    /// <see cref="RadarPower.Standby"/> and <see cref="RadarPower.Transmit"/>
    /// can be set. A refused write reads nothing.</summary>
    public async Task<ApiResult> SetPowerAsync(string radarId, RadarPower power)
    {
        var ct = _loopCts?.Token ?? CancellationToken.None;
        var result = await _radarApi.SetControlAsync(radarId, "power", ControlValue.ForPower(power));
        if (!result.Success) return result;
        await ReadAfterWriteAsync(TimeSpan.Zero, ct);
        _ = ReadAfterWriteAsync(PowerSettleDelay, ct);
        return result;
    }

    /// <summary>Sets a radar's range and reads the list once: a range
    /// applies immediately. Nothing is sent for a range of 0 or less. A
    /// refused write reads nothing.</summary>
    public async Task<ApiResult> SetRangeAsync(string radarId, int meters)
    {
        if (meters <= 0) return ApiResult.Ok;
        var ct = _loopCts?.Token ?? CancellationToken.None;
        var result = await _radarApi.SetControlAsync(radarId, "range", ControlValue.ForRange(meters));
        if (result.Success) await ReadAfterWriteAsync(TimeSpan.Zero, ct);
        return result;
    }

    // A failed read doesn't make the write a failed one. Ends with the page
    // that wrote.
    private Task ReadAfterWriteAsync(TimeSpan delay, CancellationToken ct) =>
        RunPassAsync("list read after a control write", ct, async () =>
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, _time, ct);
            await RefreshAsync(ct);
        });

    /// <summary>Applies a radar list read elsewhere (null = the read
    /// failed). Folds capability prefetch, auto-toggle and range push
    /// into one pass so every path that learns the list behaves the
    /// same (tests).</summary>
    internal Task OnRadarListUpdatedAsync(RadarList? list, CancellationToken ct = default) =>
        ApplyListAsync(list, ++_listSeq, UtcNow(), _store.Losses, ct);

    /// <summary>User-clicked the layer checkbox. Remembers the
    /// choice so later auto-toggle passes respect it, then delegates to
    /// the same Enable / Disable internals the auto pass uses so all paths
    /// take exactly one code route into the host.</summary>
    public async Task OnUserToggleAsync(RadarInfo radar, bool enabled, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radar.Id)) return;
        // The choice changes before waiting for the gate so an enable that
        // is awaiting the chart sees the untick as soon as it resumes.
        RememberChoice(radar.Id, enabled);
        if (enabled) await PrefetchCapabilitiesAsync([radar.Id], joinRunning: true, ct);
        await _gate.WaitAsync(ct);
        try
        {
            if (enabled) await EnableAsync(radar, userInitiated: true, ct);
            else await DisableAsync(radar.Id, ct);
        }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    /// <summary>Whether the user turned this overlay off in this
    /// session.</summary>
    internal bool IsUserDisabled(string radarId) =>
        _userChoice.TryGetValue(radarId, out bool shown) && !shown;

    private bool IsUserEnabled(string radarId) => _userChoice.GetValueOrDefault(radarId);

    /// <summary>Map.razor calls this once a new engine host is attached
    /// (page remount on nav back). The overlays the manager still believes
    /// are running went with the old page's map. Forget what was sent
    /// (enabled set, range cache, stream states) so the next pass
    /// re-issues <c>StartOverlayAsync</c> against the new host.
    /// The user's ticks and the capabilities cache survive: the first are
    /// session-level UI choices; the second is spec-stable per radar.
    /// <para>Does NOT call <c>StopOverlayAsync</c> on the forgotten ids:
    /// the old host is gone, and calling stop on the new one would target
    /// overlays that aren't open there.</para></summary>
    public void OnHostModuleReplaced()
    {
        _enabled = new HashSet<string>(StringComparer.Ordinal);
        _lastRange.Clear();
        _lastOffset.Clear();
        _noHeadingSince.Clear();
        _streamStates = new Dictionary<string, RadarStreamState>(StringComparer.Ordinal);
    }

    // --- list / live-state application (gate held inside) --------------

    private async Task ApplyListAsync(RadarList? list, int seq, DateTime fetchStart, int losses, CancellationToken ct)
    {
        var before = TakeView();
        if (list is not null) await PrefetchCapabilitiesAsync(list.Radars.Select(r => r.Id), joinRunning: false, ct);
        await _gate.WaitAsync(ct);
        try
        {
            var now = UtcNow();
            if (list is null)
            {
                // Flaky read: keep every radar and overlay; the poll loop
                // retries the list. A failure doesn't count as applied,
                // so a slower good read started before it still lands.
                if (seq > _appliedListSeq)
                {
                    _listFailedAt = now;
                    // The poll reads nothing but the list until one is good,
                    // so what goes out of date does it here. Overlays stay:
                    // an unknown status closes none.
                    _radars = _radars.ConvertAll(r => MergeLive(r, r, new RestRead(null, fetchStart), now));
                }
            }
            else if (seq >= _appliedListSeq)   // else a newer read already landed
            {
                _appliedListSeq = seq;
                _listFailedAt = null;
                _lastListUtc = now;
                _lastListFetchStart = fetchStart;

                await ApplyVersionAsync(list, ct);
                _radars = MergeList(list, fetchStart, losses, now);
                if (_radars.Count > 0) _radarsSeen = true;
                await PruneMissingAsync(ct);
                await ApplyAutoToggleAsync(ct);
                await PushUpdatesAsync(ct);
            }
        }
        finally { _gate.Release(); }
        RaiseChangedSince(before);
    }

    // The list read's radars with their live fields merged against
    // what is held and what the stream says, sorted by id so the layers
    // panel renders the radars in a stable order (servers return the dict
    // / array in no fixed order, and reordering the rows under the helm's
    // finger as they tap is bad UX). A duplicate id keeps its first entry.
    // A published radar the list lacks stays until a read started at
    // least PruneAfter after the read that first missed it still lacks
    // it: the grace is measured between reads, so a pass held up by a
    // capability fetch doesn't shorten it.
    private List<RadarInfo> MergeList(RadarList list, DateTime fetchStart, int losses, DateTime now)
    {
        var held = new Dictionary<string, RadarInfo>(StringComparer.Ordinal);
        foreach (var r in _radars) held.TryAdd(r.Id, r);

        var next = new List<RadarInfo>(list.Radars.Count);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in list.Radars)
        {
            if (string.IsNullOrEmpty(r.Id) || !listed.Add(r.Id)) continue;
            _missingSince.Remove(r.Id);
            // A 3.4 list entry has its status from /state. One that embeds
            // it is not read there: its offset comes with the stream only.
            if (r.Status is not null) _stateRead[r.Id] = losses;
            held.TryGetValue(r.Id, out var previous);
            var merged = MergeLive(r, previous, new RestRead(r.Live, fetchStart), now);
            // An unchanged radar keeps its published entry, so a list read
            // that brought nothing new changes no view.
            next.Add(previous is not null && SameEntry(merged, previous) ? previous : merged);
        }
        foreach (var (id, previous) in held)
        {
            if (listed.Contains(id)) continue;
            if (!_missingSince.TryGetValue(id, out var since))
            {
                _missingSince[id] = fetchStart;
                next.Add(previous);
            }
            else if (fetchStart - since < PruneAfter) next.Add(previous);
            else _missingSince.Remove(id);
        }
        next.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return next;
    }

    /// <summary>The entry to publish for <paramref name="radar"/>: its
    /// live fields are, one by one, the newest of the value held
    /// so far, the REST read's (when this pass read REST) and the stream's.
    /// A REST read that left a field unknown keeps the held value only
    /// while it is trusted; a stream value takes part only while trusted.
    /// Trusted: the stream covers the radar, or the value is younger than
    /// <see cref="StreamLiveWindow"/>; the antenna offset always.</summary>
    private RadarInfo MergeLive(RadarInfo radar, RadarInfo? held, RestRead? rest, DateTime now)
    {
        string id = radar.Id;
        _fieldTimes.TryGetValue(id, out var times);
        bool covered = _store.Covers(id);
        if (_store.Entries.TryGetValue(id, out var live)) _mergedEntries[id] = live;

        var status = Newest<string>(
            Known(held?.Status, times.StatusAt), Known(rest?.State?.Status, rest?.At), restRead: rest is not null,
            Known(live?.Status, live?.StatusUtc), covered, now);
        var range = Newest<int>(
            Known(held?.Range, times.RangeAt), Known(rest?.State?.Range, rest?.At), restRead: rest is not null,
            Known(live?.Range, live?.RangeUtc), covered, now);
        // How the antenna is mounted does not go out of date: the offset is
        // always trusted, so a failed read cannot put the picture on the GPS.
        var forward = Newest<double>(
            Known(held?.AntennaForward, times.ForwardAt), Known(rest?.State?.AntennaForward, rest?.At), restRead: rest is not null,
            Known(live?.AntennaForward, live?.AntennaForwardUtc), covered: true, now);
        var starboard = Newest<double>(
            Known(held?.AntennaStarboard, times.StarboardAt), Known(rest?.State?.AntennaStarboard, rest?.At), restRead: rest is not null,
            Known(live?.AntennaStarboard, live?.AntennaStarboardUtc), covered: true, now);

        _fieldTimes[id] = new FieldTimes(status?.At, range?.At, forward?.At, starboard?.At);
        var merged = new RadarLiveState(status?.Value, range?.Value, forward?.Value, starboard?.Value);
        return merged == radar.Live ? radar : radar.WithLive(merged);
    }

    private static Timed<string>? Known(string? value, DateTime? at) =>
        value is not null && at is DateTime t ? new Timed<string>(value, t) : null;

    private static Timed<T>? Known<T>(T? value, DateTime? at) where T : struct =>
        value is T v && at is DateTime t ? new Timed<T>(v, t) : null;

    // A stream value stamped at the very instant a REST read started (or
    // a held value was known) counts as the newer: it reports a change,
    // REST reports a state.
    private static Timed<T>? Newest<T>(Timed<T>? held, Timed<T>? rest, bool restRead, Timed<T>? stream,
                                bool covered, DateTime now)
    {
        bool Trusted(Timed<T> v) => covered || now - v.At <= StreamLiveWindow;
        Timed<T>? best = rest;
        if (held is { } h && (!restRead || rest is not null || Trusted(h))
            && (best is not { } b || h.At > b.At))
            best = h;
        if (stream is { } s && Trusted(s) && (best is not { } c || s.At >= c.At))
            best = s;
        return best;
    }

    private async Task ApplyVersionAsync(RadarList list, CancellationToken ct)
    {
        // An empty list (a provider restart, a 404) carries no verdict.
        // Radars of an unsupported server stay published through the
        // prune grace, and stay blocked until a list confirms a
        // supported version.
        if (!list.NamesRadars && _unsupportedServer && _radars.Count > 0) return;
        _serverVersion = list.Version;
        // No radars, no verdict: a server without any radar must not
        // toast about the radar overlay. A pre-3.4.0 list names radars
        // without a version, so it is unsupported.
        bool unsupported = list.NamesRadars && !RadarApiVersion.IsSupported(list.Version);
        _unsupportedServer = unsupported;
        if (!unsupported) return;
        if (!_unsupportedToastShown)
        {
            _unsupportedToastShown = true;
            OnError?.Invoke(UnsupportedServerMessage());
        }
        foreach (var id in _enabled.ToArray()) await DisableAsync(id, ct);
    }

    // A radar no longer published is gone: stop its overlay and forget
    // everything cached for it except the helm's ticks.
    private async Task PruneMissingAsync(CancellationToken ct)
    {
        var known = _radars.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _enabled.Where(id => !known.Contains(id)).ToArray())
            await DisableAsync(id, ct);
        var goneCaps = _capabilities.Keys.Where(id => !known.Contains(id)).ToArray();
        if (goneCaps.Length > 0)
        {
            var next = new Dictionary<string, RadarCapabilities?>(_capabilities, StringComparer.Ordinal);
            foreach (var id in goneCaps) next.Remove(id);
            _capabilities = next;
        }
        RemoveUnknown(_capsFailedAt, known);
        RemoveUnknown(_lastRange, known);
        RemoveUnknown(_lastOffset, known);
        // Another radar may take the id later. Not when the stream has a value
        // from after the list was read: then it is back. One that was never
        // listed keeps its values too, it may be soon.
        foreach (var id in _fieldTimes.Keys.Where(id => !known.Contains(id)))
        {
            if (_store.Entries.TryGetValue(id, out var entry) && !IsNewerThanLastList(entry)) _store.Forget(id);
        }
        RemoveUnknown(_fieldTimes, known);
        RemoveUnknown(_mergedEntries, known);
        RemoveUnknown(_stateRead, known);
        _failureToasted.IntersectWith(known);
    }

    private static void RemoveUnknown<T>(Dictionary<string, T> map, HashSet<string> known)
    {
        foreach (var id in map.Keys.Where(id => !known.Contains(id)).ToArray()) map.Remove(id);
    }

    // A burst of stream values runs one pass: the pass reads the store
    // after it takes the gate, so values arriving while it waits are in
    // it.
    private void HandleStoreChanged()
    {
        if (_livePassPending) return;
        _livePassPending = true;
        _ = OnLiveStateChangedAsync();
    }

    private async Task OnLiveStateChangedAsync()
    {
        var ct = _loopCts?.Token ?? CancellationToken.None;
        bool discover = false;
        var before = TakeView();
        bool done = await RunPassAsync("live-state update", ct, async () =>
        {
            await PrefetchCapabilitiesAsync(_radars.Select(r => r.Id), joinRunning: false, ct);
            await _gate.WaitAsync(ct);
            try
            {
                _livePassPending = false;
                var now = UtcNow();
                List<RadarInfo>? next = null;
                foreach (var (id, entry) in _store.Entries)
                {
                    if (_mergedEntries.TryGetValue(id, out var merged) && ReferenceEquals(merged, entry)) continue;
                    int index = _radars.FindIndex(r => r.Id == id);
                    if (index < 0)
                    {
                        // The stream names a radar the list lacks, with a
                        // value newer than the last list read: one that
                        // powered up after it.
                        discover |= IsNewerThanLastList(entry);
                        continue;
                    }
                    var current = (next ?? _radars)[index];
                    var updated = MergeLive(current, current, rest: null, now);
                    if (ReferenceEquals(updated, current)) continue;
                    next ??= new List<RadarInfo>(_radars);
                    next[index] = updated;
                }
                if (next is not null) _radars = next;
                await ApplyAutoToggleAsync(ct);
                await PushUpdatesAsync(ct);
            }
            finally { _gate.Release(); }
        });
        if (!done)
        {
            // It may have ended before it took the gate.
            _livePassPending = false;
            return;
        }
        RaiseChangedSince(before);
        // Only once a list has been applied; before that the page's first
        // read picks the radar up.
        if (discover && _appliedListSeq > 0) ScheduleDiscovery();
    }

    // A store entry with a value at or after the start of the last list
    // read: the list could not have known about it.
    private bool IsNewerThanLastList(RadarLiveEntry entry) =>
        _lastListFetchStart is DateTime listStart
        && ((entry.StatusUtc is DateTime s && s >= listStart) || (entry.RangeUtc is DateTime r && r >= listStart));

    private void ScheduleDiscovery()
    {
        if (_discoveryPending || _loopCts is not { IsCancellationRequested: false } cts) return;
        _discoveryPending = true;
        _ = DiscoverAsync(cts.Token);
    }

    private async Task DiscoverAsync(CancellationToken ct)
    {
        bool done = await RunPassAsync("list re-read for a new radar", ct, async () =>
        {
            await Task.Delay(DiscoveryDelay, _time, ct);
            _discoveryPending = false;
            await RefreshAsync(ct);
        });
        if (!done) _discoveryPending = false;
    }

    private void HandleSpokeStreamState(string radarId, RadarStreamState state)
    {
        if (string.IsNullOrEmpty(radarId)) return;
        // Only an overlay that is open or opening reports: a "closed" from
        // an overlay torn down after DisableAsync forgot it must not
        // linger as a state of an overlay that is off.
        if (!_enabled.Contains(radarId) && radarId != _startingId) return;
        RadarStreamState? prev = _streamStates.TryGetValue(radarId, out var known) ? known : null;
        // A dead stream reports stale or closed, then connecting for the
        // replacement socket: a silent socket the server accepted is
        // replaced at once, one the server closed after a growing backoff.
        // The reconnect alone brings no picture, so the helm's NO DATA
        // chip stays up until spokes flow.
        if (state == RadarStreamState.Connecting
            && prev is RadarStreamState.Stale or RadarStreamState.Closed) return;
        if (prev == state) return;
        _streamStates = new Dictionary<string, RadarStreamState>(_streamStates, StringComparer.Ordinal)
        {
            [radarId] = state,
        };
        if (state == RadarStreamState.NoHeading)
        {
            var since = _noHeadingSince[radarId] = UtcNow();
            _ = WarnOfNoHeadingAsync(radarId, since, _loopCts?.Token ?? CancellationToken.None);
        }
        else _noHeadingSince.Remove(radarId);
        RaiseChanged();
    }

    private Task WarnOfNoHeadingAsync(string radarId, DateTime since, CancellationToken ct) =>
        RunPassAsync("missing heading warning", ct, async () =>
        {
            await Task.Delay(NoHeadingToastDelay, _time, ct);
            // The heading came back meanwhile, or the overlay is closed.
            if (!_noHeadingSince.TryGetValue(radarId, out var current) || current != since) return;
            var now = UtcNow();
            if (now - _noHeadingToastAt < NoHeadingToastSpacing) return;
            _noHeadingToastAt = now;
            OnWarning?.Invoke(NoHeadingMessage);
        });

    // The spoke URLs carry the session token from when each overlay
    // started; after a sign-in, sign-out or token rotation its socket
    // would keep reconnecting with the old one. Reopen every overlay so
    // it picks up the current token.
    // Not when the server changed with it: its overlays end.
    private void HandleTokenChanged()
    {
        if (_server == _baseUrl.BaseUrl) _ = RestartOverlaysAsync();
    }

    private void HandleServerChanged() => _ = FollowNewServerAsync();

    /// <summary>Another server has other radars, also where the ids are the
    /// same: closes the overlays, forgets all that was read, and reads the
    /// new server's list if a map follows the radars (otherwise the next map
    /// does). The helm's ticks stay.</summary>
    private async Task FollowNewServerAsync()
    {
        _server = _baseUrl.BaseUrl;
        // Drops the answers of list reads that are still out.
        _appliedListSeq = ++_listSeq;
        var ct = _loopCts?.Token ?? CancellationToken.None;
        await RunPassAsync("change to another server", ct, async () =>
        {
            await _gate.WaitAsync(ct);
            try
            {
                _radars = [];
                foreach (var id in _enabled.ToArray()) await DisableAsync(id, ct);
                _capabilities = new Dictionary<string, RadarCapabilities?>(StringComparer.Ordinal);
                _capsFetches.Clear();
                _capsFailedAt.Clear();
                _fieldTimes.Clear();
                _mergedEntries.Clear();
                _missingSince.Clear();
                _stateRead.Clear();
                _failureToasted.Clear();
                _listFailedAt = _lastListUtc = _lastListFetchStart = null;
                _radarsSeen = false;
                _serverVersion = null;
                _unsupportedServer = _unsupportedToastShown = false;
            }
            finally { _gate.Release(); }
            RaiseChanged();
            if (_loopCts is not null) await RefreshAsync(ct);
        });
    }

    private async Task RestartOverlaysAsync()
    {
        var ct = _loopCts?.Token ?? CancellationToken.None;
        bool done = await RunPassAsync("overlay restart after a token change", ct, async () =>
        {
            await _gate.WaitAsync(ct);
            try
            {
                var ids = _enabled.ToArray();
                foreach (var id in ids) await DisableAsync(id, ct);
                foreach (var id in ids)
                {
                    if (_radars.FirstOrDefault(r => r.Id == id) is { } radar)
                        await EnableAsync(radar, userInitiated: false, ct);
                }
            }
            finally { _gate.Release(); }
        });
        if (done) RaiseChanged();
    }

    // --- REST poll fallback ---------------------------------------------

    private async Task PollLoopAsync(CancellationToken ct)
    {
        // One failed pass must not end the fallback for the session; the
        // next tick tries again.
        while (!ct.IsCancellationRequested)
        {
            await RunPassAsync("state poll", ct, async () =>
            {
                await Task.Delay(PollInterval, _time, ct);
                await PollOnceAsync(ct);
            });
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var now = UtcNow();
        bool listOld = _lastListUtc is not DateTime listed || now - listed > ListMaxAge;
        // Re-read the list: the last read failed, a radar is missing from
        // it (a second read confirms before it is dropped), or the stream
        // names a radar with a value newer than the last read. Live stream
        // or not.
        if (_listFailedAt is not null || _missingSince.Count > 0 || StreamNamesUnlistedRadar())
        {
            await RefreshAsync(ct);
            return;
        }
        if (_radars.Count == 0)
        {
            // Radars were listed earlier this session: a provider restart
            // may hold the list empty for a while. Keep looking, slowly.
            if (_radarsSeen && listOld) await RefreshAsync(ct);
            return;
        }
        // A covered radar is polled too while its status or range is
        // unknown: a replay that named only one field (or a value
        // outside the power enum) covers it without telling the
        // auto-toggle whether it transmits, and a steady radar may not
        // publish again for hours. So is one whose /state has not
        // answered since the stream was last lost, for as long as it doesn't:
        // mayara's answers, and nothing else tells that its antenna offset is
        // missing or changed meanwhile.
        var toPoll = _radars
            .Where(r => !_store.Covers(r.Id) || r.Status is null || r.Range is null || !StateReadSinceLoss(r.Id))
            .Select(r => r.Id)
            .ToArray();
        if (toPoll.Length > 0)
        {
            if (listOld) await RefreshAsync(ct);
            else await PollStatesAsync(toPoll, ct);
            return;
        }
        // The stream follows every listed radar and has nothing new to
        // say, so no stream pass runs: retry here what a previous pass
        // left undone.
        if (HasPendingOverlayWork()) await RetryOverlaysAsync(ct);
    }

    private bool StateReadSinceLoss(string id) =>
        _stateRead.TryGetValue(id, out int losses) && losses == _store.Losses;

    // An overlay the auto-toggle wants open that isn't (its capability
    // fetch failed, or the chart wasn't ready), or a range or antenna
    // offset the chart didn't take. The second range of a dual-range radar also
    // counts while the first shows; retrying it costs no I/O.
    private bool HasPendingOverlayWork() =>
        _radars.Any(r =>
            (!_unsupportedServer
             && RadarOverlayAutoToggle.Decide(r.Status, _enabled.Contains(r.Id), IsUserDisabled(r.Id))
                == RadarOverlayAction.Enable)
            || (_enabled.Contains(r.Id)
                && ((r.Range is int range && IsNew(_lastRange, r.Id, range))
                    || (OffsetOf(r) is { } offset && IsNew(_lastOffset, r.Id, offset)))));

    private static bool IsNew<T>(Dictionary<string, T> pushed, string id, T value) =>
        !(pushed.TryGetValue(id, out var last) && EqualityComparer<T>.Default.Equals(last, value));

    // Null while the radar said neither (a brand without the controls, or
    // not yet): the chart keeps what it has.
    private static RadarAntennaOffset? OffsetOf(RadarInfo r) =>
        r.AntennaForward is null && r.AntennaStarboard is null
            ? null
            : new RadarAntennaOffset(r.AntennaForward ?? 0, r.AntennaStarboard ?? 0);

    private async Task RetryOverlaysAsync(CancellationToken ct)
    {
        var before = TakeView();
        await PrefetchCapabilitiesAsync(_radars.Select(r => r.Id), joinRunning: false, ct);
        await _gate.WaitAsync(ct);
        try
        {
            await ApplyAutoToggleAsync(ct);
            await PushUpdatesAsync(ct);
        }
        finally { _gate.Release(); }
        RaiseChangedSince(before);
    }

    private bool StreamNamesUnlistedRadar() =>
        _appliedListSeq > 0
        && _store.Entries.Any(kv => !_radars.Any(r => r.Id == kv.Key) && IsNewerThanLastList(kv.Value));

    private async Task PollStatesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var before = TakeView();
        var fetchStart = UtcNow();
        int losses = _store.Losses;
        string server = _server;
        var states = await Task.WhenAll(ids.Select(async id => (Id: id, State: await _radarApi.GetStateAsync(id, ct))));
        await PrefetchCapabilitiesAsync(_radars.Select(r => r.Id), joinRunning: false, ct);

        await _gate.WaitAsync(ct);
        try
        {
            // The last server's radar of this id is another one.
            if (server != _server) return;
            var now = UtcNow();
            var byId = new Dictionary<string, RadarLiveState?>(StringComparer.Ordinal);
            foreach (var (id, state) in states) byId[id] = state;
            List<RadarInfo>? next = null;
            for (int i = 0; i < _radars.Count; i++)
            {
                var current = _radars[i];
                if (!byId.TryGetValue(current.Id, out var state)) continue;
                if (state is not null) _stateRead[current.Id] = losses;
                var updated = MergeLive(current, current, new RestRead(state, fetchStart), now);
                if (ReferenceEquals(updated, current)) continue;
                next ??= new List<RadarInfo>(_radars);
                next[i] = updated;
            }
            if (next is not null) _radars = next;
            await ApplyAutoToggleAsync(ct);
            await PushUpdatesAsync(ct);
        }
        finally { _gate.Release(); }
        RaiseChangedSince(before);
    }

    // --- overlay control (gate held by the caller) ----------------------

    /// <summary>Open the overlay and its spoke WebSocket for one radar.
    /// Idempotent. Never starts without real capabilities (the picture's
    /// size and the spoke geometry come from them) and never fetches them:
    /// the caller prefetched them before taking the gate. True when the
    /// overlay is open afterwards.</summary>
    private async Task<bool> EnableAsync(RadarInfo radar, bool userInitiated, CancellationToken ct)
    {
        string id = radar.Id;
        if (string.IsNullOrEmpty(id)) return false;
        if (_enabled.Contains(id)) return true;
        if (_unsupportedServer)
        {
            // The bootstrap toast is long gone when the helm ticks the
            // radar; the box springing back needs its reason again.
            if (userInitiated) OnError?.Invoke(UnsupportedServerMessage());
            return false;
        }
        if (IsUserDisabled(id)) return false;
        // The caller's entry may be a component's stale copy; the live
        // fields of the published one are current.
        var current = _radars.FirstOrDefault(r => r.Id == id) ?? radar;
        string name = current.Name ?? id;

        if (!_capabilities.TryGetValue(id, out var cached)
            || cached is not { SpokesPerRevolution: > 0, MaxSpokeLength: > 0 } caps)
        {
            // Another pass is fetching them and enables the radar once
            // they arrive: not a failure yet.
            if (!_capsFetches.ContainsKey(id))
                ReportStartFailure(id, $"Radar {name}: waiting for capabilities", userInitiated);
            return false;
        }

        // Only the length may be capped (see RadarOverlayLimits); the chart
        // refuses a spoke count it cannot hold.
        int maxLen = Math.Min(caps.MaxSpokeLength, RadarOverlayLimits.MaxSpokeLength);
        int range = current.Range ?? RadarOverlayLimits.DefaultRangeMetres;
        var offset = OffsetOf(current) ?? default;

        // Installation-time bearing alignment is NOT read from /controls
        // and threaded into the overlay: mayara sends bearingAlignment to
        // the radar firmware, which shifts its azimuth output before the
        // spoke leaves the antenna, so the wire angle is already
        // corrected. Adding it again client-side would double-count it.
        // The helm-side trim (RadarBearingCorrectionDeg) reaches the chart
        // on its own, for residual fine-tune.

        var cfg = new RadarOverlayStartConfig(
            RadarId: id,
            SpokeDataUrl: SpokeUrl(current),
            SpokesPerRevolution: caps.SpokesPerRevolution,
            MaxSpokeLength: maxLen,
            Range: range,
            Legend: caps.Legend,
            Opacity: OverlayOpacity,
            UseWireBearing: _settings.RadarUseWireBearing,
            HasSparseSpokes: caps.HasSparseSpokes,
            ClutterFilter: _settings.RadarClutterFilter,
            AntennaOffset: offset);

        bool started;
        _startingId = id;
        try { started = await _host.StartOverlayAsync(cfg, ct); }
        catch (RadarOverlayException ex)
        {
            ForgetStreamState(id);
            ReportStartFailure(id, $"Radar {name}: overlay failed ({ex.Message})", userInitiated);
            return false;
        }
        finally { _startingId = null; }
        // Map not ready / module not wired: not running; the next pass
        // retries.
        if (!started)
        {
            ForgetStreamState(id);
            return false;
        }
        // The helm unticked while the start was in flight.
        if (IsUserDisabled(id))
        {
            await _host.StopOverlayAsync(id, ct);
            ForgetStreamState(id);
            return false;
        }
        _enabled = new HashSet<string>(_enabled, StringComparer.Ordinal) { id };
        // The chart already has these from the start config.
        _lastRange[id] = range;
        _lastOffset[id] = offset;
        _failureToasted.Remove(id);
        return true;
    }

    // Auto passes repeat every few seconds while a start keeps failing;
    // the helm hears about it once per failure episode (until a start
    // succeeds or the radar stops transmitting). A tick from the helm
    // always answers.
    private void ReportStartFailure(string radarId, string message, bool userInitiated)
    {
        if (_failureToasted.Add(radarId) || userInitiated) OnError?.Invoke(message);
    }

    /// <summary>The spoke WebSocket URL with the session token. Radar API
    /// 3.4.0 entries carry no URL, so the conventional SK-proxied
    /// <c>/radars/{id}/spokes</c> is the normal case. A provider-supplied
    /// <c>spokeDataUrl</c> is honoured only on our own SK origin: a
    /// compromised plugin could otherwise hand us an attacker URL and the
    /// browser would dutifully open it (exfil / SSRF). The result carries
    /// a credential: never log it.</summary>
    private string SpokeUrl(RadarInfo radar)
    {
        string? token = _tokens.IsValid ? _tokens.Token : null;
        if (!string.IsNullOrEmpty(radar.SpokeDataUrl)
            && SignalKUrls.IsSpokeUrlOnSameOrigin(radar.SpokeDataUrl, _baseUrl.BaseUrl))
        {
            return string.IsNullOrEmpty(token)
                ? radar.SpokeDataUrl
                : SignalKUrls.AppendToken(new Uri(radar.SpokeDataUrl), token).AbsoluteUri;
        }
        return SignalKUrls.RadarSpokeWs(_baseUrl.BaseUrl, radar.Id, token).AbsoluteUri;
    }

    /// <summary>Tear down the overlay for one radar. Idempotent.</summary>
    private async Task DisableAsync(string radarId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(radarId) || !_enabled.Contains(radarId)) return;
        await _host.StopOverlayAsync(radarId, ct);
        var next = new HashSet<string>(_enabled, StringComparer.Ordinal);
        next.Remove(radarId);
        _enabled = next;
        _lastRange.Remove(radarId);
        _lastOffset.Remove(radarId);
        ForgetStreamState(radarId);
    }

    private void ForgetStreamState(string radarId)
    {
        if (!_streamStates.ContainsKey(radarId)) return;
        _noHeadingSince.Remove(radarId);
        var states = new Dictionary<string, RadarStreamState>(_streamStates, StringComparer.Ordinal);
        states.Remove(radarId);
        _streamStates = states;
    }

    /// <summary>Fetches capabilities, concurrently and without the gate,
    /// for every id in <paramref name="radarIds"/> without usable ones:
    /// none cached, or a provisional body (the provider answered before
    /// it knew the radar). A failure is not cached; it is retried on a
    /// later pass, at most every <see cref="CapabilitiesRetrySpacing"/>.
    /// A fetch another pass already started is never repeated: a helm's
    /// tick (<paramref name="joinRunning"/>) waits for it, an automatic
    /// pass leaves the radar to the pass that started it, so one hanging
    /// fetch can't hold up a standby teardown elsewhere. Results are
    /// recorded as they come back: a synchronous step, and adding
    /// capabilities never invalidates what a gated pass is doing.</summary>
    private async Task PrefetchCapabilitiesAsync(IEnumerable<string> radarIds, bool joinRunning, CancellationToken ct)
    {
        var now = UtcNow();
        string server = _server;
        var owned = new List<(string Id, Task<RadarCapabilities?> Fetch)>();
        var awaited = new List<(string Id, Task<RadarCapabilities?> Fetch)>();
        foreach (var id in radarIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal))
        {
            if (_capsFetches.TryGetValue(id, out var running))
            {
                if (joinRunning) awaited.Add((id, running));
                continue;
            }
            if (!NeedsCapabilities(id) || !MayFetchCapabilities(id, now)) continue;
            var fetch = FetchCapabilitiesAsync(id, ct);
            _capsFetches[id] = fetch;
            owned.Add((id, fetch));
            awaited.Add((id, fetch));
        }
        if (awaited.Count == 0) return;
        try { await Task.WhenAll(awaited.Select(f => f.Fetch)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A joined fetch was cancelled with the pass that started it;
            // what did come back is still recorded.
        }
        finally
        {
            foreach (var (id, fetch) in owned)
            {
                if (_capsFetches.TryGetValue(id, out var current) && ReferenceEquals(current, fetch))
                    _capsFetches.Remove(id);
            }
        }
        // The last server's radar of this id may be another model.
        if (server != _server) return;
        RecordCapabilities(awaited
            .Where(f => f.Fetch.IsCompletedSuccessfully)
            .Select(f => (f.Id, f.Fetch.Result))
            .ToList());
    }

    private bool NeedsCapabilities(string radarId) =>
        !(_capabilities.TryGetValue(radarId, out var caps) && caps is not null && !IsProvisional(caps));

    private async Task<RadarCapabilities?> FetchCapabilitiesAsync(string radarId, CancellationToken ct)
    {
        try { return await _radarApi.GetCapabilitiesAsync(radarId, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogHandledError($"[radar] capabilities fetch for {radarId} failed", ex);
            return null;
        }
    }

    private bool MayFetchCapabilities(string radarId, DateTime now) =>
        !_capsFailedAt.TryGetValue(radarId, out var failedAt) || now - failedAt >= CapabilitiesRetrySpacing;

    // Stores non-null results (one dictionary copy for the batch, so the
    // range dropdown re-renders once) and stamps failed or provisional
    // fetches for the retry spacing.
    private void RecordCapabilities(IReadOnlyList<(string Id, RadarCapabilities? Caps)> results)
    {
        if (results.Count == 0) return;
        var now = UtcNow();
        Dictionary<string, RadarCapabilities?>? next = null;
        foreach (var (id, caps) in results)
        {
            if (caps is null || IsProvisional(caps)) _capsFailedAt[id] = now;
            else _capsFailedAt.Remove(id);
            if (caps is null) continue;
            next ??= new Dictionary<string, RadarCapabilities?>(_capabilities, StringComparer.Ordinal);
            next[id] = caps;
        }
        if (next is not null) _capabilities = next;
    }

    /// <summary>A capabilities body that is kept for the UI but fetched
    /// again: no geometry, no maximum range, or no range list (neither
    /// <c>supportedRanges</c> nor the range control's
    /// <c>validValues</c>).</summary>
    internal static bool IsProvisional(RadarCapabilities caps) =>
        caps is not { SpokesPerRevolution: > 0, MaxSpokeLength: > 0 }
        || caps.MaxRange <= 0
        || (caps.SupportedRanges.Length == 0
            && !(caps.Controls.TryGetValue("range", out var range)
                 && range.ValidValues is { Length: > 0 }));

    /// <summary>Turn the overlay on for any radar that started
    /// transmitting (unless the user has stickily disabled it), and tear
    /// it down for any radar in standby / off. The per-radar rule lives
    /// in <see cref="RadarOverlayAutoToggle"/>. On top of it, one overlay
    /// per physical radar (<see cref="RadarGroup"/>): of a dual-range
    /// radar's entries only the lowest id whose overlay opens is
    /// auto-enabled, and none while the group already shows one or the
    /// helm turned a transmitting member off. What the helm ticked opens
    /// whatever its group shows.</summary>
    private async Task ApplyAutoToggleAsync(CancellationToken ct)
    {
        var ticked = new List<RadarInfo>();
        var enables = new List<RadarInfo>();
        foreach (var r in _radars)
        {
            // A radar that stopped asking for an overlay ends its failure
            // episode: a failed start after the next transmit toasts again.
            if (r.Status is not null && !IsTransmitting(r.Status)) _failureToasted.Remove(r.Id);
            var action = RadarOverlayAutoToggle.Decide(
                status: r.Status,
                overlayOn: _enabled.Contains(r.Id),
                userDisabled: IsUserDisabled(r.Id));
            switch (action)
            {
                case RadarOverlayAction.Enable: (IsUserEnabled(r.Id) ? ticked : enables).Add(r); break;
                case RadarOverlayAction.Disable: await DisableAsync(r.Id, ct); break;
            }
        }
        foreach (var r in ticked) await EnableAsync(r, userInitiated: false, ct);
        if (enables.Count == 0) return;
        var groupsShown = _enabled.Select(RadarGroup.KeyOf).ToHashSet(StringComparer.Ordinal);
        // The helm turned a transmitting range off: that is the helm's
        // choice for this antenna's picture, so its other range doesn't
        // open in its place.
        foreach (var r in _radars)
        {
            if (IsUserDisabled(r.Id) && IsTransmitting(r.Status)) groupsShown.Add(RadarGroup.KeyOf(r.Id));
        }
        // _radars is sorted by id, so the first candidate of a group is
        // its lowest id. Only an overlay that opened claims the group: a
        // range whose start failed leaves it to the next one.
        foreach (var r in enables)
        {
            string group = RadarGroup.KeyOf(r.Id);
            if (groupsShown.Contains(group)) continue;
            if (await EnableAsync(r, userInitiated: false, ct)) groupsShown.Add(group);
        }
    }

    private static bool IsTransmitting(string? status) =>
        string.Equals(status, RadarStatus.Transmit, StringComparison.OrdinalIgnoreCase);

    /// <summary>Forward range and antenna offset changes for any active
    /// overlay. Skips values unchanged since the last push. A push the
    /// chart didn't take is repeated on the next pass.</summary>
    private async Task PushUpdatesAsync(CancellationToken ct)
    {
        foreach (var r in _radars)
        {
            if (!_enabled.Contains(r.Id)) continue;
            if (r.Range is int range && IsNew(_lastRange, r.Id, range)
                && await _host.UpdateRangeAsync(r.Id, range, ct)) _lastRange[r.Id] = range;
            if (OffsetOf(r) is { } offset && IsNew(_lastOffset, r.Id, offset)
                && await _host.UpdateAntennaOffsetAsync(r.Id, offset, ct)) _lastOffset[r.Id] = offset;
        }
    }

    // --- helpers ---------------------------------------------------------

    // Runs what nobody awaits the outcome of, so nothing may leave it. False
    // when it failed, which is logged, or ended with the page (ct).
    private async Task<bool> RunPassAsync(string what, CancellationToken ct, Func<Task> body)
    {
        try
        {
            await body();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            _logger.LogHandledError($"[radar] {what} failed", ex);
            return false;
        }
    }

    // A helm that adds the second range of a radar wants to see both, so the
    // one that opened by itself counts as ticked too: otherwise the second
    // would later come back alone and keep it out.
    private void RememberChoice(string radarId, bool shown)
    {
        _userChoice[radarId] = shown;
        if (!shown) return;
        string group = RadarGroup.KeyOf(radarId);
        foreach (var id in _enabled)
        {
            if (RadarGroup.KeyOf(id) == group) _userChoice.TryAdd(id, true);
        }
    }

    private void Unsubscribe()
    {
        _store.OnChanged -= HandleStoreChanged;
        _host.SpokeStreamStateChanged -= HandleSpokeStreamState;
        _tokens.OnTokenChanged -= HandleTokenChanged;
    }

    // Replacing a run: the old loop's source is cancelled (its callback
    // sees it is no longer current and does nothing) and disposed.
    private void StopFollowing()
    {
        Unsubscribe();
        var cts = _loopCts;
        _loopCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void RaiseChanged() => OnChanged?.Invoke();

    private string UnsupportedServerMessage() =>
        $"Radar overlay needs signalk-server Radar API {RadarApiVersion.Minimum}+ " +
        $"(server reports {_serverVersion ?? "no version"})";

    // The public views are replaced, never mutated, so a pass that left
    // every reference (and every radar entry) in place changed nothing
    // the page renders: no re-render of the chart page for it.
    private ViewSnapshot TakeView() =>
        new(_radars, _enabled, _capabilities, _streamStates, _serverVersion, _unsupportedServer);

    private void RaiseChangedSince(ViewSnapshot before)
    {
        bool changed = !_radars.SequenceEqual(before.Radars, ReferenceEqualityComparer.Instance)
            || !ReferenceEquals(_enabled, before.Enabled)
            || !ReferenceEquals(_capabilities, before.Capabilities)
            || !ReferenceEquals(_streamStates, before.StreamStates)
            || _serverVersion != before.ServerVersion
            || _unsupportedServer != before.Unsupported;
        if (changed) RaiseChanged();
    }

    // Every field a component renders from an entry.
    private static bool SameEntry(RadarInfo a, RadarInfo b) =>
        a.Id == b.Id && a.Name == b.Name && a.Brand == b.Brand && a.Model == b.Model
        && a.RadarIpAddress == b.RadarIpAddress && a.SpokeDataUrl == b.SpokeDataUrl
        && a.Live == b.Live
        && a.SpokesPerRevolution == b.SpokesPerRevolution && a.MaxSpokeLength == b.MaxSpokeLength;

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    /// <summary>The public views at the start of a pass; see
    /// <see cref="RaiseChangedSince"/>.</summary>
    private readonly record struct ViewSnapshot(
        List<RadarInfo> Radars,
        HashSet<string> Enabled,
        Dictionary<string, RadarCapabilities?> Capabilities,
        Dictionary<string, RadarStreamState> StreamStates,
        string? ServerVersion,
        bool Unsupported);

    /// <summary>When a published radar's live fields were known.</summary>
    private readonly record struct FieldTimes(DateTime? StatusAt, DateTime? RangeAt, DateTime? ForwardAt, DateTime? StarboardAt);

    /// <summary>A field value and the instant it was known.</summary>
    private readonly record struct Timed<T>(T Value, DateTime At);

    /// <summary>What one REST read said about a radar (null when it
    /// failed) and when the read started.</summary>
    private sealed record RestRead(RadarLiveState? State, DateTime At);
}

using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// Ties together the radars (<see cref="RadarRoster"/>), their capabilities
/// (<see cref="RadarCapabilitiesCache"/>), the overlays that are open
/// (<see cref="RadarOpenOverlays"/>) and which ones the user ticked or
/// unticked: reads the server, and opens, updates and closes overlays. The
/// page is a thin wiring layer that injects this manager, starts it and
/// forwards UI callbacks into it.
/// <para><b>Where live state comes from.</b> The Signal K stream
/// (<see cref="RadarStateStore"/>, fed by <c>radars.*.controls.power|range|antenna*</c>)
/// is primary: a Transmit pressed on another display reaches the
/// auto-toggle as it happens. <c>GET /radars</c> (with
/// each radar's <c>/state</c>) seeds the list. <see cref="RadarRoster"/>
/// decides which of them counts.</para>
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

    private readonly RadarRoster _roster;
    private readonly RadarCapabilitiesCache _capabilities;
    private readonly RadarOpenOverlays _overlays = new();
    // Overlays the helm ticked (true) or unticked (false) in this session.
    private readonly Dictionary<string, bool> _userChoice = new(StringComparer.Ordinal);
    // Radars whose failed overlay start already toasted in the current
    // failure episode.
    private readonly HashSet<string> _failureToasted = new(StringComparer.Ordinal);

    private string? _serverVersion;
    private bool _unsupportedServer;
    private bool _unsupportedToastShown;
    private DateTime? _noHeadingToastAt;

    private CancellationTokenSource? _loopCts;
    private bool _discoveryPending;
    private bool _livePassPending;

    public IReadOnlyList<RadarInfo> Radars => _roster.Radars;
    public IReadOnlyDictionary<string, RadarCapabilities?> Capabilities => _capabilities.Values;
    public IReadOnlySet<string> EnabledRadarIds => _overlays.Ids;

    /// <summary>Last spoke-stream state the chart reported per radar
    /// (<see cref="RadarStreamState"/>), only for overlays that are open
    /// or opening. Empty for overlays that haven't reported; cleared when
    /// an overlay stops. A reconnect that follows a stale or closed
    /// stream keeps that state until spokes flow again: the attempt has
    /// brought no data yet.</summary>
    public IReadOnlyDictionary<string, RadarStreamState> SpokeStreamStates => _overlays.StreamStates;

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
        _roster = new RadarRoster(store);
        _capabilities = new RadarCapabilitiesCache(radarApi, baseUrl, time, logger);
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
        if (enabled) await _capabilities.PrefetchAsync([radar.Id], joinRunning: true, ct);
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

    /// <summary>The Map page calls this once a new engine host is attached
    /// (page remount on nav back). The overlays the manager still believes
    /// are running went with the old page's map. Forget what was sent
    /// (enabled set, range cache, stream states) so the next pass
    /// re-issues <c>StartOverlayAsync</c> against the new host.
    /// The user's ticks and the capabilities cache survive: the first are
    /// session-level UI choices; the second is spec-stable per radar.
    /// <para>Does NOT call <c>StopOverlayAsync</c> on the forgotten ids:
    /// the old host is gone, and calling stop on the new one would target
    /// overlays that aren't open there.</para></summary>
    public void OnEngineReplaced() => _overlays.Clear();

    // --- list / live-state application (gate held inside) --------------

    private async Task ApplyListAsync(RadarList? list, int seq, DateTime fetchStart, int losses, CancellationToken ct)
    {
        var before = TakeView();
        if (list is not null) await _capabilities.PrefetchAsync(list.Radars.Select(r => r.Id), joinRunning: false, ct);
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
                    _roster.ApplyFailedList(fetchStart, now);
                }
            }
            else if (seq >= _appliedListSeq)   // else a newer read already landed
            {
                _appliedListSeq = seq;
                _listFailedAt = null;
                _lastListUtc = now;
                _lastListFetchStart = fetchStart;

                await ApplyVersionAsync(list, ct);
                _roster.ApplyList(list, fetchStart, losses, now);
                if (_roster.Radars.Count > 0) _radarsSeen = true;
                await PruneMissingAsync(ct);
                await ApplyAutoToggleAsync(ct);
                await PushUpdatesAsync(ct);
            }
        }
        finally { _gate.Release(); }
        RaiseChangedSince(before);
    }

    private async Task ApplyVersionAsync(RadarList list, CancellationToken ct)
    {
        // An empty list (a provider restart, a 404) carries no verdict.
        // Radars of an unsupported server stay published through the
        // prune grace, and stay blocked until a list confirms a
        // supported version.
        if (!list.NamesRadars && _unsupportedServer && _roster.Radars.Count > 0) return;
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
        foreach (var id in _overlays.Ids.ToArray()) await DisableAsync(id, ct);
    }

    // A radar no longer published is gone: stop its overlay and forget
    // everything cached for it except the helm's ticks.
    private async Task PruneMissingAsync(CancellationToken ct)
    {
        var known = _roster.Radars.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _overlays.Ids.Where(id => !known.Contains(id)).ToArray())
            await DisableAsync(id, ct);
        _capabilities.Keep(known);
        _roster.Prune(_lastListFetchStart);
        _failureToasted.IntersectWith(known);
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
            await _capabilities.PrefetchAsync(_roster.Radars.Select(r => r.Id), joinRunning: false, ct);
            await _gate.WaitAsync(ct);
            try
            {
                _livePassPending = false;
                discover = _roster.ApplyStream(_lastListFetchStart, UtcNow());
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
        var now = UtcNow();
        if (!_overlays.Report(radarId, state, now)) return;
        if (state == RadarStreamState.NoHeading)
            _ = WarnOfNoHeadingAsync(radarId, now, _loopCts?.Token ?? CancellationToken.None);
        RaiseChanged();
    }

    private Task WarnOfNoHeadingAsync(string radarId, DateTime since, CancellationToken ct) =>
        RunPassAsync("missing heading warning", ct, async () =>
        {
            await Task.Delay(NoHeadingToastDelay, _time, ct);
            // The heading came back meanwhile, or the overlay is closed.
            if (!_overlays.IsWithoutHeadingSince(radarId, since)) return;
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
                _roster.Clear();
                foreach (var id in _overlays.Ids.ToArray()) await DisableAsync(id, ct);
                _capabilities.Clear();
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
                var ids = _overlays.Ids.ToArray();
                foreach (var id in ids) await DisableAsync(id, ct);
                foreach (var id in ids)
                {
                    if (_roster.Find(id) is { } radar)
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
        if (_listFailedAt is not null || _roster.HasMissing || StreamNamesUnlistedRadar())
        {
            await RefreshAsync(ct);
            return;
        }
        if (_roster.Radars.Count == 0)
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
        var toPoll = _roster.Radars
            .Where(r => !_store.Covers(r.Id) || r.Status is null || r.Range is null || !_roster.StateReadSinceLoss(r.Id))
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

    // An overlay the auto-toggle wants open that isn't (its capability
    // fetch failed, or the chart wasn't ready), or a range or antenna
    // offset the chart didn't take. The second range of a dual-range radar also
    // counts while the first shows; retrying it costs no I/O.
    private bool HasPendingOverlayWork() =>
        _roster.Radars.Any(r =>
            (!_unsupportedServer
             && RadarOverlayAutoToggle.Decide(r.Status, _overlays.IsOpen(r.Id), IsUserDisabled(r.Id))
                == RadarOverlayAction.Enable)
            || (r.Range is int range && _overlays.LacksRange(r.Id, range))
            || (OffsetOf(r) is { } offset && _overlays.LacksOffset(r.Id, offset)));

    // Null while the radar said neither (a brand without the controls, or
    // not yet): the chart keeps what it has.
    private static RadarAntennaOffset? OffsetOf(RadarInfo r) =>
        r.AntennaForward is null && r.AntennaStarboard is null
            ? null
            : new RadarAntennaOffset(r.AntennaForward ?? 0, r.AntennaStarboard ?? 0);

    private async Task RetryOverlaysAsync(CancellationToken ct)
    {
        var before = TakeView();
        await _capabilities.PrefetchAsync(_roster.Radars.Select(r => r.Id), joinRunning: false, ct);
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
        && _roster.StreamNamesUnlisted(_lastListFetchStart);

    private async Task PollStatesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var before = TakeView();
        var fetchStart = UtcNow();
        int losses = _store.Losses;
        string server = _server;
        var states = await Task.WhenAll(ids.Select(async id => (Id: id, State: await _radarApi.GetStateAsync(id, ct))));
        await _capabilities.PrefetchAsync(_roster.Radars.Select(r => r.Id), joinRunning: false, ct);

        await _gate.WaitAsync(ct);
        try
        {
            // The last server's radar of this id is another one.
            if (server != _server) return;
            _roster.ApplyStates(states, fetchStart, losses, UtcNow());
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
        if (_overlays.IsOpen(id)) return true;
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
        var current = _roster.Find(id) ?? radar;
        string name = current.Name ?? id;

        if (!_capabilities.Values.TryGetValue(id, out var cached)
            || cached is not { SpokesPerRevolution: > 0, MaxSpokeLength: > 0 } caps)
        {
            // Another pass is fetching them and enables the radar once
            // they arrive: not a failure yet.
            if (!_capabilities.IsFetching(id))
                ReportStartFailure(id, $"Radar {name}: waiting for capabilities", userInitiated);
            return false;
        }

        var cfg = BuildStartConfig(current, caps);
        bool started;
        _overlays.BeginStart(id);
        try { started = await _host.StartOverlayAsync(cfg, ct); }
        catch (RadarOverlayException ex)
        {
            _overlays.Close(id);
            ReportStartFailure(id, $"Radar {name}: overlay failed ({ex.Message})", userInitiated);
            return false;
        }
        finally { _overlays.EndStart(); }
        // Map not ready / no engine attached: not running; the next pass
        // retries.
        if (!started)
        {
            _overlays.Close(id);
            return false;
        }
        // The helm unticked while the start was in flight.
        if (IsUserDisabled(id))
        {
            await _host.StopOverlayAsync(id, ct);
            _overlays.Close(id);
            return false;
        }
        _overlays.Open(id, cfg.Range, cfg.AntennaOffset);
        _failureToasted.Remove(id);
        return true;
    }

    // The installation-time bearing alignment is not among it: mayara sends
    // it to the radar firmware, which shifts its azimuth output before the
    // spoke leaves the antenna, so the wire angle is already corrected and
    // adding it again would double-count it. The helm-side trim
    // (RadarBearingCorrectionDeg) reaches the chart on its own, for residual
    // fine-tune.
    private RadarOverlayStartConfig BuildStartConfig(RadarInfo radar, RadarCapabilities caps) => new(
        RadarId: radar.Id,
        SpokeDataUrl: SpokeUrl(radar),
        SpokesPerRevolution: caps.SpokesPerRevolution,
        // Only the length may be capped (see RadarOverlayLimits); the chart
        // refuses a spoke count it cannot hold.
        MaxSpokeLength: Math.Min(caps.MaxSpokeLength, RadarOverlayLimits.MaxSpokeLength),
        Range: radar.Range ?? RadarOverlayLimits.DefaultRangeMetres,
        Legend: caps.Legend,
        Opacity: OverlayOpacity,
        UseWireBearing: _settings.RadarUseWireBearing,
        HasSparseSpokes: caps.HasSparseSpokes,
        ClutterFilter: _settings.RadarClutterFilter,
        AntennaOffset: OffsetOf(radar) ?? default);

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
        if (string.IsNullOrEmpty(radarId) || !_overlays.IsOpen(radarId)) return;
        await _host.StopOverlayAsync(radarId, ct);
        _overlays.Close(radarId);
    }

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
        foreach (var r in _roster.Radars)
        {
            // A radar that stopped asking for an overlay ends its failure
            // episode: a failed start after the next transmit toasts again.
            if (r.Status is not null && !RadarStatus.IsTransmitting(r.Status)) _failureToasted.Remove(r.Id);
            var action = RadarOverlayAutoToggle.Decide(
                status: r.Status,
                overlayOn: _overlays.IsOpen(r.Id),
                userDisabled: IsUserDisabled(r.Id));
            switch (action)
            {
                case RadarOverlayAction.Enable: (IsUserEnabled(r.Id) ? ticked : enables).Add(r); break;
                case RadarOverlayAction.Disable: await DisableAsync(r.Id, ct); break;
            }
        }
        foreach (var r in ticked) await EnableAsync(r, userInitiated: false, ct);
        if (enables.Count == 0) return;
        var groupsShown = _overlays.Ids.Select(RadarGroup.KeyOf).ToHashSet(StringComparer.Ordinal);
        // The helm turned a transmitting range off: that is the helm's
        // choice for this antenna's picture, so its other range doesn't
        // open in its place.
        foreach (var r in _roster.Radars)
        {
            if (IsUserDisabled(r.Id) && RadarStatus.IsTransmitting(r.Status)) groupsShown.Add(RadarGroup.KeyOf(r.Id));
        }
        // The roster is sorted by id, so the first candidate of a group is
        // its lowest id. Only an overlay that opened claims the group: a
        // range whose start failed leaves it to the next one.
        foreach (var r in enables)
        {
            string group = RadarGroup.KeyOf(r.Id);
            if (groupsShown.Contains(group)) continue;
            if (await EnableAsync(r, userInitiated: false, ct)) groupsShown.Add(group);
        }
    }

    /// <summary>Forward range and antenna offset changes for any active
    /// overlay. Skips values unchanged since the last push. A push the
    /// chart didn't take is repeated on the next pass.</summary>
    private async Task PushUpdatesAsync(CancellationToken ct)
    {
        foreach (var r in _roster.Radars)
        {
            if (r.Range is int range && _overlays.LacksRange(r.Id, range)
                && await _host.UpdateRangeAsync(r.Id, range, ct)) _overlays.SetRange(r.Id, range);
            if (OffsetOf(r) is { } offset && _overlays.LacksOffset(r.Id, offset)
                && await _host.UpdateAntennaOffsetAsync(r.Id, offset, ct)) _overlays.SetOffset(r.Id, offset);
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
        foreach (var id in _overlays.Ids)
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
        new(_roster.Radars, _overlays.Ids, _capabilities.Values, _overlays.StreamStates, _serverVersion, _unsupportedServer);

    private void RaiseChangedSince(ViewSnapshot before)
    {
        bool changed = !_roster.Radars.SequenceEqual(before.Radars, ReferenceEqualityComparer.Instance)
            || !ReferenceEquals(_overlays.Ids, before.Enabled)
            || !ReferenceEquals(_capabilities.Values, before.Capabilities)
            || !ReferenceEquals(_overlays.StreamStates, before.StreamStates)
            || _serverVersion != before.ServerVersion
            || _unsupportedServer != before.Unsupported;
        if (changed) RaiseChanged();
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    /// <summary>The public views at the start of a pass; see
    /// <see cref="RaiseChangedSince"/>.</summary>
    private readonly record struct ViewSnapshot(
        IReadOnlyList<RadarInfo> Radars,
        IReadOnlySet<string> Enabled,
        IReadOnlyDictionary<string, RadarCapabilities?> Capabilities,
        IReadOnlyDictionary<string, RadarStreamState> StreamStates,
        string? ServerVersion,
        bool Unsupported);
}

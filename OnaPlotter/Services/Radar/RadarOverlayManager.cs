using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// Owns the radar overlay's session state (the device list with live
/// status and range, the per-radar capabilities cache, which overlays
/// are currently being painted, the user's sticky-off preferences, the
/// last range pushed to the JS layer, the spoke-stream state the JS
/// layer reports) and the orchestration that ties them together. The
/// page is a thin wiring layer that injects this manager, starts it and
/// forwards UI callbacks into it.
/// <para><b>Where live state comes from.</b> The Signal K stream
/// (<see cref="RadarStateStore"/>, fed by <c>radars.*.controls.power|range</c>)
/// is primary: a Transmit pressed on another display reaches the
/// auto-toggle within the subscription period. <c>GET /radars</c> (with
/// each radar's <c>/state</c>) seeds the list, and the poll loop started
/// by <see cref="Start"/> falls back to REST while the stream has carried
/// no radar value for <see cref="StreamLiveWindow"/>.</para>
/// <para><b>Ordering.</b> Every pass that changes state (list applied,
/// stream change, poll result, user toggle) runs under one gate, so an
/// untick can't interleave with an enable that is awaiting the JS layer.
/// REST reads happen outside the gate and carry a sequence number taken
/// before the read; a result older than one already applied is dropped.</para>
/// <para><b>Lifecycle.</b> Singleton: session-only preferences (sticky
/// off, range cache) are cleared on reload by design; nothing here
/// belongs in IAppSettings. The collections behind the public views are
/// replaced on every mutation (Blazor parameter change detection is
/// reference equality).</para>
/// </summary>
public sealed class RadarOverlayManager
{
    /// <summary>REST poll period while the stream is quiet.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    /// <summary>A radar value from the stream within this window means
    /// the stream is carrying radar state and REST polling pauses.</summary>
    public static readonly TimeSpan StreamLiveWindow = TimeSpan.FromSeconds(30);

    /// <summary>While polling, the whole list is re-read when it is older
    /// than this (a radar may have appeared); otherwise only each radar's
    /// <c>/state</c>.</summary>
    public static readonly TimeSpan ListMaxAge = TimeSpan.FromSeconds(60);

    /// <summary>Minimum spacing of capability fetches for one radar whose
    /// last fetch failed or came back provisional.</summary>
    public static readonly TimeSpan CapabilitiesRetrySpacing = TimeSpan.FromSeconds(5);

    /// <summary>Delay before re-reading the list after the stream named a
    /// radar the list doesn't have; coalesces a burst of its values.</summary>
    public static readonly TimeSpan DiscoveryDelay = TimeSpan.FromSeconds(2);

    // The overlay's canvas opacity. 0.50 keeps the chart underneath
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
    private readonly ITokenStore? _tokens;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _seq;
    private int _lastAppliedSeq;
    private DateTime? _listFailedAt;
    private DateTime? _lastListUtc;

    private List<RadarInfo> _radars = [];
    private Dictionary<string, RadarCapabilities?> _capabilities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _capsFailedAt = new(StringComparer.Ordinal);
    private HashSet<string> _enabled = new(StringComparer.Ordinal);
    private HashSet<string> _userDisabled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _lastRange = new(StringComparer.Ordinal);
    private Dictionary<string, string> _streamStates = new(StringComparer.Ordinal);

    private string? _serverVersion;
    private bool _unsupportedServer;
    private bool _unsupportedToastShown;

    private CancellationTokenSource? _loopCts;
    private bool _discoveryPending;

    public IReadOnlyList<RadarInfo> Radars => _radars;
    public IReadOnlyDictionary<string, RadarCapabilities?> Capabilities => _capabilities;
    public IReadOnlySet<string> EnabledRadarIds => _enabled;

    /// <summary>Last spoke-stream state the JS layer reported per radar
    /// (<see cref="SpokeStreamState"/>). Empty for overlays that haven't
    /// reported; cleared when an overlay stops.</summary>
    public IReadOnlyDictionary<string, string> SpokeStreamStates => _streamStates;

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

    public RadarOverlayManager(IRadarApi radarApi, IRadarOverlayHost host,
                               ISignalKBaseUrl baseUrl, IMapDisplaySettings settings,
                               RadarStateStore store, TimeProvider time,
                               ILogger<RadarOverlayManager> logger,
                               ITokenStore? tokens = null)
    {
        _radarApi = radarApi;
        _host = host;
        _baseUrl = baseUrl;
        _settings = settings;
        _store = store;
        _time = time;
        _logger = logger;
        _tokens = tokens;
    }

    // --- public entry points -------------------------------------------

    /// <summary>Starts following live radar state for the page's
    /// lifetime: the REST poll fallback loop, the stream store's change
    /// event and the host's spoke-stream reports. Stops when
    /// <paramref name="pageCt"/> is cancelled. Calling it again replaces
    /// the previous run.</summary>
    public void Start(CancellationToken pageCt)
    {
        StopFollowing();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(pageCt);
        _loopCts = cts;
        _store.OnChanged += HandleStoreChanged;
        _host.SpokeStreamStateChanged += HandleSpokeStreamState;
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
    /// <c>/state</c>) and applies it. A failed read keeps the radars
    /// and overlays as they are.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        int seq = ++_seq;
        var fetchStart = UtcNow();
        var list = await _radarApi.GetAllAsync(ct);
        await ApplyListAsync(list, seq, fetchStart, ct);
    }

    /// <summary>Applies a radar list read elsewhere (null = the read
    /// failed). Folds capability prefetch, auto-toggle and range push
    /// into one pass so every path that learns the list behaves the
    /// same.</summary>
    public Task OnRadarListUpdatedAsync(RadarList? list, CancellationToken ct = default) =>
        ApplyListAsync(list, ++_seq, UtcNow(), ct);

    /// <summary>User-clicked the layer checkbox. Updates the sticky
    /// preference so the next auto-toggle pass respects the deliberate
    /// choice, then delegates to the same Enable / Disable internals
    /// the auto pass uses so all paths take exactly one code route
    /// into the host.</summary>
    public async Task OnUserToggleAsync(RadarInfo radar, bool enabled, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radar.Id)) return;
        // The preference changes before waiting for the gate so an
        // enable that is awaiting the JS layer sees the untick as soon
        // as it resumes.
        SetUserDisabled(radar.Id, !enabled);
        await _gate.WaitAsync(ct);
        try
        {
            if (enabled) await EnableAsync(radar, ct);
            else await DisableAsync(radar.Id, ct);
        }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    /// <summary>Visible state for tests / page bindings: has the user
    /// explicitly turned this overlay off in this session?</summary>
    public bool IsUserDisabled(string radarId) => _userDisabled.Contains(radarId);

    /// <summary>Map.razor calls this after handing a freshly-loaded JS
    /// module to the host (page remount on nav back). The page disposed
    /// the old module, so any overlays the manager still believes are
    /// running are actually gone from the browser. Forget the JS-side
    /// memory (enabled set, range cache, stream states) so the next pass
    /// re-issues <c>StartOverlayAsync</c> against the new module.
    /// Sticky-off preferences and the capabilities cache survive: the
    /// first is a session-level UI choice; the second is spec-stable per
    /// radar.
    /// <para>Does NOT call <c>StopOverlayAsync</c> on the forgotten ids -
    /// the old module is already disposed, and calling stop on the new
    /// module would target overlays that aren't open there.</para></summary>
    public void OnHostModuleReplaced()
    {
        _enabled = new HashSet<string>(StringComparer.Ordinal);
        _lastRange.Clear();
        _streamStates = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    // --- list / live-state application (gate held inside) --------------

    private async Task ApplyListAsync(RadarList? list, int seq, DateTime fetchStart, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (seq < _lastAppliedSeq) return;   // a newer read already landed
            _lastAppliedSeq = seq;
            var now = UtcNow();
            if (list is null)
            {
                // Flaky read: keep every radar and overlay; the poll
                // loop retries the list.
                _listFailedAt = now;
                return;
            }
            _listFailedAt = null;
            _lastListUtc = now;

            await ApplyVersionAsync(list, ct);

            var radars = list.Radars
                .OrderBy(r => r.Id ?? "", StringComparer.Ordinal)
                .Select(r => MergeStreamState(r, fetchStart))
                .ToList();
            // Sorted by id so the layers panel renders the radars in a
            // stable order: servers return the dict / array in no fixed
            // order, and reordering the rows under the helm's finger as
            // they tap is bad UX.
            _radars = radars;
            await PruneMissingAsync(ct);
            await EnsureCapabilitiesAsync(ct);
            await ApplyAutoToggleAsync(ct);
            await PushRangeUpdatesAsync(ct);
        }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    // A stream value newer than the REST read's start is fresher than
    // what REST returned; an older one only fills a field REST left
    // unknown.
    private RadarInfo MergeStreamState(RadarInfo radar, DateTime fetchStart)
    {
        if (string.IsNullOrEmpty(radar.Id) || !_store.Entries.TryGetValue(radar.Id, out var live))
            return radar;
        bool streamNewer = live.UpdatedUtc >= fetchStart;
        string? status = live.Status is not null && (streamNewer || radar.Status is null) ? live.Status : radar.Status;
        int? range = live.Range is not null && (streamNewer || radar.Range is null) ? live.Range : radar.Range;
        return status == radar.Status && range == radar.Range ? radar : radar.WithLive(status, range);
    }

    private async Task ApplyVersionAsync(RadarList list, CancellationToken ct)
    {
        _serverVersion = list.Version;
        // No radars, no verdict: a server without any radar must not
        // toast about the radar overlay.
        bool unsupported = list.Radars.Count > 0 && !RadarApiVersion.IsSupported(list.Version);
        _unsupportedServer = unsupported;
        if (!unsupported) return;
        if (!_unsupportedToastShown)
        {
            _unsupportedToastShown = true;
            OnError?.Invoke(
                $"Radar overlay needs signalk-server Radar API {RadarApiVersion.Minimum}+ " +
                $"(server reports {list.Version ?? "no version"})");
        }
        foreach (var id in _enabled.ToArray()) await DisableAsync(id, ct);
    }

    // A radar the list no longer names is gone: stop its overlay and
    // forget everything cached for it except the helm's sticky-off.
    private async Task PruneMissingAsync(CancellationToken ct)
    {
        var known = _radars.Select(r => r.Id).Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _enabled.Where(id => !known.Contains(id)).ToArray())
            await DisableAsync(id, ct);
        var goneCaps = _capabilities.Keys.Where(id => !known.Contains(id)).ToArray();
        if (goneCaps.Length > 0)
        {
            var next = new Dictionary<string, RadarCapabilities?>(_capabilities, StringComparer.Ordinal);
            foreach (var id in goneCaps) next.Remove(id);
            _capabilities = next;
        }
        foreach (var id in _capsFailedAt.Keys.Where(id => !known.Contains(id)).ToArray()) _capsFailedAt.Remove(id);
        foreach (var id in _lastRange.Keys.Where(id => !known.Contains(id)).ToArray()) _lastRange.Remove(id);
    }

    private void HandleStoreChanged() => _ = OnLiveStateChangedAsync();

    private async Task OnLiveStateChangedAsync()
    {
        var ct = _loopCts?.Token ?? CancellationToken.None;
        bool unknownRadar;
        try
        {
            await _gate.WaitAsync(ct);
            try
            {
                var entries = _store.Entries;
                unknownRadar = entries.Keys.Any(id => !_radars.Any(r => r.Id == id));
                ApplyLiveFields(id => entries.TryGetValue(id, out var e) ? (e.Status, e.Range) : null);
                await ApplyAutoToggleAsync(ct);
                await PushRangeUpdatesAsync(ct);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            _logger.LogWarning("Radar live-state update failed: {Message}", ex.Message);
            return;
        }
        RaiseChanged();
        // The stream names a radar the list doesn't: one that powered
        // up after the list was read. Only once a list has been applied;
        // before that the page's first read picks it up.
        if (unknownRadar && _lastAppliedSeq > 0) ScheduleDiscovery();
    }

    /// <summary>Replaces the status / range of every radar the lookup
    /// knows (a null field keeps the current value). Publishes a new
    /// list only when something changed.</summary>
    private void ApplyLiveFields(Func<string, (string? Status, int? Range)?> lookup)
    {
        bool changed = false;
        var next = new List<RadarInfo>(_radars.Count);
        foreach (var r in _radars)
        {
            if (!string.IsNullOrEmpty(r.Id) && lookup(r.Id) is { } live)
            {
                string? status = live.Status ?? r.Status;
                int? range = live.Range ?? r.Range;
                if (status != r.Status || range != r.Range)
                {
                    next.Add(r.WithLive(status, range));
                    changed = true;
                    continue;
                }
            }
            next.Add(r);
        }
        if (changed) _radars = next;
    }

    private void ScheduleDiscovery()
    {
        if (_discoveryPending || _loopCts is not { IsCancellationRequested: false } cts) return;
        _discoveryPending = true;
        _ = DiscoverAsync(cts.Token);
    }

    private async Task DiscoverAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(DiscoveryDelay, _time, ct);
            _discoveryPending = false;
            await RefreshAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning("Radar list re-read for a new radar failed: {Message}", ex.Message);
        }
        finally { _discoveryPending = false; }
    }

    private void HandleSpokeStreamState(string radarId, string state)
    {
        if (string.IsNullOrEmpty(radarId) || string.IsNullOrEmpty(state)) return;
        if (_streamStates.TryGetValue(radarId, out var prev) && prev == state) return;
        _streamStates = new Dictionary<string, string>(_streamStates, StringComparer.Ordinal)
        {
            [radarId] = state,
        };
        RaiseChanged();
    }

    // --- REST poll fallback ---------------------------------------------

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, _time, ct);
                await PollOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // One failed pass must not end the fallback for the
                // session; the next tick tries again.
                _logger.LogWarning("Radar state poll failed: {Message}", ex.Message);
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var now = UtcNow();
        bool listOld = _listFailedAt is not null || _lastListUtc is not DateTime listed || now - listed > ListMaxAge;
        // The stream knows a radar the list lacks without a value change
        // to announce it (a provider restart dropped it from the list
        // while the stream kept its last values): re-read the list now
        // and then, live stream or not.
        if (listOld && _lastAppliedSeq > 0 && _store.Entries.Keys.Any(id => !_radars.Any(r => r.Id == id)))
        {
            await RefreshAsync(ct);
            return;
        }
        // Nothing to follow: no radar listed and no failed read to retry.
        if (_radars.Count == 0 && _listFailedAt is null) return;
        if (_store.IsLive(StreamLiveWindow)) return;
        if (listOld)
        {
            await RefreshAsync(ct);
            return;
        }
        await PollStatesAsync(ct);
    }

    private async Task PollStatesAsync(CancellationToken ct)
    {
        int seq = ++_seq;
        var fetchStart = UtcNow();
        var ids = _radars.Select(r => r.Id).Where(id => !string.IsNullOrEmpty(id)).ToArray();
        var states = await Task.WhenAll(ids.Select(async id => (Id: id, State: await _radarApi.GetStateAsync(id, ct))));

        await _gate.WaitAsync(ct);
        try
        {
            if (seq < _lastAppliedSeq) return;
            _lastAppliedSeq = seq;
            var byId = states.Where(s => s.State is not null)
                             .ToDictionary(s => s.Id, s => s.State!, StringComparer.Ordinal);
            ApplyLiveFields(id => byId.TryGetValue(id, out var s) ? (s.Status, s.Range) : null);
            // The stream may have spoken while the reads were in flight.
            var entries = _store.Entries;
            ApplyLiveFields(id => entries.TryGetValue(id, out var e) && e.UpdatedUtc >= fetchStart
                ? (e.Status, e.Range)
                : null);
            await ApplyAutoToggleAsync(ct);
            await PushRangeUpdatesAsync(ct);
        }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    // --- overlay control (gate held by the caller) ----------------------

    /// <summary>Open the overlay canvas + spoke WS for one radar.
    /// Idempotent. Never starts without real capabilities: the canvas
    /// and the spoke geometry come from them.</summary>
    private async Task EnableAsync(RadarInfo radar, CancellationToken ct)
    {
        string id = radar.Id;
        if (string.IsNullOrEmpty(id)) return;
        if (_unsupportedServer || _enabled.Contains(id) || _userDisabled.Contains(id)) return;
        // The caller's entry may be a component's stale copy; the live
        // fields of the published one are current.
        var current = _radars.FirstOrDefault(r => r.Id == id) ?? radar;
        string name = current.Name ?? id;

        var caps = await UsableCapabilitiesAsync(id, ct);
        if (caps is null)
        {
            OnError?.Invoke($"Radar {name}: waiting for capabilities");
            return;
        }

        // Clamp server-supplied geometry: the JS layer allocates canvas
        // memory from it, so an absurd value from a buggy plugin would
        // crash the tab.
        int spokes = RadarOverlayLimits.ClampSpokesPerRevolution(caps.SpokesPerRevolution);
        int maxLen = RadarOverlayLimits.ClampSpokeLength(caps.MaxSpokeLength);
        int range = current.Range ?? RadarOverlayLimits.DefaultRangeMetres;

        // Installation-time bearing alignment is NOT read from /controls
        // and threaded into the overlay: mayara sends bearingAlignment to
        // the radar firmware, which shifts its azimuth output before the
        // spoke leaves the antenna, so the wire angle is already
        // corrected. Adding it again client-side would double-count it.
        // The helm-side trim (RadarBearingCorrectionDeg) is a separate
        // JS path for residual fine-tune.

        var cfg = new RadarOverlayStartConfig(
            RadarId: id,
            SpokeDataUrl: SpokeUrl(current),
            SpokesPerRevolution: spokes,
            MaxSpokeLength: maxLen,
            Range: range,
            Legend: caps.Legend,
            Opacity: OverlayOpacity,
            UseWireBearing: _settings.RadarUseWireBearing,
            HasSparseSpokes: caps.HasSparseSpokes);

        bool started;
        try { started = await _host.StartOverlayAsync(cfg, ct); }
        catch (RadarOverlayException ex)
        {
            OnError?.Invoke($"Radar {name}: overlay failed ({ex.Message})");
            return;
        }
        // Map not ready / module not wired: not running; the next pass
        // retries.
        if (!started) return;
        // The helm unticked while the start was in flight.
        if (_userDisabled.Contains(id))
        {
            await _host.StopOverlayAsync(id, ct);
            return;
        }
        _enabled = new HashSet<string>(_enabled, StringComparer.Ordinal) { id };
        // The JS layer already has this range from the start config.
        _lastRange[id] = range;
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
        string? token = _tokens is { IsValid: true } t ? t.Token : null;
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
        if (string.IsNullOrEmpty(radarId)) return;
        if (!_enabled.Contains(radarId)) return;
        await _host.StopOverlayAsync(radarId, ct);
        var next = new HashSet<string>(_enabled, StringComparer.Ordinal);
        next.Remove(radarId);
        _enabled = next;
        _lastRange.Remove(radarId);
        if (_streamStates.ContainsKey(radarId))
        {
            var states = new Dictionary<string, string>(_streamStates, StringComparer.Ordinal);
            states.Remove(radarId);
            _streamStates = states;
        }
    }

    /// <summary>Capabilities with a usable geometry for
    /// <paramref name="radarId"/>, fetching them now when the cache has
    /// none and the retry spacing allows; null when there are none
    /// yet.</summary>
    private async Task<RadarCapabilities?> UsableCapabilitiesAsync(string radarId, CancellationToken ct)
    {
        if (_capabilities.TryGetValue(radarId, out var cached) && HasGeometry(cached)) return cached;
        if (!MayFetchCapabilities(radarId)) return null;
        var fetched = await FetchCapabilitiesAsync(radarId, ct);
        RecordCapabilities([(radarId, fetched)]);
        return HasGeometry(fetched) ? fetched : null;
    }

    /// <summary>Fetch capabilities for every listed radar without usable
    /// ones: none cached, or a provisional body (the provider answered
    /// before it knew the radar). A failure is not cached; it is retried
    /// on a later pass, at most every
    /// <see cref="CapabilitiesRetrySpacing"/>.</summary>
    private async Task EnsureCapabilitiesAsync(CancellationToken ct)
    {
        var fetched = new List<(string Id, RadarCapabilities? Caps)>();
        foreach (var r in _radars)
        {
            if (string.IsNullOrEmpty(r.Id)) continue;
            if (_capabilities.TryGetValue(r.Id, out var caps) && caps is not null && !IsProvisional(caps)) continue;
            if (!MayFetchCapabilities(r.Id)) continue;
            fetched.Add((r.Id, await FetchCapabilitiesAsync(r.Id, ct)));
        }
        RecordCapabilities(fetched);
    }

    private async Task<RadarCapabilities?> FetchCapabilitiesAsync(string radarId, CancellationToken ct)
    {
        try { return await _radarApi.GetCapabilitiesAsync(radarId, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning("Radar {RadarId} capabilities fetch failed: {Message}", radarId, ex.Message);
            return null;
        }
    }

    private bool MayFetchCapabilities(string radarId) =>
        !_capsFailedAt.TryGetValue(radarId, out var failedAt) || UtcNow() - failedAt >= CapabilitiesRetrySpacing;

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
        !HasGeometry(caps)
        || caps.MaxRange <= 0
        || (caps.SupportedRanges.Length == 0
            && !(caps.Controls is not null
                 && caps.Controls.TryGetValue("range", out var range)
                 && range.ValidValues is { Length: > 0 }));

    private static bool HasGeometry(RadarCapabilities? caps) =>
        caps is { SpokesPerRevolution: > 0, MaxSpokeLength: > 0 };

    /// <summary>Turn the overlay on for any radar that started
    /// transmitting (unless the user has stickily disabled it), and tear
    /// it down for any radar in standby / off. The per-radar rule lives
    /// in <see cref="RadarOverlayAutoToggle"/>. On top of it, one overlay
    /// per physical radar (<see cref="RadarGroup"/>): of a dual-range
    /// radar's entries only the lowest id is auto-enabled, and none while
    /// the group already shows one. A manual tick still opens the
    /// second.</summary>
    private async Task ApplyAutoToggleAsync(CancellationToken ct)
    {
        var enables = new List<RadarInfo>();
        foreach (var r in _radars)
        {
            if (string.IsNullOrEmpty(r.Id)) continue;
            var action = RadarOverlayAutoToggle.Decide(
                status: r.Status,
                overlayOn: _enabled.Contains(r.Id),
                userDisabled: _userDisabled.Contains(r.Id));
            switch (action)
            {
                case RadarOverlayAction.Enable: enables.Add(r); break;
                case RadarOverlayAction.Disable: await DisableAsync(r.Id, ct); break;
            }
        }
        if (enables.Count == 0) return;
        var groupsShown = _enabled.Select(RadarGroup.KeyOf).ToHashSet(StringComparer.Ordinal);
        // _radars is sorted by id, so the first candidate of a group is
        // its lowest id.
        foreach (var r in enables)
        {
            if (!groupsShown.Add(RadarGroup.KeyOf(r.Id))) continue;
            await EnableAsync(r, ct);
        }
    }

    /// <summary>Forward range changes for any active overlay. Skips
    /// radars whose range is unchanged since the last push - the JS
    /// layer recomputes its bounds + reposition on every range update
    /// and we don't want to thrash that on every poll.</summary>
    private async Task PushRangeUpdatesAsync(CancellationToken ct)
    {
        foreach (var r in _radars)
        {
            if (string.IsNullOrEmpty(r.Id) || r.Range is not int range) continue;
            if (!_enabled.Contains(r.Id)) continue;
            if (_lastRange.TryGetValue(r.Id, out var prev) && prev == range) continue;
            _lastRange[r.Id] = range;
            await _host.UpdateRangeAsync(r.Id, range, ct);
        }
    }

    // --- helpers ---------------------------------------------------------

    private void SetUserDisabled(string radarId, bool disabled)
    {
        if (_userDisabled.Contains(radarId) == disabled) return;
        var next = new HashSet<string>(_userDisabled, StringComparer.Ordinal);
        if (disabled) next.Add(radarId);
        else next.Remove(radarId);
        _userDisabled = next;
    }

    private void Unsubscribe()
    {
        _store.OnChanged -= HandleStoreChanged;
        _host.SpokeStreamStateChanged -= HandleSpokeStreamState;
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

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}

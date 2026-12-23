using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// Integration tests for the manager's orchestration loop - the glue
/// between <see cref="RadarOverlayAutoToggle.Decide"/>, the host
/// (Start/Stop/UpdateRange), and the per-radar capability cache.
/// The pure decision rule has its own unit tests; these pin the
/// behaviour that emerges across multiple polls (sticky-off survives
/// a transmit -> standby -> transmit cycle, idempotency on repeat
/// calls, range diff suppression).
///
/// Uses hand-rolled fakes for the host + radar API so no JS interop
/// or HTTP round-trip happens. Test assertions inspect the captured
/// host calls.
/// </summary>
public class RadarOverlayManagerTests
{
    // --- fakes --------------------------------------------------------

    private sealed class FakeHost : IRadarOverlayHost
    {
        public List<RadarOverlayStartConfig> Started { get; } = [];
        public List<string> Stopped { get; } = [];
        public List<(string id, int range)> Ranges { get; } = [];

        /// <summary>When set, StartOverlayAsync throws on next call -
        /// drives the "host failed; manager surfaces toast" path.</summary>
        public Exception? NextStartError { get; set; }

        /// <summary>What StartOverlayAsync reports: false = map not
        /// ready, nothing opened.</summary>
        public bool StartResult { get; set; } = true;

        /// <summary>The host's reason it can open no overlay (a chart
        /// engine without radar); null for a host that can.</summary>
        public string? Unavailable { get; set; }

        /// <summary>When set, StartOverlayAsync awaits it after recording
        /// the call - holds an enable "in flight".</summary>
        public Task? StartGate { get; set; }

        /// <summary>Runs inside StartOverlayAsync, as the JS layer
        /// reporting "connecting" while the overlay opens.</summary>
        public Action<string>? DuringStart { get; set; }

        public event Action<string, string>? SpokeStreamStateChanged;

        public void RaiseStreamState(string radarId, string state) =>
            SpokeStreamStateChanged?.Invoke(radarId, state);

        public bool HasStreamStateSubscribers => SpokeStreamStateChanged is not null;

        public async Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
        {
            if (NextStartError is not null)
            {
                var e = NextStartError;
                NextStartError = null;
                throw e;
            }
            Started.Add(cfg);
            DuringStart?.Invoke(cfg.RadarId);
            if (StartGate is not null) await StartGate;
            return StartResult;
        }

        public Task StopOverlayAsync(string radarId, CancellationToken ct = default)
        {
            Stopped.Add(radarId);
            return Task.CompletedTask;
        }

        /// <summary>What UpdateRangeAsync reports: false = the JS layer
        /// didn't take the range.</summary>
        public bool RangeResult { get; set; } = true;

        public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default)
        {
            Ranges.Add((radarId, range));
            return Task.FromResult(RangeResult);
        }
    }

    private sealed class FakeRadarApi : IRadarApi
    {
        /// <summary>Per-radar capabilities; a radar without an entry
        /// gets <see cref="FullCaps"/>, an entry of null is a failed
        /// fetch.</summary>
        public Dictionary<string, RadarCapabilities?> CapsByRadar { get; } = [];
        public Dictionary<string, RadarLiveState?> States { get; } = [];
        public int CapabilityFetches { get; private set; }
        public int GetAllCalls { get; private set; }
        public int StateCalls { get; private set; }

        /// <summary>Answers GetAllAsync; defaults to an empty list.</summary>
        public Func<Task<RadarList?>> GetAll { get; set; } = () => Task.FromResult<RadarList?>(List());

        /// <summary>When set, answers GetStateAsync instead of
        /// <see cref="States"/>.</summary>
        public Func<string, Task<RadarLiveState?>>? GetState { get; set; }

        /// <summary>When set, GetCapabilitiesAsync awaits it before
        /// answering - holds a capability fetch "in flight".</summary>
        public Task? CapsGate { get; set; }

        public Task<RadarList?> GetAllAsync(CancellationToken ct = default)
        {
            GetAllCalls++;
            return GetAll();
        }

        public Task<RadarLiveState?> GetStateAsync(string radarId, CancellationToken ct = default)
        {
            StateCalls++;
            if (GetState is not null) return GetState(radarId);
            return Task.FromResult(States.TryGetValue(radarId, out var s) ? s : null);
        }

        public async Task<RadarCapabilities?> GetCapabilitiesAsync(string radarId, CancellationToken ct = default)
        {
            CapabilityFetches++;
            if (CapsGate is not null) await CapsGate;
            return CapsByRadar.TryGetValue(radarId, out var c) ? c : FullCaps();
        }

        public Task<ApiResult> SetControlAsync(string radarId, string controlId, ControlValue value, CancellationToken ct = default) =>
            Task.FromResult(ApiResult.Ok);
    }

    private sealed class FakeBaseUrl : ISignalKBaseUrl
    {
        public string BaseUrl => "https://test.local:443";
        public Uri StreamUri(string subscribe = "none") => new("wss://test.local:443/signalk/v1/stream");
        public event Action? OnBaseUrlChanged { add { } remove { } }
        public string Combine(string path) => BaseUrl + path;
    }

    private sealed class FakeTokens(string? token) : ITokenStore
    {
        public string? Token { get; private set; } = token;
        public DateTime? ExpiresAtUtc => Token is null ? null : DateTime.MaxValue;
        public bool IsValid => Token is not null;
        public event Action? OnTokenChanged;
        public bool HasSubscribers => OnTokenChanged is not null;

        /// <summary>A re-login: a new token, announced.</summary>
        public void Replace(string? next)
        {
            Token = next;
            OnTokenChanged?.Invoke();
        }

        public Task SetAsync(string t, DateTime expiresAtUtc, bool persist, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>A HALO-like radar's capabilities: real geometry and a
    /// range list.</summary>
    private static RadarCapabilities FullCaps() => new()
    {
        SpokesPerRevolution = 2048,
        MaxSpokeLength = 1024,
        MaxRange = 24000,
        MinRange = 50,
        SupportedRanges = [500, 1000, 1852, 3704],
    };

    private static RadarList List(params RadarInfo[] radars) => new("3.4.0", radars);

    private static RadarInfo Radar(string id, string? status = "transmit", int? range = 1852, string? spokeUrl = null) => new()
    {
        Id = id,
        Name = $"R-{id}",
        Status = status,
        Range = range,
        SpokeDataUrl = spokeUrl,
    };

    private sealed class Rig
    {
        public required RadarOverlayManager Mgr { get; init; }
        public required FakeHost Host { get; init; }
        public required FakeRadarApi Api { get; init; }
        public required RadarStateStore Store { get; init; }
        public required TimerAwareFakeTimeProvider Time { get; init; }
        public List<string> Errors { get; } = [];
    }

    private static Rig NewRig(FakeSettings? settings = null, ITokenStore? tokens = null)
    {
        var time = new TimerAwareFakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var host = new FakeHost();
        var api = new FakeRadarApi();
        var store = new RadarStateStore(time);
        var mgr = new RadarOverlayManager(api, host, new FakeBaseUrl(), settings ?? new FakeSettings(),
            store, time, NullLogger<RadarOverlayManager>.Instance, tokens);
        var rig = new Rig { Mgr = mgr, Host = host, Api = api, Store = store, Time = time };
        mgr.OnError = rig.Errors.Add;
        return rig;
    }

    private static (RadarOverlayManager mgr, FakeHost host, FakeRadarApi api) NewManager(
        FakeSettings? settings = null)
    {
        var r = NewRig(settings);
        return (r.Mgr, r.Host, r.Api);
    }

    /// <summary>Waits for fire-and-forget work (the store-change
    /// handler) to reach a condition; throws after 10 s real time. The
    /// 1 ms delay only yields between checks; nothing waits on it.</summary>
    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not reached");
            await Task.Delay(1);
        }
    }

    /// <summary>Runs the poll loop's next pass: waits for its timer (the
    /// <paramref name="timerNumber"/>-th created), advances one interval
    /// and waits until the pass armed the next one.</summary>
    private static async Task PollTick(Rig r, int timerNumber)
    {
        await r.Time.AdvanceWhenArmedAsync(timerNumber, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(timerNumber + 1);
    }

    // --- integration -------------------------------------------------

    [Test]
    public async Task Transmitting_Radar_Auto_Enables_Overlay_On_First_Poll()
    {
        // Helm hits Transmit on the radar; on the next radar-list refresh
        // the overlay should auto-open without a second click. Verifies
        // the loop end-to-end (Decide -> EnableAsync -> host.StartOverlayAsync).
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));

        await Assert.That(host.Started.Count).IsEqualTo(1);
        await Assert.That(host.Started[0].RadarId).IsEqualTo("r1");
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsTrue();
    }

    [Test]
    public async Task Enable_Defaults_UseWireBearing_False()
    {
        // The helm-opt-in flag flows from IMapDisplaySettings through
        // RadarOverlayManager into the host's start config. Default is
        // off so non-conforming providers (Mayara without HS sensor)
        // don't poison the overlay with bow-relative bearings on a
        // fresh install.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));

        await Assert.That(host.Started.Count).IsEqualTo(1);
        await Assert.That(host.Started[0].UseWireBearing).IsFalse();
    }

    [Test]
    public async Task Enable_Forwards_UseWireBearing_From_Settings()
    {
        // Helm has flipped the opt-in. New overlays start with the
        // wire-bearing path active so a provider that does emit
        // true-north bearings gets the slightly cheaper paint loop.
        var settings = new FakeSettings { RadarUseWireBearing = true };
        var (mgr, host, _) = NewManager(settings);
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));

        await Assert.That(host.Started[0].UseWireBearing).IsTrue();
    }

    [Test]
    public async Task Standby_Tears_Down_Active_Overlay_On_Next_Poll()
    {
        // Symmetric: a radar that was transmitting goes to standby; the
        // empty-canvas overlay gets torn down so we don't reconnect-
        // loop on a no-data WebSocket.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby")));

        await Assert.That(host.Stopped).IsEquivalentTo(["r1"]);
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsFalse();
    }

    [Test]
    public async Task Sticky_Off_Survives_Standby_Transmit_Cycle()
    {
        // The whole point of the sticky-off bit. After a deliberate
        // untick, a transmit -> standby -> transmit cycle must NOT
        // re-enable the overlay; the user has to re-tick to clear
        // the preference.
        var (mgr, host, _) = NewManager();

        // Initial transmit auto-enables.
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await Assert.That(host.Started.Count).IsEqualTo(1);

        // User unticks while transmitting.
        await mgr.OnUserToggleAsync(Radar("r1", "transmit"), enabled: false);
        await Assert.That(host.Stopped).IsEquivalentTo(["r1"]);
        await Assert.That(mgr.IsUserDisabled("r1")).IsTrue();

        // Cycle the radar through standby and back to transmit. The
        // overlay must STAY off because of the sticky preference.
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby")));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await Assert.That(host.Started.Count).IsEqualTo(1);   // no new start
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsFalse();
    }

    [Test]
    public async Task Re_Tick_Clears_Sticky_Off_And_Re_Enables()
    {
        // Counterpart: re-ticking the layer checkbox clears the sticky
        // bit so future auto-toggle passes work again.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await mgr.OnUserToggleAsync(Radar("r1", "transmit"), enabled: false);
        await mgr.OnUserToggleAsync(Radar("r1", "transmit"), enabled: true);

        await Assert.That(mgr.IsUserDisabled("r1")).IsFalse();
        await Assert.That(host.Started.Count).IsEqualTo(2);   // initial + re-enable
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsTrue();
    }

    [Test]
    public async Task Multi_Radar_Independent_State_Per_Id()
    {
        // Two radars in transmit; user disables one. Other stays on.
        // Pins that the per-radar sticky bit is independent.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("a", "transmit"), Radar("b", "transmit")));
        await Assert.That(host.Started.Count).IsEqualTo(2);

        await mgr.OnUserToggleAsync(Radar("a", "transmit"), enabled: false);
        await Assert.That(mgr.EnabledRadarIds.Contains("a")).IsFalse();
        await Assert.That(mgr.EnabledRadarIds.Contains("b")).IsTrue();
    }

    [Test]
    public async Task Range_Update_Pushed_Only_When_Changed()
    {
        // The JS layer recomputes bounds + reposition on every range
        // update; pushing on every poll would thrash. PushRange must
        // diff per radar against the last-known value.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit", range: 1852)));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit", range: 1852)));  // unchanged
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit", range: 3704)));  // changed

        await Assert.That(host.Ranges.Count).IsEqualTo(1);
        await Assert.That(host.Ranges[0]).IsEqualTo(("r1", 3704));
    }

    [Test]
    public async Task Range_Update_Skipped_When_Overlay_Off()
    {
        // No reason to push range updates to an overlay that isn't
        // open; the JS layer wouldn't know what to do with them.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby", range: 1852)));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby", range: 3704)));

        await Assert.That(host.Ranges).IsEmpty();
    }

    // --- idempotency -------------------------------------------------

    [Test]
    public async Task EnableAsync_Idempotent_Across_Repeated_Polls()
    {
        // The auto-toggle pass runs every poll; if Enable wasn't
        // idempotent we'd open a new WebSocket every cycle, leaking
        // resources and confusing the JS layer's per-radar registry.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));

        await Assert.That(host.Started.Count).IsEqualTo(1);
    }

    [Test]
    public async Task DisableAsync_Idempotent_Across_Repeated_Polls()
    {
        // Symmetric: a radar that was never transmitting (so overlay
        // never on) shouldn't trigger Stop calls.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby")));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby")));

        await Assert.That(host.Stopped).IsEmpty();
    }

    [Test]
    public async Task Capability_Fetched_At_Most_Once_Per_Radar_When_The_Fetch_Succeeds()
    {
        // Capabilities are spec-stable per radar; once a real body is
        // cached the prefetch must skip the id so the polling path
        // doesn't hammer the server.
        var (mgr, _, api) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1"), Radar("r2")));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1"), Radar("r2")));
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1"), Radar("r2")));

        await Assert.That(api.CapabilityFetches).IsEqualTo(2);
    }

    // --- start failure surfaces via OnError --------------------------

    [Test]
    public async Task Start_Failure_Surfaces_Via_OnError_Callback()
    {
        // RadarOverlayException from the host must reach OnError so
        // the page can toast it. Crucially the manager must NOT mark
        // the radar as enabled in that case - otherwise idempotency
        // would block re-enable attempts.
        var (mgr, host, _) = NewManager();
        var errors = new List<string>();
        mgr.OnError = errors.Add;
        host.NextStartError = new RadarOverlayException("boom");

        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));

        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(errors[0]).Contains("boom");
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsFalse();
    }

    [Test]
    public async Task Unreadable_Status_Keeps_A_Running_Overlay()
    {
        // The helm opens the Layers panel on flaky wifi: the list
        // arrives but the radar's /state read fails, so its status is
        // null. The radar picture must stay up rather than vanish
        // until the next refresh.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await mgr.OnRadarListUpdatedAsync(List(new RadarInfo { Id = "r1", Name = "R-r1" }));

        await Assert.That(host.Started.Count).IsEqualTo(1);
        await Assert.That(host.Stopped.Count).IsEqualTo(0);
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsTrue();
    }

    // --- spoke URL guard --------------------------------------------

    [Test]
    public async Task Radar_Without_SpokeDataUrl_Opens_Conventional_Spokes_Socket()
    {
        // Radar API 3.4.0 list entries carry no URL; the overlay must
        // open the conventional /radars/{id}/spokes socket on our own
        // origin, the only path signalk-server streams spokes on.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("nav0231A", "transmit")));

        await Assert.That(host.Started.Count).IsEqualTo(1);
        await Assert.That(host.Started[0].SpokeDataUrl)
            .IsEqualTo("wss://test.local/signalk/v2/api/vessels/self/radars/nav0231A/spokes");
    }

    [Test]
    public async Task Cross_Origin_SpokeDataUrl_Falls_Back_To_Same_Origin_Builder()
    {
        // A hostile / misconfigured plugin shipping spokeDataUrl that
        // points at another host gets rejected; the canonical SK-
        // proxied URL is used instead so the browser only opens
        // WebSockets back at our own origin.
        var (mgr, host, _) = NewManager();
        var hostile = Radar("r1", "transmit", spokeUrl: "wss://attacker.example.com/x");
        await mgr.OnRadarListUpdatedAsync(List(hostile));

        await Assert.That(host.Started.Count).IsEqualTo(1);
        await Assert.That(host.Started[0].SpokeDataUrl).Contains("test.local");
        await Assert.That(host.Started[0].SpokeDataUrl).DoesNotContain("attacker");
    }

    [Test]
    public async Task Same_Origin_SpokeDataUrl_Honoured()
    {
        var (mgr, host, _) = NewManager();
        var ok = Radar("r1", "transmit",
            spokeUrl: "wss://test.local:443/signalk/v2/api/vessels/self/radars/r1/spokes");
        await mgr.OnRadarListUpdatedAsync(List(ok));

        await Assert.That(host.Started.Count).IsEqualTo(1);
        await Assert.That(host.Started[0].SpokeDataUrl).IsEqualTo(ok.SpokeDataUrl);
    }

    // --- stable layer order ------------------------------------------

    [Test]
    public async Task Radars_Sorted_By_Id_So_Layer_Order_Is_Stable()
    {
        // Mayara has been observed shipping [B, A] then [A, B] across
        // calls; reordering the rows under the helm's finger as they
        // tap is bad UX. Pin alphabetical ordinal sort.
        var (mgr, _, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("b"), Radar("a"), Radar("c")));

        var ids = mgr.Radars.Select(r => r.Id).ToList();
        await Assert.That(ids).IsEquivalentTo(["a", "b", "c"]);
    }

    [Test]
    public async Task Sort_Is_Stable_Across_Repeated_Polls_With_Reordered_Server_Response()
    {
        // Same set, different server order on each poll. Manager
        // output stays identical so Blazor doesn't re-shuffle the
        // rendered rows.
        var (mgr, _, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("nav0231B"), Radar("nav0231A")));
        var first = mgr.Radars.Select(r => r.Id).ToList();
        await mgr.OnRadarListUpdatedAsync(List(Radar("nav0231A"), Radar("nav0231B")));
        var second = mgr.Radars.Select(r => r.Id).ToList();

        await Assert.That(first).IsEquivalentTo(second);
        await Assert.That(first).IsEquivalentTo(["nav0231A", "nav0231B"]);
    }

    // --- reference-equality drives child re-render -------------------

    [Test]
    public async Task EnabledRadarIds_Reference_Changes_When_Set_Mutates()
    {
        // Blazor's child-component change detection is reference-
        // equality on parameter values. When the manager mutated the
        // backing HashSet in-place, LayersPanel kept showing stale
        // checkbox state until the user closed and reopened the
        // panel (forcing a remount). Pin that the property returns a
        // different reference after a mutation so re-render fires.
        var (mgr, _, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby")));

        var refBefore = mgr.EnabledRadarIds;

        // User-toggle on a standby radar adds it to enabled (the
        // host call goes through; the standby status doesn't block
        // a manual enable).
        await mgr.OnUserToggleAsync(Radar("r1", "standby"), enabled: true);

        var refAfter = mgr.EnabledRadarIds;
        await Assert.That(ReferenceEquals(refBefore, refAfter)).IsFalse();
        await Assert.That(refAfter.Contains("r1")).IsTrue();
    }

    [Test]
    public async Task EnabledRadarIds_Reference_Changes_On_Auto_Enable()
    {
        // Same pin for the auto-toggle path - arguably the more
        // important case because helms typically hit Transmit
        // (auto-enable) rather than the layer checkbox (user-toggle).
        var (mgr, _, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby")));
        var refBefore = mgr.EnabledRadarIds;

        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));

        var refAfter = mgr.EnabledRadarIds;
        await Assert.That(ReferenceEquals(refBefore, refAfter)).IsFalse();
        await Assert.That(refAfter.Contains("r1")).IsTrue();
    }

    [Test]
    public async Task Capabilities_Reference_Changes_When_New_Caps_Cached()
    {
        // Same reference-equality concern for the dropdown's range
        // options binding. After a poll that learns about a new
        // radar, Capabilities must surface as a new reference so
        // RadarsSection re-renders with the actual validValues.
        var (mgr, _, api) = NewManager();
        api.CapsByRadar["r1"] = new RadarCapabilities
        {
            SupportedRanges = [500, 1000],
        };
        var refBefore = mgr.Capabilities;
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1")));
        var refAfter = mgr.Capabilities;

        await Assert.That(ReferenceEquals(refBefore, refAfter)).IsFalse();
        await Assert.That(refAfter.ContainsKey("r1")).IsTrue();
    }

    [Test]
    public async Task List_Read_That_Brings_Nothing_New_Raises_No_OnChanged()
    {
        // OnChanged re-renders the whole chart page; the Layers panel
        // re-reads the list on every open.
        var (mgr, _, _) = NewManager();
        int changes = 0;
        mgr.OnChanged += () => changes++;
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby")));
        await Assert.That(changes).IsEqualTo(1);
        var entry = mgr.Radars[0];

        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "standby")));
        await Assert.That(changes).IsEqualTo(1);
        await Assert.That(ReferenceEquals(mgr.Radars[0], entry)).IsTrue();

        var renamed = Radar("r1", "standby");
        renamed.Name = "Mast radar";
        await mgr.OnRadarListUpdatedAsync(List(renamed));
        await Assert.That(changes).IsEqualTo(2);
        await Assert.That(mgr.Radars[0].Name).IsEqualTo("Mast radar");
    }

    [Test]
    public async Task List_Read_That_Changes_Only_The_Version_Raises_OnChanged()
    {
        // The Paths page title follows ServerVersion.
        var (mgr, _, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(new RadarList("3.4.0", [Radar("r1", "standby")]));
        int changes = 0;
        mgr.OnChanged += () => changes++;

        await mgr.OnRadarListUpdatedAsync(new RadarList("3.4.1", [Radar("r1", "standby")]));

        await Assert.That(changes).IsEqualTo(1);
    }

    [Test]
    public async Task Unchanged_State_Poll_Raises_No_OnChanged()
    {
        // Pre-relay plugin: /state is polled every 10 s; a poll that reads
        // what is already shown must not re-render the chart page.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby", range: 1852)));
        r.Api.States["nav1"] = new RadarLiveState("standby", 1852);
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        int changes = 0;
        r.Mgr.OnChanged += () => changes++;

        await PollTick(r, 1);
        await Assert.That(r.Api.StateCalls).IsEqualTo(1);
        await Assert.That(changes).IsEqualTo(0);

        r.Api.States["nav1"] = new RadarLiveState("standby", 3704);
        await PollTick(r, 2);
        await Assert.That(changes).IsEqualTo(1);
        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(3704);
        page.Cancel();
    }

    // --- nav-away / nav-back: host module replaced ------------------

    [Test]
    public async Task OnHostModuleReplaced_Clears_Enabled_So_Next_Poll_Restarts_Overlay()
    {
        // Guards against a blank radar overlay: navigate Map -> SailSteer ->
        // Map. The page disposes its JS module and mounts a new one,
        // but the singleton manager still thinks the radar is "on" -
        // EnableAsync's idempotency guard then skips startRadarOverlay
        // on the new module, leaving the canvas blank even though the
        // layers-panel checkbox shows on. The reset call must clear
        // the JS-side memory so the next OnRadarListUpdatedAsync
        // re-issues StartOverlayAsync against the new module.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await Assert.That(host.Started.Count).IsEqualTo(1);

        // Simulate Map.razor disposing + remounting with a new module.
        mgr.OnHostModuleReplaced();
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsFalse();

        // Same radar, still transmitting - new poll should re-enable.
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await Assert.That(host.Started.Count).IsEqualTo(2);
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsTrue();
    }

    [Test]
    public async Task OnHostModuleReplaced_Does_Not_Call_Stop_On_Old_Module()
    {
        // The old JS module is already disposed by the page; calling
        // Stop on its ids would just be noise (and against the new
        // module would also be wrong - it doesn't know those overlays).
        // The reset must drop the enabled set silently, not via Disable.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        host.Stopped.Clear();

        mgr.OnHostModuleReplaced();

        await Assert.That(host.Stopped).IsEmpty();
    }

    [Test]
    public async Task OnHostModuleReplaced_Preserves_UserDisabled_Sticky()
    {
        // The sticky-off preference is the user's deliberate choice
        // for the session. A page nav must not silently re-enable an
        // overlay the helm turned off; sticky survives the JS reset.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await mgr.OnUserToggleAsync(Radar("r1", "transmit"), enabled: false);
        await Assert.That(mgr.IsUserDisabled("r1")).IsTrue();

        mgr.OnHostModuleReplaced();

        await Assert.That(mgr.IsUserDisabled("r1")).IsTrue();
        // Next poll must NOT re-enable.
        host.Started.Clear();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await Assert.That(host.Started).IsEmpty();
        await Assert.That(mgr.EnabledRadarIds.Contains("r1")).IsFalse();
    }

    [Test]
    public async Task OnHostModuleReplaced_Preserves_Capabilities_Cache()
    {
        // Capabilities are spec-stable per radar. A page nav doesn't
        // invalidate them; the reset should keep the cache to avoid
        // a needless re-fetch on the new module's first poll.
        var (mgr, _, api) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));
        await Assert.That(api.CapabilityFetches).IsEqualTo(1);

        mgr.OnHostModuleReplaced();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit")));

        await Assert.That(api.CapabilityFetches).IsEqualTo(1);
        await Assert.That(mgr.Capabilities.ContainsKey("r1")).IsTrue();
    }

    [Test]
    public async Task OnHostModuleReplaced_Resets_Range_Cache_So_Range_Repushed()
    {
        // PushRangeUpdates skips ids whose range matches _lastRange;
        // after a JS reset the new module knows no ranges, so the
        // diff cache must clear too or the first post-reset range
        // change would be suppressed.
        var (mgr, host, _) = NewManager();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit", range: 1852)));

        mgr.OnHostModuleReplaced();
        // Re-enable via the next poll (same range).
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit", range: 1852)));
        // The Start call seeds the new last-range to 1852; assert by
        // pushing a different range and confirming it's forwarded.
        host.Ranges.Clear();
        await mgr.OnRadarListUpdatedAsync(List(Radar("r1", "transmit", range: 3704)));
        await Assert.That(host.Ranges).IsEquivalentTo([("r1", 3704)]);
    }

    // --- live state from the stream -------------------------------------

    [Test]
    public async Task Stream_Power_Drives_The_Overlay_Without_Rest()
    {
        // Transmit pressed on another MFD: power=2 on the stream opens
        // the overlay with no list re-read; warming keeps it; standby
        // closes it.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Store.ApplyPower("nav1", 2);
        await WaitUntil(() => r.Mgr.EnabledRadarIds.Contains("nav1"));
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");

        r.Store.ApplyPower("nav1", 3);
        await WaitUntil(() => r.Mgr.Radars[0].Status == "warming");
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();

        r.Store.ApplyPower("nav1", 1);
        await WaitUntil(() => !r.Mgr.EnabledRadarIds.Contains("nav1"));

        await Assert.That(r.Host.Started.Count).IsEqualTo(1);
        await Assert.That(r.Host.Stopped).IsEquivalentTo(["nav1"]);
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(0);
        page.Cancel();
    }

    [Test]
    public async Task Stream_Changes_Raise_OnChanged()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: "standby")));
        int changes = 0;
        r.Mgr.OnChanged += () => changes++;
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Store.ApplyRange("nav1", 3704);
        await WaitUntil(() => changes > 0);

        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(3704);
        page.Cancel();
    }

    [Test]
    public async Task Stream_Range_Pushed_Once_And_Not_Overwritten_By_An_Older_Rest_Read()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "transmit", range: 1852)));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Store.ApplyRange("nav1", 3704);
        r.Store.ApplyRange("nav1", 3704);   // repeat: no second push
        await WaitUntil(() => r.Host.Ranges.Count == 1);

        // A list read that started before the helm stepped the range
        // again answers with the range it saw then.
        var restAnswer = new TaskCompletionSource<RadarList?>();
        r.Api.GetAll = () => restAnswer.Task;
        var refresh = r.Mgr.RefreshAsync();
        r.Time.Advance(TimeSpan.FromSeconds(1));
        r.Store.ApplyRange("nav1", 5556);
        await WaitUntil(() => r.Host.Ranges.Count == 2);
        restAnswer.SetResult(List(Radar("nav1", "transmit", range: 1852)));
        await refresh;

        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(5556);
        await Assert.That(r.Host.Ranges).IsEquivalentTo([("nav1", 3704), ("nav1", 5556)]);
        page.Cancel();
    }

    [Test]
    public async Task Older_Stream_Value_Fills_Only_What_Rest_Left_Unknown()
    {
        // The stream spoke a while ago; a newer REST read wins where it
        // has a value and the stream fills a status /state couldn't read.
        var r = NewRig();
        r.Store.ApplyPower("a", 2);
        r.Store.ApplyRange("a", 3704);
        r.Store.ApplyPower("b", 2);
        r.Time.Advance(TimeSpan.FromMinutes(1));

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("a", "standby", 926), Radar("b", status: null, range: null)));

        var a = r.Mgr.Radars.Single(x => x.Id == "a");
        var b = r.Mgr.Radars.Single(x => x.Id == "b");
        await Assert.That(a.Status).IsEqualTo("standby");
        await Assert.That(a.Range).IsEqualTo(926);
        await Assert.That(b.Status).IsEqualTo("transmit");
    }

    [Test]
    public async Task Stream_Names_An_Unlisted_Radar_List_Reread_After_Delay()
    {
        // A radar powered up after the page read the list: its first
        // stream values trigger one list re-read, coalesced.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: "standby")));
        r.Api.GetAll = () => Task.FromResult<RadarList?>(List(Radar("nav1", status: "standby"), Radar("nav2", status: null)));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);   // timer 1: poll loop

        r.Store.ApplyPower("nav2", 2);
        r.Store.ApplyRange("nav2", 1852);
        await r.Time.AdvanceWhenArmedAsync(2, RadarOverlayManager.DiscoveryDelay);
        await WaitUntil(() => r.Mgr.Radars.Count == 2);

        await Assert.That(r.Api.GetAllCalls).IsEqualTo(1);
        await Assert.That(r.Mgr.Radars.Single(x => x.Id == "nav2").Status).IsEqualTo("transmit");
        await WaitUntil(() => r.Mgr.EnabledRadarIds.Contains("nav2"));
        page.Cancel();
    }

    [Test]
    public async Task Cancelled_Page_Stops_Following_The_Stream()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        await Assert.That(r.Host.HasStreamStateSubscribers).IsTrue();

        page.Cancel();
        // Unsubscribed synchronously by the cancellation: a value after it
        // reaches no handler, so nothing can start.
        await Assert.That(r.Store.ChangeSubscriberCount).IsEqualTo(0);
        await Assert.That(r.Host.HasStreamStateSubscribers).IsFalse();
        r.Store.ApplyPower("nav1", 2);

        await Assert.That(r.Host.Started).IsEmpty();
    }

    [Test]
    public async Task Start_Twice_Follows_Once()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: "standby")));
        int changes = 0;
        r.Mgr.OnChanged += () => changes++;
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        r.Mgr.Start(first.Token);
        r.Mgr.Start(second.Token);

        // One subscription each, not two: the first run was replaced.
        await Assert.That(r.Store.ChangeSubscriberCount).IsEqualTo(1);
        r.Store.ApplyRange("nav1", 926);
        await WaitUntil(() => changes > 0);
        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(926);

        // The replaced run's cancellation leaves the current one alone.
        first.Cancel();
        await Assert.That(r.Store.ChangeSubscriberCount).IsEqualTo(1);
        second.Cancel();
        await Assert.That(r.Store.ChangeSubscriberCount).IsEqualTo(0);
    }

    // --- spoke-stream state from the JS layer ---------------------------

    [Test]
    public async Task Spoke_Stream_State_Recorded_Replaced_And_Cleared()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        var before = r.Mgr.SpokeStreamStates;

        r.Host.RaiseStreamState("nav1", SpokeStreamState.Live);
        var live = r.Mgr.SpokeStreamStates;
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Stale);

        await Assert.That(ReferenceEquals(before, live)).IsFalse();
        await Assert.That(live["nav1"]).IsEqualTo("live");
        await Assert.That(r.Mgr.SpokeStreamStates["nav1"]).IsEqualTo("stale");

        // Overlay closed: its stream state goes with it, and the "closed"
        // the JS layer reports while tearing it down is not recorded.
        await r.Mgr.OnUserToggleAsync(Radar("nav1"), enabled: false);
        await Assert.That(r.Mgr.SpokeStreamStates.ContainsKey("nav1")).IsFalse();
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Closed);
        await Assert.That(r.Mgr.SpokeStreamStates).IsEmpty();

        await r.Mgr.OnUserToggleAsync(Radar("nav1"), enabled: true);
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Live);
        r.Mgr.OnHostModuleReplaced();
        await Assert.That(r.Mgr.SpokeStreamStates).IsEmpty();
        page.Cancel();
    }

    // --- flaky list reads -----------------------------------------------

    [Test]
    public async Task Failed_List_Read_Keeps_Radars_And_Overlays()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await r.Mgr.OnRadarListUpdatedAsync(null);

        await Assert.That(r.Mgr.Radars.Select(x => x.Id)).IsEquivalentTo(["nav1"]);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        await Assert.That(r.Host.Stopped).IsEmpty();
    }

    [Test]
    public async Task Radar_Missing_From_A_Good_List_Is_Pruned()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("a"), Radar("b")));
        await r.Mgr.OnUserToggleAsync(Radar("b"), enabled: false);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("b")));
        // One read without it is not enough: a provider restart answers
        // with a short list for a few seconds.
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("a")).IsTrue();
        await Assert.That(r.Mgr.Radars.Select(x => x.Id)).IsEquivalentTo(["a", "b"]);

        r.Time.Advance(RadarOverlayManager.PruneAfter);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("b")));

        await Assert.That(r.Host.Stopped).Contains("a");
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("a")).IsFalse();
        await Assert.That(r.Mgr.Capabilities.ContainsKey("a")).IsFalse();
        await Assert.That(r.Mgr.Capabilities.ContainsKey("b")).IsTrue();
        // The helm's sticky-off survives the prune.
        await Assert.That(r.Mgr.IsUserDisabled("b")).IsTrue();
    }

    [Test]
    public async Task Prune_Grace_Counts_Between_List_Reads_Not_Slow_Passes()
    {
        // Two reads 9 s apart both lack radar a; the second pass then
        // waits 2 s on radar b's capability fetch before it applies. The
        // reads were less than PruneAfter apart, so a stays.
        var r = NewRig();
        r.Api.CapsByRadar["b"] = null;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("a"), Radar("b", "standby")));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("b", "standby")));

        r.Time.Advance(TimeSpan.FromSeconds(9));
        r.Api.CapsByRadar.Remove("b");
        var capsAnswer = new TaskCompletionSource();
        r.Api.CapsGate = capsAnswer.Task;
        r.Api.GetAll = () => Task.FromResult<RadarList?>(List(Radar("b", "standby")));
        var pass = r.Mgr.RefreshAsync();
        r.Time.Advance(TimeSpan.FromSeconds(2));
        capsAnswer.SetResult();
        await pass;

        await Assert.That(r.Api.CapabilityFetches).IsEqualTo(3);   // a, b failed, b held
        await Assert.That(r.Host.Stopped).IsEmpty();
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("a")).IsTrue();
        await Assert.That(r.Mgr.Radars.Select(x => x.Id)).IsEquivalentTo(["a", "b"]);
    }

    [Test]
    public async Task Overlapping_Refreshes_Follow_The_Newer_Read()
    {
        // Two list reads in flight; the older answers last. Its stale
        // "standby" must not tear down the overlay the newer read opened.
        var r = NewRig();
        var older = new TaskCompletionSource<RadarList?>();
        var newer = new TaskCompletionSource<RadarList?>();
        var answers = new Queue<TaskCompletionSource<RadarList?>>([older, newer]);
        r.Api.GetAll = () => answers.Dequeue().Task;

        var first = r.Mgr.RefreshAsync();
        var second = r.Mgr.RefreshAsync();
        newer.SetResult(List(Radar("nav1", "transmit", 3704)));
        await second;
        older.SetResult(List(Radar("nav1", "standby", 926)));
        await first;

        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(3704);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        await Assert.That(r.Host.Stopped).IsEmpty();
    }

    // --- capabilities ----------------------------------------------------

    [Test]
    public async Task Failed_Capabilities_Are_Not_Cached_And_Retried_After_Spacing()
    {
        var r = NewRig();
        r.Api.CapsByRadar["nav1"] = null;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        await Assert.That(r.Mgr.Capabilities.ContainsKey("nav1")).IsFalse();

        // Within the spacing: no refetch.
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        await Assert.That(r.Api.CapabilityFetches).IsEqualTo(1);

        r.Api.CapsByRadar.Remove("nav1");
        r.Time.Advance(RadarOverlayManager.CapabilitiesRetrySpacing);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));

        await Assert.That(r.Api.CapabilityFetches).IsEqualTo(2);
        await Assert.That(r.Mgr.Capabilities["nav1"]!.SpokesPerRevolution).IsEqualTo(2048);
    }

    [Test]
    public async Task Overlay_Never_Starts_Without_Capabilities()
    {
        // No guessed geometry: the start waits for real capabilities and
        // tells the helm once per attempt.
        var r = NewRig();
        r.Api.CapsByRadar["nav1"] = null;

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "transmit")));

        await Assert.That(r.Host.Started).IsEmpty();
        await Assert.That(r.Errors).IsEquivalentTo(["Radar R-nav1: waiting for capabilities"]);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsFalse();

        // Capabilities come good: the next pass after the spacing starts it.
        r.Api.CapsByRadar.Remove("nav1");
        r.Time.Advance(RadarOverlayManager.CapabilitiesRetrySpacing);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "transmit")));

        await Assert.That(r.Host.Started.Count).IsEqualTo(1);
        await Assert.That(r.Host.Started[0].SpokesPerRevolution).IsEqualTo(2048);
        await Assert.That(r.Host.Started[0].MaxSpokeLength).IsEqualTo(1024);
    }

    [Test]
    public async Task Manual_Tick_Fetches_Missing_Capabilities_Once()
    {
        var r = NewRig();
        r.Api.CapsByRadar["nav1"] = null;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        r.Api.CapsByRadar.Remove("nav1");
        r.Time.Advance(RadarOverlayManager.CapabilitiesRetrySpacing);

        await r.Mgr.OnUserToggleAsync(Radar("nav1", "standby"), enabled: true);

        await Assert.That(r.Api.CapabilityFetches).IsEqualTo(2);
        await Assert.That(r.Host.Started.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Provisional_Capabilities_Kept_For_The_Ui_And_Refetched()
    {
        // The provider answered before it knew the radar: zero geometry,
        // no ranges. Kept (the dropdown shows what there is) but fetched
        // again on a later pass.
        var r = NewRig();
        r.Api.CapsByRadar["nav1"] = new RadarCapabilities();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        await Assert.That(r.Mgr.Capabilities.ContainsKey("nav1")).IsTrue();

        r.Api.CapsByRadar.Remove("nav1");
        r.Time.Advance(RadarOverlayManager.CapabilitiesRetrySpacing);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));

        await Assert.That(r.Api.CapabilityFetches).IsEqualTo(2);
        await Assert.That(RadarOverlayManager.IsProvisional(r.Mgr.Capabilities["nav1"]!)).IsFalse();
    }

    [Test]
    public async Task IsProvisional_Rules()
    {
        await Assert.That(RadarOverlayManager.IsProvisional(FullCaps())).IsFalse();
        await Assert.That(RadarOverlayManager.IsProvisional(new RadarCapabilities())).IsTrue();

        var noGeometry = FullCaps();
        noGeometry.SpokesPerRevolution = 0;
        await Assert.That(RadarOverlayManager.IsProvisional(noGeometry)).IsTrue();

        var noLength = FullCaps();
        noLength.MaxSpokeLength = 0;
        await Assert.That(RadarOverlayManager.IsProvisional(noLength)).IsTrue();

        var noMaxRange = FullCaps();
        noMaxRange.MaxRange = 0;
        await Assert.That(RadarOverlayManager.IsProvisional(noMaxRange)).IsTrue();

        var noRanges = FullCaps();
        noRanges.SupportedRanges = [];
        await Assert.That(RadarOverlayManager.IsProvisional(noRanges)).IsTrue();

        // A range control's validValues stand in for supportedRanges.
        var rangesFromControl = FullCaps();
        rangesFromControl.SupportedRanges = [];
        rangesFromControl.Controls["range"] = new ControlDefinition { ValidValues = [1852, 3704] };
        await Assert.That(RadarOverlayManager.IsProvisional(rangesFromControl)).IsFalse();
    }

    [Test]
    public async Task Sparse_Spokes_Flag_Flows_From_Capabilities()
    {
        var r = NewRig();
        var caps = FullCaps();
        caps.HasSparseSpokes = true;
        r.Api.CapsByRadar["fur1"] = caps;

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("fur1"), Radar("nav1")));

        await Assert.That(r.Host.Started.Single(c => c.RadarId == "fur1").HasSparseSpokes).IsTrue();
        await Assert.That(r.Host.Started.Single(c => c.RadarId == "nav1").HasSparseSpokes).IsFalse();
    }

    [Test]
    public async Task Geometry_Is_Clamped_Before_It_Reaches_Js()
    {
        var r = NewRig();
        var caps = FullCaps();
        caps.SpokesPerRevolution = 1_000_000;
        caps.MaxSpokeLength = 1;
        r.Api.CapsByRadar["nav1"] = caps;

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await Assert.That(r.Host.Started[0].SpokesPerRevolution).IsEqualTo(RadarOverlayLimits.MaxSpokesPerRevolution);
        await Assert.That(r.Host.Started[0].MaxSpokeLength).IsEqualTo(RadarOverlayLimits.MinSpokeLength);
    }

    [Test]
    public async Task Unknown_Range_Starts_With_The_Default_Canvas_Range()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", range: null)));

        await Assert.That(r.Host.Started[0].Range).IsEqualTo(RadarOverlayLimits.DefaultRangeMetres);
    }

    // --- ordering with the JS layer ---------------------------------------

    [Test]
    public async Task Untick_During_In_Flight_Enable_Ends_Stopped()
    {
        var r = NewRig();
        var jsAnswer = new TaskCompletionSource();
        r.Host.StartGate = jsAnswer.Task;

        var autoEnable = r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        var untick = r.Mgr.OnUserToggleAsync(Radar("nav1"), enabled: false);
        await Assert.That(untick.IsCompleted).IsFalse();   // waits behind the enable
        jsAnswer.SetResult();
        await autoEnable;
        await untick;

        await Assert.That(r.Host.Started.Count).IsEqualTo(1);
        await Assert.That(r.Host.Stopped).IsEquivalentTo(["nav1"]);
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
    }

    [Test]
    public async Task Start_Reporting_Not_Ready_Is_Not_Recorded_And_Retried()
    {
        // The map isn't up yet: JS answers false. The overlay must not be
        // counted as running, or the next pass would skip it.
        var r = NewRig();
        r.Host.StartResult = false;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();

        r.Host.StartResult = true;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await Assert.That(r.Host.Started.Count).IsEqualTo(2);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
    }

    // --- a chart engine without radar -----------------------------------------

    private static Rig NoRadarEngineRig(List<string> warnings)
    {
        var r = NewRig();
        r.Host.StartResult = false;
        r.Host.Unavailable = "Radar is not on this chart engine yet";
        r.Mgr.OnWarning = warnings.Add;
        return r;
    }

    [Test]
    public async Task An_Engine_Without_Radar_Is_Retried_Toasted_Once_And_Shown_On_The_Chip()
    {
        var warnings = new List<string>();
        var r = NoRadarEngineRig(warnings);

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav2")));
        var statesAfterFirst = r.Mgr.SpokeStreamStates;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav2")));

        // Retried on every pass, as for a map that is not ready.
        await Assert.That(r.Host.Started.Count(c => c.RadarId == "nav1")).IsEqualTo(2);
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
        // One warning toast for the session, no error toast at all.
        await Assert.That(warnings).IsEquivalentTo(["Radar is not on this chart engine yet"]);
        await Assert.That(r.Errors).IsEmpty();
        // The chip says why, and a repeated pass changes nothing.
        await Assert.That(r.Mgr.SpokeStreamStates["nav1"]).IsEqualTo(RadarStreamChip.NoEngineState);
        await Assert.That(r.Mgr.SpokeStreamStates["nav2"]).IsEqualTo(RadarStreamChip.NoEngineState);
        await Assert.That(r.Mgr.SpokeStreamStates).IsSameReferenceAs(statesAfterFirst);
        var chip = RadarStreamChip.ForRadar("nav1", "transmit", r.Mgr.SpokeStreamStates)!;
        await Assert.That(chip.Label).IsEqualTo("NO OVERLAY");
        await Assert.That(chip.Title).Contains(RadarStreamChip.NoEngineTitle);
    }

    [Test]
    public async Task The_No_Overlay_Chip_Goes_With_Standby_An_Untick_Or_Another_Engine()
    {
        var warnings = new List<string>();
        var r = NoRadarEngineRig(warnings);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav2"), Radar("nav3")));

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby"), Radar("nav2"), Radar("nav3")));
        await Assert.That(r.Mgr.SpokeStreamStates.ContainsKey("nav1")).IsFalse();

        await r.Mgr.OnUserToggleAsync(Radar("nav2"), enabled: false);
        await Assert.That(r.Mgr.SpokeStreamStates.ContainsKey("nav2")).IsFalse();

        r.Mgr.OnHostModuleReplaced();
        await Assert.That(r.Mgr.SpokeStreamStates).IsEmpty();
        // Back on the engine without radar: the chip again, no second toast.
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby"), Radar("nav2"), Radar("nav3")));
        await Assert.That(r.Mgr.SpokeStreamStates["nav3"]).IsEqualTo(RadarStreamChip.NoEngineState);
        await Assert.That(warnings.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Pass_Before_The_Page_Listens_Keeps_The_Toast_For_It()
    {
        var r = NewRig();
        r.Host.StartResult = false;
        r.Host.Unavailable = "Radar is not on this chart engine yet";
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        var warnings = new List<string>();
        r.Mgr.OnWarning = warnings.Add;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await Assert.That(warnings.Count).IsEqualTo(1);
    }

    [Test]
    public async Task An_Overlay_That_Opens_Drops_The_No_Overlay_Chip()
    {
        var warnings = new List<string>();
        var r = NoRadarEngineRig(warnings);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        r.Host.Unavailable = null;
        r.Host.StartResult = true;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        await Assert.That(r.Mgr.SpokeStreamStates.ContainsKey("nav1")).IsFalse();
    }

    [Test]
    public async Task A_Host_That_Is_Only_Not_Ready_Shows_No_Chip_And_No_Toast()
    {
        var warnings = new List<string>();
        var r = NewRig();
        r.Mgr.OnWarning = warnings.Add;
        r.Host.StartResult = false;

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await Assert.That(r.Mgr.SpokeStreamStates).IsEmpty();
        await Assert.That(warnings).IsEmpty();
    }

    // --- dual-range --------------------------------------------------------

    [Test]
    public async Task Dual_Range_Auto_Enables_Only_The_Lowest_Id()
    {
        // A dual-range HALO lists nav1A and nav1B; two pictures of one
        // antenna stacked on the chart are unreadable.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1B"), Radar("nav1A")));

        await Assert.That(r.Host.Started.Select(c => c.RadarId)).IsEquivalentTo(["nav1A"]);

        // The helm can still tick the second range.
        await r.Mgr.OnUserToggleAsync(Radar("nav1B"), enabled: true);
        await Assert.That(r.Mgr.EnabledRadarIds).IsEquivalentTo(["nav1A", "nav1B"]);
    }

    [Test]
    public async Task Dual_Range_Second_Range_Takes_Over_When_The_First_Stops()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1A"), Radar("nav1B")));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1A", "standby"), Radar("nav1B")));

        await Assert.That(r.Mgr.EnabledRadarIds).IsEquivalentTo(["nav1B"]);
    }

    [Test]
    public async Task Different_Radars_Both_Auto_Enable()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("garmin1"), Radar("nav1A")));

        await Assert.That(r.Mgr.EnabledRadarIds).IsEquivalentTo(["garmin1", "nav1A"]);
    }

    // --- server version gate ---------------------------------------------

    [Test]
    [Arguments(null)]
    [Arguments("3.3.0")]
    public async Task Old_Or_Unversioned_Server_Lists_Radars_But_Starts_No_Overlay(string? version)
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList(version, [Radar("nav1")]));
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList(version, [Radar("nav1")]));

        await Assert.That(r.Host.Started).IsEmpty();
        await Assert.That(r.Mgr.Radars.Count).IsEqualTo(1);
        await Assert.That(r.Mgr.IsServerUnsupported).IsTrue();
        await Assert.That(r.Errors.Count).IsEqualTo(1);   // once per session, not per read
        await Assert.That(r.Errors[0]).Contains("Radar API 3.4.0+");
        await Assert.That(r.Errors[0]).Contains(version ?? "no version");
    }

    [Test]
    public async Task Tick_On_An_Old_Server_Says_Why_Nothing_Opens()
    {
        // The bootstrap toast is long gone when the helm ticks the radar
        // in Layers; the box springs back, so the reason shows again.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList("3.3.0", [Radar("nav1", "standby")]));
        r.Errors.Clear();

        await r.Mgr.OnUserToggleAsync(Radar("nav1", "standby"), enabled: true);

        await Assert.That(r.Host.Started).IsEmpty();
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
        await Assert.That(r.Errors).IsEquivalentTo(
            ["Radar overlay needs signalk-server Radar API 3.4.0+ (server reports 3.3.0)"]);

        // An automatic pass stays quiet.
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList("3.3.0", [Radar("nav1", "transmit")]));
        await Assert.That(r.Errors.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("3.4.0")]
    [Arguments("3.10.1")]
    public async Task Supported_Server_Starts_Overlays(string version)
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList(version, [Radar("nav1")]));

        await Assert.That(r.Host.Started.Count).IsEqualTo(1);
        await Assert.That(r.Mgr.IsServerUnsupported).IsFalse();
        await Assert.That(r.Mgr.ServerVersion).IsEqualTo(version);
        await Assert.That(r.Errors).IsEmpty();
    }

    [Test]
    public async Task Server_Without_Radars_Never_Warns_About_The_Version()
    {
        // Most boats have no radar: an empty, unversioned answer (a 404)
        // must not toast about the radar overlay.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList(null, []));

        await Assert.That(r.Errors).IsEmpty();
        await Assert.That(r.Mgr.IsServerUnsupported).IsFalse();
    }

    [Test]
    public async Task Downgraded_Server_Closes_Running_Overlays()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList("3.3.0", [Radar("nav1")]));

        await Assert.That(r.Host.Stopped).IsEquivalentTo(["nav1"]);
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
    }

    [Test]
    public async Task Empty_List_Keeps_An_Old_Servers_Retained_Radar_Blocked()
    {
        // A 3.3 server's radar transmits; the next read is a 404 (an
        // empty list without a version). The radar stays published
        // through the prune grace and stays blocked: nothing confirmed a
        // supported server.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList("3.3.0", [Radar("nav1")]));
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList(null, []));

        await Assert.That(r.Mgr.Radars.Count).IsEqualTo(1);
        await Assert.That(r.Host.Started).IsEmpty();
        await Assert.That(r.Mgr.IsServerUnsupported).IsTrue();

        // Once the radar is pruned, a still-empty list warns about nothing.
        r.Time.Advance(RadarOverlayManager.PruneAfter);
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList(null, []));
        await r.Mgr.OnRadarListUpdatedAsync(new RadarList(null, []));

        await Assert.That(r.Mgr.Radars).IsEmpty();
        await Assert.That(r.Mgr.IsServerUnsupported).IsFalse();
        await Assert.That(r.Host.Started).IsEmpty();
    }

    // --- spoke socket auth ------------------------------------------------

    [Test]
    public async Task Session_Token_Rides_On_The_Spoke_Url()
    {
        var r = NewRig(tokens: new FakeTokens("eyJ.a.b"));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"),
            Radar("p1", spokeUrl: "wss://test.local:443/plugin/p1/spokes")));

        await Assert.That(r.Host.Started.Single(c => c.RadarId == "nav1").SpokeDataUrl)
            .IsEqualTo("wss://test.local/signalk/v2/api/vessels/self/radars/nav1/spokes?token=eyJ.a.b");
        await Assert.That(r.Host.Started.Single(c => c.RadarId == "p1").SpokeDataUrl)
            .IsEqualTo("wss://test.local/plugin/p1/spokes?token=eyJ.a.b");
    }

    [Test]
    public async Task No_Valid_Token_No_Token_Query()
    {
        var r = NewRig(tokens: new FakeTokens(null));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await Assert.That(r.Host.Started[0].SpokeDataUrl).DoesNotContain("token=");
    }

    // --- REST poll fallback -------------------------------------------------

    [Test]
    public async Task Quiet_Stream_Polls_State_Every_Interval()
    {
        // Pre-relay plugin or broken relay: the stream carries nothing,
        // so each radar's /state is read every 10 s.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        r.Api.States["nav1"] = new RadarLiveState("transmit", 3704);
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await r.Time.AdvanceWhenArmedAsync(1, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(2);
        await Assert.That(r.Api.StateCalls).IsEqualTo(1);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(3704);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();

        await r.Time.AdvanceWhenArmedAsync(2, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(3);
        await Assert.That(r.Api.StateCalls).IsEqualTo(2);
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(0);
        page.Cancel();
    }

    [Test]
    public async Task Live_Stream_Pauses_Polling()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        r.Store.ApplyRange("nav1", 1852);

        await r.Time.AdvanceWhenArmedAsync(1, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(2);

        await Assert.That(r.Api.StateCalls).IsEqualTo(0);
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(0);
        page.Cancel();
    }

    [Test]
    public async Task Failed_List_Is_Retried_By_The_Poll()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(null);
        r.Api.GetAll = () => Task.FromResult<RadarList?>(List(Radar("nav1")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await r.Time.AdvanceWhenArmedAsync(1, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(2);

        await Assert.That(r.Api.GetAllCalls).IsEqualTo(1);
        await Assert.That(r.Api.StateCalls).IsEqualTo(0);
        await Assert.That(r.Mgr.Radars.Count).IsEqualTo(1);
        page.Cancel();
    }

    [Test]
    public async Task Old_List_Is_Reread_Whole_By_The_Poll()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        r.Time.Advance(RadarOverlayManager.ListMaxAge);
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await r.Time.AdvanceWhenArmedAsync(1, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(2);

        await Assert.That(r.Api.GetAllCalls).IsEqualTo(1);
        await Assert.That(r.Api.StateCalls).IsEqualTo(0);
        page.Cancel();
    }

    [Test]
    public async Task No_Radars_No_Polling()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List());
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await r.Time.AdvanceWhenArmedAsync(1, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(2);

        await Assert.That(r.Api.GetAllCalls).IsEqualTo(0);
        await Assert.That(r.Api.StateCalls).IsEqualTo(0);
        page.Cancel();
    }

    [Test]
    public async Task Failed_State_Read_Keeps_The_Known_Status()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "transmit")));
        r.Api.States["nav1"] = null;
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await r.Time.AdvanceWhenArmedAsync(1, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(2);

        await Assert.That(r.Api.StateCalls).IsEqualTo(1);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        page.Cancel();
    }

    [Test]
    public async Task Radar_Named_By_A_Stream_Value_Newer_Than_The_List_Is_Reread()
    {
        // The list was read before the radar was known; the stream then
        // names it with a value newer than that read (here a repeat of
        // the same value with a newer timestamp). The poll re-reads the
        // list even though the stream covers the radar.
        var r = NewRig();
        r.Store.ApplyPower("nav1", 2);
        await r.Mgr.OnRadarListUpdatedAsync(List());
        r.Api.GetAll = () => Task.FromResult<RadarList?>(List(Radar("nav1", status: null)));
        r.Time.Advance(RadarOverlayManager.ListMaxAge);
        r.Store.ApplyPower("nav1", 2);   // live, unchanged
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await r.Time.AdvanceWhenArmedAsync(1, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(2);

        await Assert.That(r.Api.GetAllCalls).IsEqualTo(1);
        await Assert.That(r.Mgr.Radars.Single().Status).IsEqualTo("transmit");
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        page.Cancel();
    }

    // --- toasts, gate, ordering ---------------------------------------

    [Test]
    public async Task Failed_Start_Toasts_Once_Per_Failure_Episode()
    {
        // A transmitting radar whose capabilities keep failing: every
        // pass retries, but the helm hears about it once until the start
        // succeeds or the radar stops transmitting. A tick always answers.
        var r = NewRig();
        r.Api.CapsByRadar["nav1"] = null;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        r.Time.Advance(RadarOverlayManager.CapabilitiesRetrySpacing);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        await Assert.That(r.Api.CapabilityFetches).IsEqualTo(2);
        await Assert.That(r.Errors.Count).IsEqualTo(1);

        await r.Mgr.OnUserToggleAsync(Radar("nav1"), enabled: true);
        await Assert.That(r.Errors.Count).IsEqualTo(2);

        // Standby ends the episode; the next transmit with failing
        // capabilities toasts again.
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        await Assert.That(r.Errors.Count).IsEqualTo(3);

        // A successful start ends it too.
        r.Api.CapsByRadar.Remove("nav1");
        r.Time.Advance(RadarOverlayManager.CapabilitiesRetrySpacing);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        await Assert.That(r.Errors.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Failed_Js_Start_Toasts_Once_Across_Passes()
    {
        var r = NewRig();
        r.Host.NextStartError = new RadarOverlayException("boom");
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        r.Host.NextStartError = new RadarOverlayException("boom");
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await Assert.That(r.Errors).IsEquivalentTo(["Radar R-nav1: overlay failed (boom)"]);
    }

    [Test]
    public async Task Untick_Is_Not_Held_Up_By_A_Slow_Capability_Fetch()
    {
        // Flaky wifi: the capability fetch hangs. The helm's untick must
        // take effect at once, not after the fetch gives up.
        var r = NewRig();
        var capsAnswer = new TaskCompletionSource();
        r.Api.CapsGate = capsAnswer.Task;

        var listPass = r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        await Assert.That(listPass.IsCompleted).IsFalse();
        await r.Mgr.OnUserToggleAsync(Radar("nav1"), enabled: false).WaitAsync(TimeSpan.FromSeconds(10));

        capsAnswer.SetResult();
        await listPass;
        await Assert.That(r.Host.Started).IsEmpty();
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
    }

    [Test]
    public async Task Stream_Standby_Is_Not_Held_Up_By_Another_Radars_Capability_Fetch()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        var capsAnswer = new TaskCompletionSource();
        r.Api.CapsGate = capsAnswer.Task;
        var listPass = r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav2")));

        r.Store.ApplyPower("nav1", 1);
        await WaitUntil(() => !r.Mgr.EnabledRadarIds.Contains("nav1"));
        await Assert.That(listPass.IsCompleted).IsFalse();

        capsAnswer.SetResult();
        await listPass;
        page.Cancel();
    }

    [Test]
    public async Task Burst_Of_Stream_Values_While_The_Gate_Is_Held_Runs_One_Pass()
    {
        // The helm steps the range four times while another radar's
        // overlay is opening: the queued values coalesce into one pass
        // that reads the latest state.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", range: 463), Radar("nav2", "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        var jsAnswer = new TaskCompletionSource();
        r.Host.StartGate = jsAnswer.Task;
        var tick = r.Mgr.OnUserToggleAsync(Radar("nav2", "standby"), enabled: true);
        int changes = 0;
        r.Mgr.OnChanged += () => changes++;

        foreach (int metres in new[] { 926, 1852, 3704, 5556 }) r.Store.ApplyRange("nav1", metres);
        jsAnswer.SetResult();
        await tick;
        await WaitUntil(() => changes >= 2);

        await Assert.That(changes).IsEqualTo(2);   // the tick's and one stream pass
        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(5556);
        await Assert.That(r.Host.Ranges).IsEquivalentTo([("nav1", 5556)]);
        page.Cancel();
    }

    [Test]
    public async Task Dual_Range_Untick_Of_The_Lowest_Id_Does_Not_Open_The_Other()
    {
        // The helm unticks nav1A: that is the choice for this antenna's
        // picture. nav1B must not pop up in its place on the next pass.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1A"), Radar("nav1B")));
        await r.Mgr.OnUserToggleAsync(Radar("nav1A"), enabled: false);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1A"), Radar("nav1B")));

        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
        await Assert.That(r.Host.Started.Select(c => c.RadarId)).IsEquivalentTo(["nav1A"]);
    }

    [Test]
    public async Task Dual_Range_Falls_Through_When_The_Lowest_Id_Cannot_Start()
    {
        var r = NewRig();
        r.Api.CapsByRadar["nav1A"] = null;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1A"), Radar("nav1B")));

        await Assert.That(r.Mgr.EnabledRadarIds).IsEquivalentTo(["nav1B"]);
    }

    [Test]
    public async Task Another_Radars_Stream_Change_Does_Not_Replay_An_Old_Value()
    {
        // Radar a's last stream value (transmit) is older than the REST
        // read that says standby. A range change on radar b must not
        // re-apply a's old transmit.
        var r = NewRig();
        r.Store.ApplyPower("a", 2);
        r.Time.Advance(TimeSpan.FromMinutes(1));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("a", "standby"), Radar("b", "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Store.ApplyRange("b", 3704);
        await WaitUntil(() => r.Mgr.Radars.Single(x => x.Id == "b").Range == 3704);

        await Assert.That(r.Mgr.Radars.Single(x => x.Id == "a").Status).IsEqualTo("standby");
        await Assert.That(r.Host.Started).IsEmpty();
        page.Cancel();
    }

    [Test]
    public async Task Old_Stream_Value_Does_Not_Fill_For_An_Uncovered_Radar()
    {
        // The stream connection dropped since the radar's last value: a
        // transmit from a minute ago no longer stands in for a /state
        // that can't be read.
        var r = NewRig();
        r.Store.ApplyPower("nav1", 2);
        r.Store.ResetCoverage();
        r.Time.Advance(TimeSpan.FromMinutes(1));

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: null, range: null)));

        await Assert.That(r.Mgr.Radars[0].Status).IsNull();
        await Assert.That(r.Host.Started).IsEmpty();
    }

    [Test]
    public async Task Replayed_Value_Keeps_Its_Age_And_Loses_To_A_Newer_Rest_Read()
    {
        // After a reconnect signalk-server replays its cached values with
        // the timestamp it stamped on receipt. A replayed transmit older
        // than the REST standby must not reopen the overlay.
        var r = NewRig();
        var replayedAt = TestClock.FixedUtcNow;
        r.Time.Advance(TimeSpan.FromMinutes(5));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Store.ApplyPower("nav1", 2, replayedAt);
        // A current value after it: once it shows, the replay was merged.
        r.Store.ApplyRange("nav1", 3704);
        await WaitUntil(() => r.Mgr.Radars[0].Range == 3704);

        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("standby");
        await Assert.That(r.Host.Started).IsEmpty();
        page.Cancel();
    }

    [Test]
    public async Task Start_With_A_Cancelled_Token_Keeps_The_Current_Run()
    {
        // Page 1's setup finished after page 2 started following: its
        // late Start must not take over or stop page 2's run.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        using var page2 = new CancellationTokenSource();
        r.Mgr.Start(page2.Token);
        using var page1 = new CancellationTokenSource();
        page1.Cancel();

        r.Mgr.Start(page1.Token);

        await Assert.That(r.Store.ChangeSubscriberCount).IsEqualTo(1);
        r.Store.ApplyPower("nav1", 2);
        await WaitUntil(() => r.Mgr.EnabledRadarIds.Contains("nav1"));
        page2.Cancel();
    }

    [Test]
    public async Task Slower_List_Read_Is_Not_Dropped_By_A_Later_State_Poll()
    {
        // A list read is in flight when the poll reads /state and lands
        // first. The list still applies (nav2 appears), and nav1 keeps
        // the newer polled status over the list's older one.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        var listAnswer = new TaskCompletionSource<RadarList?>();
        r.Api.GetAll = () => listAnswer.Task;
        var refresh = r.Mgr.RefreshAsync();
        r.Api.States["nav1"] = new RadarLiveState("transmit", 1852);
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await PollTick(r, 1);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        listAnswer.SetResult(List(Radar("nav1", "standby"), Radar("nav2", "standby")));
        await refresh;

        await Assert.That(r.Mgr.Radars.Select(x => x.Id)).IsEquivalentTo(["nav1", "nav2"]);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        page.Cancel();
    }

    [Test]
    public async Task Failed_List_Read_Does_Not_Drop_A_Slower_Good_One()
    {
        var r = NewRig();
        var slow = new TaskCompletionSource<RadarList?>();
        var answers = new Queue<Task<RadarList?>>([slow.Task, Task.FromResult<RadarList?>(null)]);
        r.Api.GetAll = () => answers.Dequeue();

        var first = r.Mgr.RefreshAsync();
        await r.Mgr.RefreshAsync();
        slow.SetResult(List(Radar("nav1")));
        await first;

        await Assert.That(r.Mgr.Radars.Select(x => x.Id)).IsEquivalentTo(["nav1"]);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
    }

    // --- list membership ----------------------------------------------

    [Test]
    public async Task Empty_List_During_A_Provider_Restart_Keeps_The_Overlay_Then_Recovers()
    {
        // The plugin restarts: one read answers an empty list. The overlay
        // stays; a read a poll later that is still empty drops the radar;
        // the list keeps being re-read slowly, so the radar comes back
        // without the helm doing anything (no relay needed).
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        r.Api.GetAll = () => Task.FromResult<RadarList?>(List());
        await r.Mgr.RefreshAsync();
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        await Assert.That(r.Host.Stopped).IsEmpty();

        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        await PollTick(r, 1);   // confirms the miss
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(2);
        await Assert.That(r.Mgr.Radars).IsEmpty();
        await Assert.That(r.Host.Stopped).IsEquivalentTo(["nav1"]);

        r.Api.GetAll = () => Task.FromResult<RadarList?>(List(Radar("nav1")));
        int timer = 2;
        while (r.Api.GetAllCalls < 3)
        {
            if (timer > 20) throw new TimeoutException("list never re-read");
            await PollTick(r, timer++);
        }
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        page.Cancel();
    }

    [Test]
    public async Task Gone_Radar_Known_To_The_Stream_Triggers_No_Repeated_List_Reads()
    {
        // The store keeps a radar the list no longer names. Only a value
        // newer than the last list read re-reads the list, once.
        var r = NewRig();
        r.Store.ApplyPower("ghost", 2);
        r.Time.Advance(TimeSpan.FromSeconds(1));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        r.Store.ApplyRange("nav1", 1852);   // nav1 covered: no /state poll
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await PollTick(r, 1);
        await PollTick(r, 2);
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(0);

        // A fresh value: the radar may be back; one re-read (the
        // discovery delay's, timer 4), and none after it.
        r.Api.GetAll = () => Task.FromResult<RadarList?>(List(Radar("nav1", "standby")));
        r.Store.ApplyPower("ghost", 1);
        await r.Time.AdvanceWhenArmedAsync(4, RadarOverlayManager.PollInterval);
        await r.Time.WaitForTimersCreatedAsync(5);
        await WaitUntil(() => r.Api.GetAllCalls == 1);
        await PollTick(r, 5);
        await PollTick(r, 6);
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(1);
        page.Cancel();
    }

    [Test]
    public async Task Duplicate_Ids_In_The_List_Keep_One_Radar()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav1", "standby")));

        await Assert.That(r.Mgr.Radars.Count).IsEqualTo(1);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        await Assert.That(r.Host.Started.Count).IsEqualTo(1);
    }

    // --- polling ------------------------------------------------------

    [Test]
    public async Task Covered_Radar_Is_Not_Polled_Even_When_Silent()
    {
        // mayara publishes a control only when it changes: a radar that
        // has transmitted for minutes is silent on the stream, and still
        // followed by it.
        var r = NewRig();
        r.Store.ApplyPower("nav1", 2);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: null)));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        for (int timer = 1; timer <= 12; timer++) await PollTick(r, timer);

        await Assert.That(r.Api.StateCalls).IsEqualTo(0);
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(0);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        page.Cancel();
    }

    [Test]
    public async Task Dropped_Stream_Connection_Resumes_Polling()
    {
        var r = NewRig();
        r.Store.ApplyPower("nav1", 2);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        await PollTick(r, 1);
        await Assert.That(r.Api.StateCalls).IsEqualTo(0);

        r.Store.ResetCoverage();
        await PollTick(r, 2);

        await Assert.That(r.Api.StateCalls).IsEqualTo(1);
        page.Cancel();
    }

    [Test]
    public async Task Covered_Radar_Without_A_Status_Is_Polled_Until_Rest_Supplies_It()
    {
        // The page's first /state read failed and the stream's replay
        // named only the range: the radar is covered, but nothing says
        // it transmits, and a steady radar may not publish its power
        // again. /state is read until it answers.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: null, range: null)));
        r.Store.ApplyRange("nav1", 1852);
        r.Api.States["nav1"] = null;
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await PollTick(r, 1);
        await Assert.That(r.Api.StateCalls).IsEqualTo(1);
        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(1852);
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();

        r.Api.States["nav1"] = new RadarLiveState("transmit", 1852);
        await PollTick(r, 2);
        await Assert.That(r.Api.StateCalls).IsEqualTo(2);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();

        // Status and range known: the stream follows it, polling stops.
        await PollTick(r, 3);
        await Assert.That(r.Api.StateCalls).IsEqualTo(2);
        page.Cancel();
    }

    [Test]
    public async Task Covered_Radar_With_Both_Fields_From_The_Replay_Is_Not_Polled()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: null, range: null)));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        r.Store.ApplyPower("nav1", 2);
        r.Store.ApplyRange("nav1", 1852);
        await WaitUntil(() => r.Mgr.Radars[0].Status == "transmit" && r.Mgr.Radars[0].Range == 1852);

        for (int timer = 1; timer <= 3; timer++) await PollTick(r, timer);

        await Assert.That(r.Api.StateCalls).IsEqualTo(0);
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(0);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        page.Cancel();
    }

    [Test]
    public async Task Replay_That_Restores_Coverage_Restores_Expired_Fields()
    {
        // The stream drops and /state keeps failing for longer than
        // StreamLiveWindow, so status and range read as unknown. The
        // reconnect's replay repeats the values the store holds: no
        // change event, but the radar is covered again, and the next
        // poll publishes the stream's values even though /state still
        // fails.
        var r = NewRig();
        r.Store.ApplyPower("nav1", 2);
        r.Store.ApplyRange("nav1", 1852);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: null, range: null)));
        r.Api.States["nav1"] = null;
        r.Store.ResetCoverage();
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        for (int timer = 1; timer <= 4; timer++) await PollTick(r, timer);
        await Assert.That(r.Mgr.Radars[0].Status).IsNull();
        await Assert.That(r.Mgr.Radars[0].Range).IsNull();

        var held = r.Store.Entries["nav1"];
        r.Store.ApplyPower("nav1", 2, held.StatusUtc);
        r.Store.ApplyRange("nav1", 1852, held.RangeUtc);
        await PollTick(r, 5);

        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");
        await Assert.That(r.Mgr.Radars[0].Range).IsEqualTo(1852);
        page.Cancel();
    }

    [Test]
    public async Task Failed_Capabilities_Of_A_Covered_Radar_Are_Retried_By_The_Poll()
    {
        // The stream follows the radar, which transmits steadily and
        // publishes nothing more; its first capability fetch failed. The
        // poll loop retries the start on its own, without a /state read.
        var r = NewRig();
        r.Store.ApplyPower("nav1", 2);
        r.Api.CapsByRadar["nav1"] = null;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: null)));
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
        r.Api.CapsByRadar.Remove("nav1");
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await PollTick(r, 1);
        await Assert.That(r.Host.Started.Count).IsEqualTo(1);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();

        // Nothing left to retry: later ticks start nothing and read nothing.
        await PollTick(r, 2);
        await Assert.That(r.Host.Started.Count).IsEqualTo(1);
        await Assert.That(r.Api.CapabilityFetches).IsEqualTo(2);
        await Assert.That(r.Api.StateCalls).IsEqualTo(0);
        await Assert.That(r.Api.GetAllCalls).IsEqualTo(0);
        page.Cancel();
    }

    [Test]
    public async Task Js_Not_Ready_For_A_Covered_Radar_Is_Retried_By_The_Poll()
    {
        var r = NewRig();
        r.Store.ApplyPower("nav1", 2);
        r.Host.StartResult = false;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: null)));
        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
        r.Host.StartResult = true;
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await PollTick(r, 1);

        await Assert.That(r.Host.Started.Count).IsEqualTo(2);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        page.Cancel();
    }

    [Test]
    public async Task Range_Not_Taken_For_A_Covered_Radar_Is_Pushed_Again_By_The_Poll()
    {
        var r = NewRig();
        r.Store.ApplyPower("nav1", 2);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", status: null, range: 1852)));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        r.Host.RangeResult = false;
        r.Store.ApplyRange("nav1", 3704);
        await WaitUntil(() => r.Host.Ranges.Count == 1);
        r.Host.RangeResult = true;

        await PollTick(r, 1);

        await Assert.That(r.Host.Ranges.Count).IsEqualTo(2);
        await Assert.That(r.Host.Ranges[1]).IsEqualTo(("nav1", 3704));
        await PollTick(r, 2);
        await Assert.That(r.Host.Ranges.Count).IsEqualTo(2);
        page.Cancel();
    }

    [Test]
    public async Task Repeatedly_Failed_State_Reads_End_In_Unknown()
    {
        // One failed /state keeps the status (no HUD flicker); a radar
        // nothing has confirmed for StreamLiveWindow reads as unknown.
        // The overlay stays up either way.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        r.Api.States["nav1"] = null;
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        for (int timer = 1; timer <= 3; timer++) await PollTick(r, timer);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");   // 30 s: still trusted
        await PollTick(r, 4);

        await Assert.That(r.Api.StateCalls).IsEqualTo(4);
        await Assert.That(r.Mgr.Radars[0].Status).IsNull();
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        page.Cancel();
    }

    [Test]
    public async Task Poll_Loop_Survives_Throwing_Reads()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        r.Api.GetState = _ => Task.FromException<RadarLiveState?>(new HttpRequestException("boom"));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        await PollTick(r, 1);
        r.Api.GetState = _ => Task.FromResult<RadarLiveState?>(new RadarLiveState("transmit", 1852));
        await PollTick(r, 2);
        await Assert.That(r.Mgr.Radars[0].Status).IsEqualTo("transmit");

        // A throwing list read (the poll retries a failed one) too.
        await r.Mgr.OnRadarListUpdatedAsync(null);
        r.Api.GetAll = () => Task.FromException<RadarList?>(new HttpRequestException("boom"));
        await PollTick(r, 3);
        r.Api.GetAll = () => Task.FromResult<RadarList?>(List(Radar("nav1"), Radar("nav2")));
        await PollTick(r, 4);

        await Assert.That(r.Mgr.Radars.Count).IsEqualTo(2);
        page.Cancel();
    }

    // --- JS layer, token, range ----------------------------------------

    [Test]
    public async Task Spoke_Stream_States_Only_For_Open_Or_Opening_Overlays()
    {
        var r = NewRig();
        r.Host.DuringStart = id => r.Host.RaiseStreamState(id, SpokeStreamState.Connecting);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav2", "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav2", "standby")));
        await r.Mgr.OnUserToggleAsync(Radar("nav1"), enabled: false);
        await r.Mgr.OnUserToggleAsync(Radar("nav1"), enabled: true);

        // Reported while opening: kept.
        await Assert.That(r.Mgr.SpokeStreamStates["nav1"]).IsEqualTo("connecting");

        // An overlay that is off: ignored.
        r.Host.RaiseStreamState("nav2", SpokeStreamState.Closed);
        await Assert.That(r.Mgr.SpokeStreamStates.ContainsKey("nav2")).IsFalse();

        // A start the JS layer couldn't complete forgets what it reported.
        r.Host.StartResult = false;
        await r.Mgr.OnUserToggleAsync(Radar("nav2"), enabled: true);
        await Assert.That(r.Mgr.SpokeStreamStates.ContainsKey("nav2")).IsFalse();
        page.Cancel();
    }

    [Test]
    public async Task Token_Change_Reopens_Overlays_With_The_New_Token()
    {
        // A re-login rotates the token; the spoke socket would otherwise
        // keep reconnecting with the expired one.
        var tokens = new FakeTokens("old");
        var r = NewRig(tokens: tokens);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        tokens.Replace("new");
        await WaitUntil(() => r.Host.Started.Count == 2);

        await Assert.That(r.Host.Stopped).IsEquivalentTo(["nav1"]);
        await Assert.That(r.Host.Started[1].SpokeDataUrl).EndsWith("?token=new");
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();

        page.Cancel();
        await Assert.That(tokens.HasSubscribers).IsFalse();
    }

    [Test]
    public async Task Reset_Restarts_Every_Running_Overlay_And_Repeats_Identically()
    {
        // The chart engine lost its GPU context while two radars were
        // transmitting: both overlays stop and start again on the JS host,
        // with the same config, and a second reset does exactly the same.
        var js = new RecordingJsRef();
        js.Returns["startRadarOverlay"] = true;
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);
        var time = new TimerAwareFakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var mgr = new RadarOverlayManager(new FakeRadarApi(), host, new FakeBaseUrl(), new FakeSettings(),
            new RadarStateStore(time), time, NullLogger<RadarOverlayManager>.Instance, new FakeTokens("t"));
        await mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav2")));
        var startsBefore = js.Calls.Where(c => c.id == "startRadarOverlay").Select(c => c.args[0]!.ToString()!).ToArray();
        js.Calls.Clear();

        await mgr.ResetAsync();
        var first = js.Calls.Select(c => (c.id, Arg: c.args[0]!.ToString()!)).ToArray();
        js.Calls.Clear();
        await mgr.ResetAsync();
        var second = js.Calls.Select(c => (c.id, Arg: c.args[0]!.ToString()!)).ToArray();

        await Assert.That(first.Select(c => c.id)).IsEquivalentTo(
            ["stopRadarOverlay", "stopRadarOverlay", "startRadarOverlay", "startRadarOverlay"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(first.Where(c => c.id == "stopRadarOverlay").Select(c => c.Arg))
            .IsEquivalentTo(["nav1", "nav2"]);
        // The anonymous start payload prints its fields: same config.
        await Assert.That(first.Where(c => c.id == "startRadarOverlay").Select(c => c.Arg))
            .IsEquivalentTo(startsBefore);
        await Assert.That(second).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(mgr.EnabledRadarIds).IsEquivalentTo(["nav1", "nav2"]);
    }

    [Test]
    public async Task Reset_With_No_Overlay_Running_Sends_Nothing()
    {
        var js = new RecordingJsRef();
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);
        var time = new TimerAwareFakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var mgr = new RadarOverlayManager(new FakeRadarApi(), host, new FakeBaseUrl(), new FakeSettings(),
            new RadarStateStore(time), time, NullLogger<RadarOverlayManager>.Instance);

        await mgr.ResetAsync();

        await Assert.That(js.Calls).IsEmpty();
    }

    [Test]
    public async Task Range_The_Js_Layer_Did_Not_Take_Is_Pushed_Again()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", range: 1852)));
        r.Host.RangeResult = false;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", range: 3704)));
        r.Host.RangeResult = true;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", range: 3704)));
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", range: 3704)));

        await Assert.That(r.Host.Ranges).IsEquivalentTo([("nav1", 3704), ("nav1", 3704)]);
    }

    // --- stream health, clutter filter, dropped overlays -------------------

    [Test]
    public async Task Reconnect_After_A_Dead_Stream_Keeps_No_Data_Until_Spokes_Flow()
    {
        // A silent stream goes stale -> connecting, a server-closed one
        // closed -> connecting; the chip must not blink off for each
        // reconnect attempt.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Host.RaiseStreamState("nav1", SpokeStreamState.Connecting);
        await Assert.That(r.Mgr.SpokeStreamStates["nav1"]).IsEqualTo("connecting");
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Stale);
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Connecting);
        await Assert.That(r.Mgr.SpokeStreamStates["nav1"]).IsEqualTo("stale");
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Closed);
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Connecting);
        await Assert.That(r.Mgr.SpokeStreamStates["nav1"]).IsEqualTo("closed");
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Live);
        await Assert.That(r.Mgr.SpokeStreamStates["nav1"]).IsEqualTo("live");

        // A reconnect after a live stream (no stale in between) is just
        // opening: no chip.
        r.Host.RaiseStreamState("nav1", SpokeStreamState.NoHeading);
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Connecting);
        await Assert.That(r.Mgr.SpokeStreamStates["nav1"]).IsEqualTo("connecting");
        page.Cancel();
    }

    [Test]
    public async Task No_Heading_Warns_At_Most_Every_Ten_Minutes()
    {
        // Compass drops out: the overlay can't place spokes north-up.
        // A flickering compass toasts once; the NO HDG chip shows each
        // dropout.
        var r = NewRig();
        var warnings = new List<string>();
        r.Mgr.OnWarning = warnings.Add;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1"), Radar("nav2")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Host.RaiseStreamState("nav1", SpokeStreamState.Live);
        await Assert.That(warnings).IsEmpty();
        r.Host.RaiseStreamState("nav1", SpokeStreamState.NoHeading);
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Live);
        r.Host.RaiseStreamState("nav1", SpokeStreamState.NoHeading);
        r.Host.RaiseStreamState("nav2", SpokeStreamState.NoHeading);

        await Assert.That(warnings).IsEquivalentTo([RadarOverlayManager.NoHeadingMessage]);
        await Assert.That(r.Errors).IsEmpty();

        // The heading comes back, and is lost again hours into the
        // passage: announced again.
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Live);
        r.Time.Advance(RadarOverlayManager.NoHeadingToastSpacing - TimeSpan.FromSeconds(1));
        r.Host.RaiseStreamState("nav1", SpokeStreamState.NoHeading);
        await Assert.That(warnings.Count).IsEqualTo(1);
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Live);
        r.Time.Advance(TimeSpan.FromSeconds(1));
        r.Host.RaiseStreamState("nav1", SpokeStreamState.NoHeading);
        await Assert.That(warnings.Count).IsEqualTo(2);
        page.Cancel();
    }

    [Test]
    public async Task No_Heading_From_An_Overlay_That_Is_Off_Does_Not_Warn()
    {
        var r = NewRig();
        var warnings = new List<string>();
        r.Mgr.OnWarning = warnings.Add;
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Host.RaiseStreamState("nav1", SpokeStreamState.NoHeading);

        await Assert.That(warnings).IsEmpty();
        page.Cancel();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Start_Config_Carries_The_Clutter_Filter_Setting(bool hide)
    {
        var (mgr, host, _) = NewManager(new FakeSettings { RadarClutterFilter = hide });

        await mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));

        await Assert.That(host.Started.Single().ClutterFilter).IsEqualTo(hide);
    }

    [Test]
    public async Task Dropped_Overlay_Of_A_Transmitting_Radar_Reopens()
    {
        // The JS layer dropped the overlay when a range-ring refresh
        // failed. The radar still transmits: the picture comes back
        // without the helm re-ticking.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        r.Host.RaiseStreamState("nav1", SpokeStreamState.Live);
        int changes = 0;
        r.Mgr.OnChanged += () => changes++;

        r.Host.RaiseStreamState("nav1", SpokeStreamState.Dropped);
        await WaitUntil(() => changes > 0);

        await Assert.That(r.Host.Stopped).IsEquivalentTo(["nav1"]);
        await Assert.That(r.Host.Started.Count).IsEqualTo(2);
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        await Assert.That(r.Mgr.SpokeStreamStates.ContainsKey("nav1")).IsFalse();
        page.Cancel();
    }

    [Test]
    public async Task Dropped_Overlay_Ticked_On_A_Standby_Radar_Shows_Unticked()
    {
        // The helm ticked a standby radar by hand; its overlay is gone, so
        // the box must not keep claiming a picture. Not a sticky-off: the
        // next transmit opens it as usual.
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        await r.Mgr.OnUserToggleAsync(Radar("nav1", "standby"), enabled: true);
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);
        int changes = 0;
        r.Mgr.OnChanged += () => changes++;

        r.Host.RaiseStreamState("nav1", SpokeStreamState.Dropped);
        await WaitUntil(() => changes > 0);

        await Assert.That(r.Mgr.EnabledRadarIds).IsEmpty();
        await Assert.That(r.Mgr.IsUserDisabled("nav1")).IsFalse();
        await Assert.That(r.Host.Started.Count).IsEqualTo(1);

        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "transmit")));
        await Assert.That(r.Mgr.EnabledRadarIds.Contains("nav1")).IsTrue();
        page.Cancel();
    }

    [Test]
    public async Task Dropped_Report_For_An_Overlay_That_Is_Off_Changes_Nothing()
    {
        var r = NewRig();
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));
        using var page = new CancellationTokenSource();
        r.Mgr.Start(page.Token);

        r.Host.RaiseStreamState("nav1", SpokeStreamState.Dropped);
        await r.Mgr.OnRadarListUpdatedAsync(List(Radar("nav1", "standby")));

        await Assert.That(r.Host.Stopped).IsEmpty();
        await Assert.That(r.Host.Started).IsEmpty();
        await Assert.That(r.Mgr.SpokeStreamStates).IsEmpty();
        page.Cancel();
    }
}

using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// The SignalK WebSocket transport: connects (token + base URL resolved
/// per attempt), subscribes to the <see cref="Tiers"/>, assembles
/// frames, tracks liveness and reconnects with exponential backoff.
/// Each frame goes to <see cref="SignalkDeltaDispatcher"/>, which routes
/// it into <see cref="NavigationData"/>, <see cref="AisStore"/>,
/// <see cref="AtonStore"/>, <see cref="TrackBuffer"/> and
/// <see cref="ServerNotificationStore"/>; REST seeding on connect is
/// <see cref="SignalkConnectSeeding"/>.
/// </summary>
public sealed class SignalkClient : ISignalkClient, OnaPlotter.Services.Startup.ISocketStarter, IAsyncDisposable
{
    private const int InitialBackoffMs = 1_000;
    private const int MaxBackoffMs = 30_000;
    private const int ReceiveBufferBytes = 8 * 1024;
    /// <summary>Cap on the per-message ArrayBufferWriter used to assemble
    /// fragmented WebSocket frames. Above this we drop the buffer +
    /// force a reconnect rather than let a misbehaving server / debug
    /// endpoint exhaust the WASM heap. 4 MB is well above any plausible
    /// SignalK delta - even a 200-vessel bulk AIS push is single-digit KB.</summary>
    private const int MaxMessageBufferBytes = 4 * 1024 * 1024;
    private const int StaleDataThresholdSec = 5;

    /// <summary>
    /// One <c>subscribe</c> message: a context and the paths wanted in it.
    /// Every row is <c>instant</c>, each change as it comes: the pages
    /// throttle their own renders (the chart's RenderThrottle), and
    /// signalk-server knows no other policy but <c>fixed</c>, which would hold
    /// the own position back. A context more is one entry more in
    /// <see cref="Tiers"/>.
    /// </summary>
    internal sealed record SubscriptionTier(string Name, string Context, IReadOnlyList<string> Paths);

    // --- Path lists by tier ---------------------------------------------
    //
    // Adding a new path is one entry in the matching list. The order counts:
    // the server replays its cached values in it when we subscribe.

    /// <summary>vessels.self: what only own boat has (wind, depth, course,
    /// autopilot, anchor, tide, ...). The nav fields every vessel has
    /// (position / SOG / COG / heading) are not here: <c>vessels.*</c> matches
    /// own boat too, and a path in both would come twice.</summary>
    private static readonly string[] SelfTierPaths =
    [
        "environment.depth.belowTransducer",
        // belowKeel is the helm-relevant reading ("metres under the
        // keel") and the clean input for the ANCHOR-TIDE prediction
        // (clearance_at_LW = belowKeel - drop, no draft / transducer
        // offset arithmetic). When the bus publishes it the HUD +
        // tide alarm prefer it; we keep belowTransducer subscribed too
        // so installs that only publish that path keep working.
        "environment.depth.belowKeel",
        // Depth from the waterline. Some installs publish only this
        // (transducer offset configured as surface offset); the HUD
        // falls back to it when neither keel nor transducer depth is
        // fresh.
        "environment.depth.belowSurface",
        Utilities.SkPaths.Environment.Wind.AngleApparent,
        Utilities.SkPaths.Environment.Wind.SpeedApparent,
        Utilities.SkPaths.Environment.Wind.AngleTrueWater,
        Utilities.SkPaths.Environment.Wind.SpeedTrue,
        Utilities.SkPaths.Environment.Wind.DirectionTrue,
        // Mayara radar ARPA targets. Paths arrive as
        // radars.<radarId>.targets.<targetId>.(position|course|speed|...)
        // under context vessels.self; SelfDeltaHandler detects and
        // routes them into AisStore with a synthesised radar.* context.
        "radars.*.targets.*",
        // Active course / route next-WP fields. The Signal K v2 course
        // surface lives at navigation.course.*; the course-provider
        // plugin derives per-leg numbers under
        // navigation.course.calcValues.* (bearing, distance, TTG, VMG,
        // XTE, route totals). v2 is the only surface read; the v1
        // subtrees (navigation.courseGreatCircle.*,
        // navigation.courseRhumbline.*) are neither requested nor read.
        Utilities.SkPaths.Navigation.Course.ActiveRoute,
        Utilities.SkPaths.Navigation.Course.ActiveRouteHref,
        Utilities.SkPaths.Navigation.Course.ActiveRouteName,
        Utilities.SkPaths.Navigation.Course.ActiveRoutePointIndex,
        Utilities.SkPaths.Navigation.Course.ActiveRoutePointTotal,
        Utilities.SkPaths.Navigation.Course.ActiveRouteReverse,
        Utilities.SkPaths.Navigation.Course.NextPoint,
        Utilities.SkPaths.Navigation.Course.NextPointPosition,
        // signalk-server sends the parent only, some plugins the position.
        Utilities.SkPaths.Navigation.Course.PreviousPoint,
        Utilities.SkPaths.Navigation.Course.PreviousPointPosition,
        // Server's per-leg arrival-circle radius (metres). Drives the
        // chart ring + APPROACH alarm threshold so they agree with the
        // server's arrivalCircleEntered boundary instead of drifting
        // from the helm-configured fallback.
        Utilities.SkPaths.Navigation.Course.ArrivalCircle,
        Utilities.SkPaths.Navigation.Course.AutoAdvance,
        // The replay on subscribe comes in this order. The cross-track error
        // before the distance, as in the live stream (RouteStepWatch).
        Utilities.SkPaths.Navigation.Course.CalcValues.CrossTrackError,
        Utilities.SkPaths.Navigation.Course.CalcValues.Distance,
        Utilities.SkPaths.Navigation.Course.CalcValues.BearingTrue,
        Utilities.SkPaths.Navigation.Course.CalcValues.TimeToGo,
        Utilities.SkPaths.Navigation.Course.CalcValues.VelocityMadeGood,
        Utilities.SkPaths.Navigation.Course.CalcValues.RouteDistance,
        Utilities.SkPaths.Navigation.Course.CalcValues.RouteTimeToGo,
        // Bare-boolean leg-advance fallbacks of the notifications below.
        Utilities.SkPaths.Navigation.Course.CalcValues.PerpendicularPassed,
        Utilities.SkPaths.Navigation.Course.CalcValues.ArrivalCircleEntered,
        // Speed through water (paddlewheel / sonic log). Self-only -
        // AIS targets don't publish their own STW. Surfaced in the SOG
        // HUD so the helm sees SOG vs STW side by side and can read
        // current effect (delta along track ≈ current contribution).
        Utilities.SkPaths.Navigation.SpeedThroughWater,
        // Autopilot state + target heading (true + magnetic) + target
        // AWA (wind mode). We subscribe both heading variants because
        // some AP plugins publish the target on the magnetic path
        // (helm steering by magnetic compass), others on true. The
        // extended HDG HUD surfaces whichever the bus actually carries.
        Utilities.SkPaths.Steering.Autopilot.State,
        Utilities.SkPaths.Steering.Autopilot.TargetHeadingTrue,
        Utilities.SkPaths.Steering.Autopilot.TargetHeadingMagnetic,
        Utilities.SkPaths.Steering.Autopilot.TargetWindAngleApparent,
        // Rudder angle. Spec path is steering.rudderAngle; some AP
        // plugins publish steering.autopilot.rudderAngle instead, so
        // we subscribe both and let NavigationData prefer the canonical
        // one.
        Utilities.SkPaths.Steering.RudderAngle,
        Utilities.SkPaths.Steering.Autopilot.RudderAngle,
        // Tidal current: drift + set, used for the map arrow overlay.
        Utilities.SkPaths.Environment.Current.SetTrue,
        Utilities.SkPaths.Environment.Current.Drift,
        // The course provider tells a waypoint passed or reached as a
        // notification: {state, method, message} while it holds, null once
        // cleared. NavigationData makes a flag of each, which moves the
        // route on (AutoAdvanceService). notifications.* brings them again,
        // which changes nothing; here their replay comes with the course's.
        "notifications.navigation.course.perpendicularPassed",
        "notifications.navigation.course.arrivalCircleEntered",
        // Anchor alarm plugin (sbender9/signalk-anchoralarm-plugin).
        Utilities.SkPaths.Navigation.Anchor.Position,
        Utilities.SkPaths.Navigation.Anchor.MaxRadius,
        Utilities.SkPaths.Navigation.Anchor.CurrentRadius,
        // Tide height + next extremes (openwatersio/signalk-tides &
        // similar plugins). No-ops when the plugin isn't installed.
        "environment.tide.heightNow",
        "environment.tide.heightHigh",
        "environment.tide.heightLow",
        "environment.tide.timeHigh",
        "environment.tide.timeLow",
        "environment.tide.stationName",
        // signalk-tides only: metres to the station it picked by
        // position. Flags a far-off prediction; absent with other plugins.
        Utilities.SkPaths.Environment.Tide.StationDistance,
        // Solar state string for auto night-mode. Published by
        // signalk-solar / signalk-sun-position: "day" / "dawn" /
        // "dusk" / "night". Servers without such a plugin get a
        // dormant auto toggle.
        "environment.sun",
        // Vessel design draft. Usually static (in vessel.json) but
        // signalk-load-data updates it per voyage. Feeds the anchor-tide
        // alarm and the Settings draft auto-fill.
        "design.draft.current",
        "design.draft.maximum",
        // Local magnetic variation. Converts a magnetic-only COG to true
        // for CPA / COLREGS geometry
        // (NavigationData.CourseOverGroundTrueResolved); without it a
        // boat whose GPS publishes only magnetic COG runs collision
        // math off by the local variation.
        "navigation.magneticVariation",
        // Signal K Collision Alerts plugin: pause flag (0/1) and status
        // heartbeat. Their presence also tells Settings the plugin is
        // installed.
        Utilities.SkPaths.Navigation.CollisionAlerts.Paused,
        Utilities.SkPaths.Navigation.CollisionAlerts.Status,
    ];

    /// <summary>vessels.* (which matches self too) and sar.* (distress
    /// beacons, <see cref="Utilities.AisSart.TrackedContext"/>): the nav
    /// fields own boat has too, and AIS-only data (name, MMSI, callsign, ship
    /// type, ...).</summary>
    private static readonly string[] AisTierPaths =
    [
        Utilities.SkPaths.Navigation.Position,
        Utilities.SkPaths.Navigation.SpeedOverGround,
        Utilities.SkPaths.Navigation.CourseOverGroundTrue,
        Utilities.SkPaths.Navigation.CourseOverGroundMagnetic,
        Utilities.SkPaths.Navigation.HeadingTrue,
        Utilities.SkPaths.Navigation.HeadingMagnetic,
        "name",
        "mmsi",
        "communication.callsignVhf",
        "design.aisShipType",
        // AIS Type 5 / Type 24 static carries vessel dimensions
        // (length-overall = dim A + dim B, beam = dim C + dim D).
        // signalk-ais-* plugins publish these under design.length /
        // design.beam. Optional - many recreational targets never
        // broadcast static (Type 24 isn't mandatory for class B), so
        // these stay null for that majority. Popup hides the row
        // when null rather than showing "--".
        "design.length",
        "design.beam",
        // sbender9/signalk-buddylist-plugin: a buddy was added or removed.
        // It never sets the flag (AisVessel.Apply); the plugin's list does.
        "buddy",
        // AIS navigational status, as Signal K spells it ("moored",
        // "restricted manouverability", "aground", ...). Feeds
        // MooredVesselTracker.
        Utilities.SkPaths.Navigation.State,
        // Signal K Collision Alerts plugin: each target's closest
        // approach, published on the target's own context. Tells the CPA
        // rule which targets the plugin is judging (CollisionAlertSource).
        Utilities.SkPaths.Navigation.ClosestApproach,
    ];

    /// <summary>vessels.self. The notifications.* wildcard catches
    /// every server-side notification (signalk-anchoralarm-plugin,
    /// signalk-mob-notifier, depth alarms, custom plugin alerts) so they
    /// can be surfaced in our alarm banner. Self-context only - expand
    /// to AIS-context notifications (server alerts about a specific
    /// vessel) when a real plugin produces them.</summary>
    private static readonly string[] ServerNotificationsTierPaths =
    [
        "notifications.*",
    ];

    /// <summary>vessels.self radar power, range and antenna offset, relayed onto the
    /// stream by the mayara plugin as
    /// <c>radars.&lt;id&gt;.controls.&lt;control&gt;</c> (the number under
    /// <c>value</c>: power 0..4, the others in metres). Only these controls,
    /// because the plotter reads nothing else live and mayara publishes many
    /// more. mayara publishes a control only when it changes,
    /// so a steady radar is silent here; the server's replay
    /// of cached values on subscribe is what tells the manager the stream
    /// follows a radar (<c>RadarStateStore.Covers</c>). Routed by
    /// <c>RadarControlDeltaHandler</c> into <c>RadarStateStore</c>.</summary>
    private static readonly string[] RadarControlsTierPaths =
    [
        "radars.*.controls.power",
        "radars.*.controls.range",
        "radars.*.controls.antennaForward",
        "radars.*.controls.antennaStarboard",
    ];

    /// <summary>atons.*: aids to navigation (AIS type 21). Anything under
    /// the path tree (name, position, atonType, virtual, communication)
    /// lands in <see cref="OnaPlotter.Services.AtonStore"/>. So does what comes
    /// under shore.basestations.*, AIS base stations. signalk-server
    /// replays no cached values for that context, as its cache lists
    /// contexts of two segments: a station shows with its next report, sent
    /// every 10 s.</summary>
    private static readonly string[] AtonsTierPaths =
    [
        "*",
    ];

    /// <summary>resources.{routes,waypoints,notes,regions}.* with no
    /// vessel context. The signalk-server's resources API broadcasts
    /// PUT/POST/DELETE on these paths automatically (see
    /// <c>buildDeltaMsg</c> in <c>signalk-server/packages/server-api/
    /// src/resourcesapi.ts</c>); subscribing here lets a remote plotter
    /// edit a route on plotter A and have the change reach plotter B
    /// without REST polling. Value field carries the full resource
    /// document on create / update; <c>null</c> on delete. Routed via
    /// <see cref="OnResourceDelta"/> to <c>ResourceStore</c> which
    /// owns the in-memory cache + typed change events.
    /// <para>The four subpaths listed explicitly (instead of a single
    /// <c>resources.*</c> wildcard) so a future <c>resources.charts.*</c>
    /// or other resource type isn't accidentally pulled into the helm-
    /// route + waypoint + note + region working set, where it'd add
    /// dead code paths in the resource dispatch.</para></summary>
    private static readonly string[] ResourcesTierPaths =
    [
        "resources.routes.*",
        "resources.waypoints.*",
        "resources.notes.*",
        "resources.regions.*",
    ];

    /// <summary>
    /// The shipped-with-app subscription set. Reconnect iterates this
    /// in order and issues one <c>subscribe</c> per entry. Each tier
    /// is independent: dropping one (toggling AIS off, say) is a
    /// matter of filtering this list, no other code path knows about
    /// the wire shape.
    /// </summary>
    internal static readonly SubscriptionTier[] Tiers =
    [
        new("Self", "vessels.self", SelfTierPaths),
        new("Ais", "vessels.*", AisTierPaths),
        new("Sar", "sar.*", AisTierPaths),
        new("ServerNotifications", "vessels.self", ServerNotificationsTierPaths),
        new("RadarControls", "vessels.self", RadarControlsTierPaths),
        new("Atons", "atons.*", AtonsTierPaths),
        new("BaseStations", "shore.basestations.*", AtonsTierPaths),
        // Resources have no vessel context; the SK server emits
        // delta updates with context = "vessels.self" by default
        // when a resource is PUT/POST/DELETE'd. Subscribing under
        // "*" matches that default and any future server that
        // emits without a context.
        new("Resources", "*", ResourcesTierPaths),
    ];

    /// <summary>Flattened view: every path subscribed for vessels.self.
    /// The raw stream page shows these at first.</summary>
    internal static IReadOnlyList<string> SelfPaths { get; } =
        Tiers.Where(t => t.Context == "vessels.self")
             .SelectMany(t => t.Paths)
             .Distinct(StringComparer.Ordinal)
             .ToArray();

    /// <summary>Flattened view: AIS tier. vessels.* matches self too,
    /// so these reach own-boat without appearing in SelfPaths.</summary>
    internal static IReadOnlyList<string> AisPaths { get; } =
        Tiers.Where(t => t.Context == "vessels.*")
             .SelectMany(t => t.Paths)
             .ToArray();

    /// <summary>What the raw stream page can show: every path own boat's
    /// values come on, <see cref="SelfPaths"/> first. The page filters what
    /// arrives and asks the server for nothing: there is no taking a single
    /// path back, as signalk-server ends the whole connection for any
    /// unsubscribe but that of everything.</summary>
    internal static IReadOnlyList<string> OwnBoatPaths { get; } = [.. SelfPaths, .. AisPaths];

    /// <summary>
    /// Raised when own-boat navigation data changes (live delta, REST
    /// seed, or a heading-preference flip). Subscribers must handle
    /// thread-safety themselves (e.g. InvokeAsync(StateHasChanged) in
    /// Blazor components).
    /// </summary>
    public event Action? OnDataChanged;

    /// <summary>
    /// Raised for every raw JSON message received from the websocket.
    /// </summary>
    public event Action<string>? OnRawMessage;

    /// <summary>
    /// Raised when connection status changes.
    /// </summary>
    public event Action? OnConnectionChanged;

    /// <inheritdoc cref="SignalkDeltaDispatcher.OnResourceDelta"/>
    public event Action<string, string, JsonElement>? OnResourceDelta
    {
        add => _dispatcher.OnResourceDelta += value;
        remove => _dispatcher.OnResourceDelta -= value;
    }

    public NavigationData Data => _data;
    public bool IsConnected { get; private set; }

    /// <inheritdoc/>
    public int LinkAttempt { get; private set; }

    /// <summary>
    /// UTC ticks of the last websocket message received (any type, including heartbeats)
    /// that proves the link (<see cref="OnResumed"/>).
    /// Uses <see cref="Interlocked"/> for thread-safe cross-thread reads.
    /// </summary>
    private long _lastMessageTicks;

    /// <summary>
    /// Returns true when the websocket is open but no message that proves
    /// the link has arrived for more than 5 seconds.
    /// </summary>
    public bool IsDataStale => IsConnected
        && (_time.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastMessageTicks)) > StaleDataThresholdSec * TimeSpan.TicksPerSecond;

    /// <inheritdoc cref="SignalkDeltaDispatcher.OwnMmsi"/>
    public string? OwnMmsi => _dispatcher.OwnMmsi;

    /// <inheritdoc cref="SelfDeltaHandler.OwnCallsign"/>
    public string? OwnCallsign => _dispatcher.OwnCallsign;

    /// <inheritdoc cref="ISignalkClient.OwnIdentity"/>
    public VesselIdentity OwnIdentity => _dispatcher.OwnIdentity;

    private readonly NavigationData _data;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ITokenStore? _tokens;
    private readonly ILogger<SignalkClient> _logger;
    private readonly TimeProvider _time;
    private readonly SignalkDeltaDispatcher _dispatcher;
    private readonly SignalkConnectSeeding _seeding;
    private readonly HeadingPreferenceSync _headingPreference;
    private readonly InstrumentFreshnessWatch _freshness;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private WebSocket? _ws;
    // The address the last connection was to.
    private string? _server;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // Ends the running attempt, handshake or link, or the wait after it: the
    // next one goes at once, with the address and login of then.
    private CancellationTokenSource? _retryNow;

    // The current attempt's, from its connect to its drop; null in the
    // backoff between two.
    private StreamWatchdog? _watchdog;
    // The id, quoted, of the query that OnResumed sent and that this
    // connection has not answered: until then what arrives may have waited
    // in the browser since before the sleep. Null otherwise.
    private byte[]? _awaitedReply;
    private int _resumes;

    // The texts logged so far; a server that numbers them would never end.
    private const int MaxServerTexts = 50;
    private readonly HashSet<string> _serverTexts = [];
    private LogGate _rawFailures;

    public SignalkClient(ISignalKBaseUrl baseUrl, ILoggerFactory loggerFactory,
        NavigationData data, TrackBuffer track, AisStore ais, HttpClient http, IAppSettings settings,
        ServerNotificationStore serverNotifs,
        AtonStore atons,
        RadarStateStore radarState,
        TimeProvider time,
        ITokenStore? tokens = null)
        : this(baseUrl, loggerFactory, data, track, ais, http, settings, serverNotifs, atons, radarState, time, tokens,
            WebSocketCancellation.ConnectClientAsync)
    {
    }

    /// <summary>Tests: <paramref name="connect"/> stands in for the
    /// <see cref="ClientWebSocket"/> handshake and returns the open socket.</summary>
    internal SignalkClient(ISignalKBaseUrl baseUrl, ILoggerFactory loggerFactory,
        NavigationData data, TrackBuffer track, AisStore ais, HttpClient http, IAppSettings settings,
        ServerNotificationStore serverNotifs,
        AtonStore atons,
        RadarStateStore radarState,
        TimeProvider time,
        ITokenStore? tokens,
        Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        _connect = connect;
        var logger = loggerFactory.CreateLogger<SignalkClient>();
        _logger = logger;
        _data = data;
        _data.Logger = loggerFactory.CreateLogger<NavigationData>();
        _baseUrl = baseUrl;
        _time = time;
        _dispatcher = new SignalkDeltaDispatcher(data, track, ais, atons, serverNotifs, radarState, time, logger,
            onHelloWrong: MeasureServerClockAgain);
        _seeding = new SignalkConnectSeeding(http, baseUrl, data, ais,
            setSelfContext: _dispatcher.SetSelfContext,
            seedIdentity: _dispatcher.SeedOwnIdentity,
            onDataChanged: RaiseDataChanged,
            loggerFactory, time);
        _headingPreference = new HeadingPreferenceSync(settings, data, RaiseDataChanged);
        _freshness = new InstrumentFreshnessWatch(data, time, Resume, RaiseDataChanged);

        // The WS URL is resolved per connect attempt against
        // _baseUrl.StreamUri() so a runtime origin change (helm flips
        // Standalone mode or edits the server URL) lands on the next
        // reconnect without restarting the whole client. The URL-
        // changed event aborts the current socket so the loop turns
        // over immediately.
        _baseUrl.OnBaseUrlChanged += RetryNow;
        // The embedded-webapp deploy keeps cookie auth and has no token
        // store. When one is wired, a token change (login / logout /
        // 401 clear) drops the WS so the next reconnect carries the new
        // ?token=... in the URL (or drops it cleanly on logout).
        _tokens = tokens;
        if (_tokens is not null)
        {
            _tokens.OnTokenChanged += RetryNow;
        }
    }

    private void RaiseDataChanged() => Tell(OnDataChanged, "a data change");

    /// <summary>Raises <see cref="OnConnectionChanged"/>. The receive loop
    /// does at each edge of a connection; tests drive reconnect flows with
    /// it.</summary>
    internal void RaiseConnectionChanged() => Tell(OnConnectionChanged, "a connection change");

    /// <summary>Tells each subscriber on its own. One that throws would
    /// otherwise keep the news from those after it, and end the receive loop
    /// or the timer that brought it.</summary>
    private void Tell(Action? subscribers, string what)
    {
        foreach (var subscriber in Delegate.EnumerateInvocationList(subscribers))
        {
            try
            {
                subscriber();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A subscriber to {What} of SignalK failed", what);
            }
        }
    }

    /// <summary>The page became visible again: <see cref="Resume"/>, unless
    /// the clocks told of that waking already.</summary>
    public void OnResumed() => _freshness.Resumed();

    /// <summary>The page became visible again, or the device woke with the
    /// page showing (<see cref="InstrumentFreshnessWatch.LookForSleep"/>).
    /// iOS may have suspended it (and its monotonic clock) for any length of
    /// time: every instrument
    /// reads stale until fresh data arrives, aged by the missed time
    /// (<see cref="NavigationData.Resume"/>), and the views and alarms
    /// hear of it at once. A reconnect waiting out its backoff goes now. A
    /// connection, or a handshake under way, must prove itself
    /// (<see cref="StreamWatchdog"/>) or is made again at once.
    /// <para>The proof of an open one is the server's answer to a request
    /// query. All the browser had queued comes before that answer, so until
    /// then no reading counts as live. Nor does each source's next one: a
    /// server whose socket was full sends the last values it kept only once
    /// that is drained, which can be after the answer.
    /// <code>
    /// -> {"requestId":"ona-resume-1","query":true}
    /// &lt;- the deltas from before the sleep               provisional
    /// &lt;- {"requestId":"ona-resume-1","statusCode":404}   the link lives
    /// &lt;- the next delta of each source                   provisional
    /// &lt;- the ones after it                               live
    /// </code></para></summary>
    private void Resume()
    {
        _data.Resume();
        if (_watchdog is { } link)
        {
            link.Suspected();
            if (_ws is not null) _ = QueryLinkAsync();
        }
        else
        {
            ReconnectNow();
        }
        RaiseDataChanged();
    }

    private async Task QueryLinkAsync()
    {
        // No request has this id, which the server answers with a 404. A
        // number of its own per resume: an answer to an earlier resume
        // proves nothing about this one.
        string id = $"ona-resume-{++_resumes}";
        _awaitedReply = Encoding.UTF8.GetBytes($"\"{id}\"");
        _data.BeginBacklog();
        try
        {
            await SendRawAsync(JsonSerializer.Serialize(
                new SignalkRequestQuery(id, Query: true), OnaJsonContext.Default.SignalkRequestQuery));
        }
        catch (Exception ex)
        {
            // The receive loop, or the watchdog, ends such a connection.
            _logger.LogWarning("Query of the SignalK link after a resume failed: {Message}", ex.Message);
        }
    }

    private void EndBacklog(bool linkLives)
    {
        _awaitedReply = null;
        _data.EndBacklog(linkLives);
    }

    /// <summary>
    /// Starts the websocket receive loop. Called from ConnectionBootstrap.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _receiveLoop = ReceiveLoopAsync(_cts.Token);
        return Task.CompletedTask;
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        int backoffLevel = 1;

        while (!ct.IsCancellationRequested)
        {
            // Ends this connection's REST seeds and the periodic name
            // re-seed when the socket drops, so reconnects don't stack
            // loops or let an old connection's snapshot land late.
            using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var retryNow = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var watchdog = new StreamWatchdog(_time, retryNow.Token);
            // A link that a resumed page found dead is made again at once.
            double RetryMs() => watchdog.Suspect ? 0 : Backoff.Delay(InitialBackoffMs, backoffLevel, MaxBackoffMs);
            // Resolve the current URL at attempt-time, not at ctor
            // time, so a Standalone-mode toggle / URL edit picks up on
            // the next loop turn without a restart. Token also
            // resolved per attempt: if the helm signs in / out between
            // reconnects, we pick up the new auth state without
            // touching this code path.
            _retryNow = retryNow;
            LinkAttempt++;
            _watchdog = watchdog;
            var wsUri = AppendTokenIfPresent(_baseUrl.StreamUri());
            try
            {
                // Log the URL with the token redacted - the token in
                // logs would be a credential leak through any helm
                // who runs a screen recording for support.
                _logger.LogInformation("Connecting to SignalK at {Uri}",
                    RedactTokenForLog(wsUri));
                using var ws = await _connect(wsUri, watchdog.Token);
                using var abort = ws.AbortWhenCancelled(watchdog.Token);
                // The handshake may end well all the same, with the old address
                // or login.
                retryNow.Token.ThrowIfCancellationRequested();
                watchdog.Proved();
                _ws = ws;
                // Another server may be another vessel's. Until it says
                // which, whose a MOB is stays open.
                var server = wsUri.GetLeftPart(UriPartial.Path);
                if (_server is not null && _server != server) _dispatcher.SetSelfContext(null);
                _server = server;
                _logger.LogInformation("Connected to SignalK");
                MarkConnectionOpened();
                RaiseConnectionChanged();
                backoffLevel = 1;

                // The server answers each subscribe with its cached values,
                // so every source's first reading from here on is
                // provisional.
                _data.BeginSubscription();
                foreach (var tier in Tiers)
                    await SendRawAsync(JsonSerializer.Serialize(
                        SignalkSubscribeRequest.For(tier.Context, tier.Paths), OnaJsonContext.Default.SignalkSubscribeRequest));

                _seeding.StartOnConnect(connectionCts.Token);

                var buffer = new byte[ReceiveBufferBytes];
                // UTF-8 bytes are accumulated as-is and fed to the
                // span-based deserializer; a UTF-16 string is only built
                // when an OnRawMessage subscriber needs the text (the
                // RawStream page is rarely open). ArrayBufferWriter grows
                // on demand without the LOH thrash a single contiguous
                // reallocation would cause near the 4 MB cap.
                var messageBuffer = new ArrayBufferWriter<byte>(ReceiveBufferBytes);

                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var result = await ws.ReceiveAsync(buffer, watchdog.Token);
                    // The address or token changed while this was on its way:
                    // it is the old server's.
                    if (retryNow.IsCancellationRequested) break;
                    watchdog.Heard();

                    if (result.MessageType == WebSocketMessageType.Close)
                        break;

                    messageBuffer.Write(buffer.AsSpan(0, result.Count));

                    // A buggy or malicious server emitting a fragmented
                    // stream without EndOfMessage indefinitely (or a
                    // single huge message from a misbehaving /raw debug
                    // endpoint) would otherwise grow the buffer until the
                    // WASM heap is exhausted and the tab dies.
                    if (messageBuffer.WrittenCount > MaxMessageBufferBytes)
                    {
                        _logger.LogWarning(
                            "Message buffer exceeded {Limit} bytes (got {Got}) - dropping and forcing reconnect",
                            MaxMessageBufferBytes, messageBuffer.WrittenCount);
                        messageBuffer.ResetWrittenCount();
                        break;
                    }

                    if (result.EndOfMessage)
                    {
                        ProcessMessageBytes(messageBuffer.WrittenSpan);
                        messageBuffer.ResetWrittenCount();
                    }
                }
                // A socket aborted while a message was worked on ends the loop
                // by its state, with no receive to throw.
                watchdog.Token.ThrowIfCancellationRequested();
            }
            // Whatever the exception: a cancelled connect or receive throws
            // what its socket makes of the abort.
            catch (Exception) when (ct.IsCancellationRequested)
            {
                IsConnected = false;
                return;
            }
            catch (Exception) when (retryNow.IsCancellationRequested)
            {
                _logger.LogInformation("Connecting to SignalK again at once, as asked");
                if (!IsConnected)
                {
                    // It never opened, so no link was lost and nobody hears
                    // of one.
                    backoffLevel = 1;
                    continue;
                }
            }
            catch (Exception ex) when (watchdog.Expired)
            {
                string missing = _ws is null ? "answer to the connect" : watchdog.Suspect ? "answer after a resume" : "data";
                _logger.LogWarning(ex, "No {Missing} from SignalK for {Seconds}s - presuming a dead link, reconnecting in {BackoffMs}ms",
                    missing, watchdog.Limit.TotalSeconds, RetryMs());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SignalK connection lost, reconnecting in {BackoffMs}ms", RetryMs());
            }
            finally
            {
                // Null _ws AS PART OF THE SAME FRAME that observes the
                // ReceiveAsync exception so a concurrent SendRawAsync (the
                // query of a resume) can't see a non-null _ws referencing an
                // aborted socket. Its State==Open guard is otherwise a tight
                // race with the throw.
                _ws = null;
                _watchdog = null;
                EndBacklog(linkLives: false);
                connectionCts.Cancel();
            }
            double retryMs = RetryMs();
            IsConnected = false;
            _dispatcher.ResetOnDisconnect();
            RaiseConnectionChanged();

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(retryMs), _time, retryNow.Token);
                backoffLevel = retryMs == 0 ? 1 : backoffLevel + 1;
            }
            catch (OperationCanceledException)
            {
                // At once, or never when the client is disposed.
                backoffLevel = 1;
            }
        }
    }

    /// <summary>Connects again now: ends a handshake without an answer, or
    /// the wait for the next attempt. A link that is open stays.</summary>
    public void ReconnectNow()
    {
        if (!IsConnected) RetryNow();
    }

    /// <summary>What the attempt began with, address, login or the server's
    /// clock, no longer holds: whatever it has come to, the next one goes at
    /// once.</summary>
    private void RetryNow()
    {
        try
        {
            _retryNow?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The client is disposed.
        }
        catch (AggregateException ex)
        {
            // The token is cancelled all the same.
            _logger.LogWarning(ex, "Abort of the SignalK socket failed");
        }
    }

    /// <summary>The server's clock or this device's was set, or its hello
    /// was late (<see cref="ServerClockWatch"/>). Only the hello of a connection
    /// tells the server's time.</summary>
    private void MeasureServerClockAgain()
    {
        _logger.LogInformation("The time SignalK told when connecting no longer holds; reconnecting to compare the clocks again");
        RetryNow();
    }

    /// <summary>Append <c>&amp;token=&lt;jwt&gt;</c> to the WS URL when
    /// the token store holds a valid JWT. SignalK 1.7 spec routes WS
    /// auth via the URL query (cookies don't cross origins; headers
    /// aren't supported on browser WebSocket upgrades). No-op when
    /// the store is empty / expired or wasn't injected at all (the
    /// embedded-webapp deploy keeps cookie auth and doesn't need
    /// this).</summary>
    private Uri AppendTokenIfPresent(Uri baseStreamUri)
    {
        if (_tokens is null || !_tokens.IsValid) return baseStreamUri;
        // _tokens.Token is non-null when IsValid is true.
        var withToken = baseStreamUri.ToString()
            + "&token=" + Uri.EscapeDataString(_tokens.Token!);
        return new Uri(withToken);
    }

    /// <summary>Strip the <c>token</c> query parameter for log
    /// emission so a screen recording / log share doesn't leak the
    /// helm's session JWT. Keeps everything else - subscribe param,
    /// any other future query - so logs still help diagnose connect
    /// failures.
    /// <code>
    /// ws://h:3000/signalk/v1/stream?subscribe=none&amp;token=eyJ...
    ///   -> ws://h:3000/signalk/v1/stream?subscribe=none&amp;token=***
    /// </code></summary>
    private static Uri RedactTokenForLog(Uri uri)
    {
        var query = uri.Query;
        if (string.IsNullOrEmpty(query) || !query.Contains("token=", StringComparison.Ordinal))
            return uri;
        // Manual rewrite to avoid pulling in QueryHelpers + a
        // dictionary alloc per connect log line.
        var trimmed = query.TrimStart('?');
        var parts = trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var redacted = parts
            .Select(p => p.StartsWith("token=", StringComparison.Ordinal) ? "token=***" : p);
        return new Uri($"{uri.Scheme}://{uri.Host}:{uri.Port}{uri.AbsolutePath}?{string.Join('&', redacted)}");
    }

    /// <summary>Flips <see cref="IsConnected"/> to true and seeds
    /// <c>_lastMessageTicks</c> with the current UTC ticks. Without
    /// the seed, the field defaults to 0 (Unix epoch) and
    /// <see cref="IsDataStale"/> reports true the moment IsConnected
    /// becomes true - before any deltas have arrived - and the
    /// connection chip sticks on "Stale" until an unrelated render.
    /// Exposed internally so tests can drive the same flow without
    /// opening a real websocket.</summary>
    internal void MarkConnectionOpened()
    {
        Interlocked.Exchange(ref _lastMessageTicks, _time.GetUtcNow().UtcTicks);
        IsConnected = true;
    }

    /// <summary>Mirror of <see cref="MarkConnectionOpened"/> for the
    /// disconnect side. Sets <see cref="IsConnected"/> to false
    /// without touching the WS pump, and counts the attempt that follows. Tests pair it with
    /// <see cref="RaiseConnectionChanged"/> to drive reconnect-reconcile
    /// flows deterministically.</summary>
    internal void MarkConnectionClosed()
    {
        IsConnected = false;
        LinkAttempt++;
    }

    /// <summary>
    /// Test-facing string entry point for hand-crafted JSON fixtures;
    /// the receive loop calls <see cref="ProcessMessageBytes"/> with
    /// the raw UTF-8 bytes.
    /// </summary>
    internal void ProcessMessage(string json)
    {
        ProcessMessageBytes(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// Hot path: invoked once per fully-assembled WebSocket frame.
    /// Stamps liveness (not with what may have waited in the browser since
    /// before a sleep), feeds the RawStream subscriber, hands the
    /// frame to the dispatcher and raises <see cref="OnDataChanged"/>
    /// when own-boat state moved.
    /// </summary>
    internal void ProcessMessageBytes(ReadOnlySpan<byte> utf8Bytes)
    {
        _freshness.LookForSleep();
        if (_awaitedReply is { } id && utf8Bytes.IndexOf(id) >= 0)
        {
            EndBacklog(linkLives: true);
            _watchdog?.Proved();
        }
        if (_awaitedReply is null)
            Interlocked.Exchange(ref _lastMessageTicks, _time.GetUtcNow().UtcTicks);

        // Rarely anyone listens, so the text is only made then.
        if (OnRawMessage is { } onRaw) TellRaw(onRaw, Encoding.UTF8.GetString(utf8Bytes));

        if (utf8Bytes is [(byte)'"', ..])
        {
            LogServerText(Encoding.UTF8.GetString(utf8Bytes));
            return;
        }

        try
        {
            if (_dispatcher.Dispatch(utf8Bytes))
                RaiseDataChanged();
        }
        catch (JsonException)
        {
            // Ignore malformed messages.
        }
        catch (Exception ex)
        {
            // Don't let a single bad message crash the receive loop.
            _logger.LogWarning(ex, "Error processing SignalK message");
        }
    }

    /// <summary>What shows the raw messages is a tool: its failure is logged,
    /// once until it works again, and never costs the connection.</summary>
    private void TellRaw(Action<string> subscribers, string json)
    {
        try
        {
            subscribers(json);
            _rawFailures.Recover();
        }
        catch (Exception ex)
        {
            if (_rawFailures.ShouldLog()) _logger.LogError(ex, "A subscriber to the raw messages of SignalK failed");
        }
    }

    /// <summary>A frame that is a bare text is the server's word on
    /// something it did not take from us, sent as often as it meets it:
    /// <code>"Only 'instant' and 'fixed' policies supported, ignoring policy ideal"</code>
    /// Each one is logged once.</summary>
    private void LogServerText(string text)
    {
        if (_serverTexts.Count < MaxServerTexts && _serverTexts.Add(text))
            _logger.LogWarning("SignalK says {Text}", text);
    }

    /// <inheritdoc cref="SignalkDeltaDispatcher.SeedOwnIdentity"/>
    internal void SeedOwnIdentity(VesselIdentity identity) => _dispatcher.SeedOwnIdentity(identity);

    /// <inheritdoc cref="SignalkDeltaDispatcher.SetSelfContext"/>
    internal void SetSelfContext(string? raw) => _dispatcher.SetSelfContext(raw);

    /// <inheritdoc cref="SignalkDeltaDispatcher.IsSelfContext"/>
    internal bool IsSelfContext(string? context) => _dispatcher.IsSelfContext(context);

    /// <inheritdoc/>
    public bool? IsOwnVessel(string? context) => _dispatcher.IsOwnVessel(context);

    /// <summary>Runs the REST course seed directly; tests drive it with
    /// a mock HttpClient instead of opening a socket.</summary>
    internal Task SeedSelfCourseFromRestAsync(CancellationToken ct) => _seeding.SeedCourseAsync(ct);

    private async Task SendRawAsync(string json)
    {
        await _sendLock.WaitAsync();
        try
        {
            if (_ws is null || _ws.State != WebSocketState.Open) return;
            var bytes = Encoding.UTF8.GetBytes(json);
            // A send that hangs on a dead link ends with it, and frees the
            // lock for the next one.
            var ct = _watchdog?.Token ?? CancellationToken.None;
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Symmetric unsubscribe so a settings stub shared across several
        // clients in tests doesn't accumulate handlers.
        _headingPreference.Dispose();
        _freshness.Dispose();
        _baseUrl.OnBaseUrlChanged -= RetryNow;
        if (_tokens is not null)
        {
            _tokens.OnTokenChanged -= RetryNow;
        }

        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }

        if (_receiveLoop is not null)
        {
            try { await _receiveLoop; }
            catch (OperationCanceledException) { }
        }

        _sendLock.Dispose();
    }
}

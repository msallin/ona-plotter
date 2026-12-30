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
/// per attempt), subscribes to the <see cref="SignalkSubscriptions.Tiers"/>, assembles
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
    private readonly ITokenStore _tokens;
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
    private Uri? _server;
    // Counts the attempts in a row that failed, from 1.
    private int _backoffLevel = 1;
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
        ITokenStore tokens)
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
        ITokenStore tokens,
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
            new SignalkNotificationsSeeder(
                new NotificationsApi(http, baseUrl, loggerFactory.CreateLogger<NotificationsApi>()),
                serverNotifs, _dispatcher.Notifications, _dispatcher.IsOwnVessel, RaiseDataChanged),
            loggerFactory, time);
        _headingPreference = new HeadingPreferenceSync(settings, data, RaiseDataChanged);
        _freshness = new InstrumentFreshnessWatch(data, time, Resume, RaiseDataChanged);

        // Each attempt reads both anew, so a change only has to end the
        // connection made with the old one.
        _baseUrl.OnBaseUrlChanged += RetryNow;
        _tokens = tokens;
        _tokens.OnTokenChanged += RetryNow;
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
        while (!ct.IsCancellationRequested)
        {
            // Ends this connection's REST seeds and the periodic name
            // re-seed when the socket drops, so reconnects don't stack
            // loops or let an old connection's snapshot land late.
            using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var retryNow = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var watchdog = new StreamWatchdog(_time, retryNow.Token);
            _retryNow = retryNow;
            _watchdog = watchdog;
            LinkAttempt++;
            try
            {
                // Address and login are those of now, not of when the client
                // was made: the helm changes both at runtime.
                var stream = _baseUrl.StreamUri();
                using var ws = await ConnectAsync(stream, watchdog.Token);
                using var abort = ws.AbortWhenCancelled(watchdog.Token);
                // The handshake may end well all the same, with the old address
                // or login.
                retryNow.Token.ThrowIfCancellationRequested();
                watchdog.Proved();
                Opened(ws, stream);
                await SubscribeAndSeedAsync(connectionCts.Token);
                await PumpAsync(ws, watchdog, retryNow.Token);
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
                    _backoffLevel = 1;
                    continue;
                }
            }
            catch (Exception ex)
            {
                LogLost(ex, watchdog);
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
            IsConnected = false;
            _dispatcher.ResetOnDisconnect();
            RaiseConnectionChanged();
            await WaitToRetryAsync(RetryDelay(watchdog), retryNow.Token);
        }
    }

    /// <summary>The handshake at <paramref name="stream"/>, with the current
    /// login.</summary>
    private Task<WebSocket> ConnectAsync(Uri stream, CancellationToken ct)
    {
        string? token = _tokens.IsValid ? _tokens.Token : null;
        // Without the token: a log that is shared must hold no credential.
        _logger.LogInformation("Connecting to SignalK at {Uri} (token: {HasToken})",
            stream, token is not null);
        return _connect(SignalKUrls.AppendToken(stream, token), ct);
    }

    private void Opened(WebSocket ws, Uri stream)
    {
        _ws = ws;
        _backoffLevel = 1;
        // Another server may be another vessel's. Until it says which, whose
        // a MOB is stays open.
        if (_server is not null && _server != stream) _dispatcher.SetSelfContext(null);
        _server = stream;
        _logger.LogInformation("Connected to SignalK");
        MarkConnectionOpened();
        RaiseConnectionChanged();
    }

    private async Task SubscribeAndSeedAsync(CancellationToken connection)
    {
        // The server answers each subscribe with its cached values, so every
        // source's first reading from here on is provisional.
        _data.BeginSubscription();
        foreach (var tier in SignalkSubscriptions.Tiers)
            await SendRawAsync(JsonSerializer.Serialize(
                SignalkSubscribeRequest.For(tier.Context, tier.Paths), OnaJsonContext.Default.SignalkSubscribeRequest));

        _seeding.StartOnConnect(connection);
    }

    /// <summary>Works on the messages of an open link until it closes. Throws
    /// when it is given up: by the watchdog, or for
    /// <paramref name="retryNow"/>.</summary>
    private async Task PumpAsync(WebSocket ws, StreamWatchdog watchdog, CancellationToken retryNow)
    {
        var buffer = new byte[ReceiveBufferBytes];
        // UTF-8 bytes are accumulated as-is and fed to the
        // span-based deserializer; a UTF-16 string is only built
        // when an OnRawMessage subscriber needs the text (the
        // RawStream page is rarely open). ArrayBufferWriter grows
        // on demand without the LOH thrash a single contiguous
        // reallocation would cause near the 4 MB cap.
        var messageBuffer = new ArrayBufferWriter<byte>(ReceiveBufferBytes);

        while (ws.State == WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(buffer, watchdog.Token);
            // The address or token changed while this was on its way:
            // it is the old server's.
            if (retryNow.IsCancellationRequested) break;
            watchdog.Heard();

            if (result.MessageType == WebSocketMessageType.Close)
                break;

            messageBuffer.Write(buffer.AsSpan(0, result.Count));

            if (messageBuffer.WrittenCount > MaxMessageBufferBytes)
            {
                _logger.LogWarning(
                    "Message buffer exceeded {Limit} bytes (got {Got}) - dropping and forcing reconnect",
                    MaxMessageBufferBytes, messageBuffer.WrittenCount);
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

    private void LogLost(Exception ex, StreamWatchdog watchdog)
    {
        double retryMs = RetryDelay(watchdog).TotalMilliseconds;
        if (!watchdog.Expired)
        {
            _logger.LogWarning(ex, "SignalK connection lost, reconnecting in {BackoffMs}ms", retryMs);
            return;
        }
        string missing = _ws is null ? "answer to the connect" : watchdog.Suspect ? "answer after a resume" : "data";
        _logger.LogWarning(ex, "No {Missing} from SignalK for {Seconds}s - presuming a dead link, reconnecting in {BackoffMs}ms",
            missing, watchdog.Limit.TotalSeconds, retryMs);
    }

    /// <summary>A link that a resumed page found dead is made again at
    /// once.</summary>
    private TimeSpan RetryDelay(StreamWatchdog watchdog) =>
        watchdog.Suspect
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Backoff.Delay(InitialBackoffMs, _backoffLevel, MaxBackoffMs));

    private async Task WaitToRetryAsync(TimeSpan delay, CancellationToken retryNow)
    {
        try
        {
            await Task.Delay(delay, _time, retryNow);
            _backoffLevel = delay == TimeSpan.Zero ? 1 : _backoffLevel + 1;
        }
        catch (OperationCanceledException)
        {
            // At once, or never when the client is disposed.
            _backoffLevel = 1;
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
        _tokens.OnTokenChanged -= RetryNow;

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

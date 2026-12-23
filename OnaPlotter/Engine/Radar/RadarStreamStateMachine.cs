using Microsoft.Extensions.Logging;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Radar;

/// <summary>
/// One radar's spoke stream: opens sockets through an
/// <see cref="IRadarSpokeTransport"/>, hands their frames to an
/// <see cref="IRadarFrameHandler"/>, and owns the reconnect policy, the
/// stale watchdog and the stream state. The port of
/// <c>radarSpokeSocket.js</c>, with the same rules and constants (the
/// pause differs, see below):
/// <list type="bullet">
/// <item>A picture never outlives its data: a socket close, or
/// <see cref="StaleAfter"/> without a spoke (counted from the last spoke,
/// else from the socket's open, else from its creation, so a handshake
/// that never completes counts too) raises <see cref="PictureLost"/>.</item>
/// <item>A pause (the page hidden) closes the socket and reports closed
/// but keeps the picture, which nobody sees meanwhile. The resume keeps it
/// under the same rule: under <see cref="StaleAfter"/> since its last spoke
/// it stays (<see cref="PictureKept"/>), connecting, never live before a
/// spoke; older, it is lost before anything is drawn. At that age whatever
/// of it no newer spoke painted over goes (<see cref="OldEchoesLost"/>),
/// also under a stream live again. The JS clears at the pause.</item>
/// <item>The age of a spoke is what the monotonic clock says or the wall
/// clock, whichever is more: the first may stand still while the device
/// sleeps. A picture is not kept over a wall clock now before its last
/// spoke. A clock set back during a sleep by less than the sleep hides
/// that much of it; nothing here can tell. A clock set forward ages a live
/// picture once, until its next spoke.</item>
/// <item>A closed socket reconnects after <see cref="FirstBackoff"/>,
/// doubling to <see cref="MaxBackoff"/>; the first frame the handler
/// takes resets the ladder, the open does not (a server that accepts the
/// upgrade and then drops the socket must keep stretching the wait).</item>
/// <item>A frame handler that throws costs its frame, not the socket, as
/// in the JS; it is logged at most once per
/// <see cref="HandlerFailureLogInterval"/>.</item>
/// <item>A socket silent for <see cref="DeadSocketAfter"/> (accepted, or
/// stuck in its handshake) is replaced at once, without a backoff gap:
/// a half-open link never closes, and an attached socket is what keeps
/// mayara's AutoStandby from standing a warming radar down.</item>
/// <item>A 1008 close (signalk-server's "Client cannot keep up with
/// data rate", a link too slow for the radar) after the socket delivered
/// spokes keeps the picture and the state and reopens after
/// <see cref="ThroughputReopenDelay"/>; the stale clock carries over, so
/// the picture still blanks <see cref="StaleAfter"/> after the last spoke.
/// A 1008 before any spoke backs off like any close.</item>
/// <item>A frame the owner painted but could not place
/// (<see cref="RadarFrameOutcome.Unanchored"/>) reports noFix and keeps the
/// picture; the next placed frame reports live. One it painted but cannot
/// draw (<see cref="RadarFrameOutcome.Undrawable"/>) reports noGpu, the
/// same way.</item>
/// <item>A subscriber that throws is logged and costs the stream nothing.
/// Where it left old echoes in the picture, the whole picture goes; until
/// that succeeded no frame is painted and none reports live.</item>
/// <item>States are reported on change only, as the
/// <see cref="SpokeStreamState"/> strings.</item>
/// </list>
/// <para>Unlike the JS, which polls every second, the watchdog is one
/// timer armed for the next deadline, so a stream goes stale exactly
/// <see cref="StaleAfter"/> after its last spoke (JS: within a second
/// after it) and an idle machine arms nothing. It also looks once a second
/// (<see cref="SleepLook"/>), for a picture or a socket aged by a sleep; a
/// frame arms nothing.</para>
/// <para>Single-threaded: every call and callback comes on one thread
/// (Blazor WebAssembly's), as the transport contract promises. An event
/// handler may dispose, pause or resume the machine; the step that raised
/// the event then stops, so nothing is reported about a socket that is
/// gone.</para>
/// <para>A frame allocates nothing here.</para>
/// </summary>
public sealed class RadarStreamStateMachine : IRadarSpokeConnectionEvents, IDisposable
{
    /// <summary>No spoke for this long clears the picture and reports
    /// stale. A radar turns at 12-48 RPM, so this is at least one missed
    /// revolution.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMilliseconds(5000);

    /// <summary>The longest a picture or a silent socket goes unlooked
    /// at.</summary>
    private static readonly TimeSpan SleepLook = TimeSpan.FromSeconds(1);

    /// <summary>A socket silent this long is replaced at once.</summary>
    public static readonly TimeSpan DeadSocketAfter = TimeSpan.FromMilliseconds(30_000);

    /// <summary>Wait before reopening after a 1008 from a socket that
    /// delivered spokes.</summary>
    public static readonly TimeSpan ThroughputReopenDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>First reconnect delay after a close; doubles per failed
    /// attempt up to <see cref="MaxBackoff"/>. A dead radar retried every
    /// 3 s would wake a phone's radio for nothing all night.</summary>
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromMilliseconds(3000);

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMilliseconds(60_000);

    /// <summary>signalk-server's binary stream manager closes a client
    /// whose send buffer stays over 256 KB for 30 frames with this code.</summary>
    public const int CloseTooSlow = 1008;

    private readonly string _radarId;
    private readonly Uri _url;
    private readonly int _spokesPerRevolution;
    private readonly IRadarSpokeTransport _transport;
    private readonly IRadarFrameHandler _frames;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ITimer _watchdog;
    private readonly ITimer _retry;

    private IRadarSpokeConnection? _socket;
    private RadarSocketStats _stats;
    private bool _paused;
    private bool _disposed;
    // The pending retry reopens with the picture kept (a 1008 drop).
    private bool _retryKeepsPicture;
    // Reconnects since the ladder last started over.
    private int _reconnects;
    // The last frame with a usable spoke, the current socket's open and its
    // creation; null = none yet.
    private ClockMoment? _lastSpokeAt;
    private ClockMoment? _openedAt;
    private ClockMoment _createdAt;
    // The last spoke of a picture kept over a pause, while echoes of it may
    // still show; null = none do.
    private ClockMoment? _keptSpokeAt;
    // A PictureLost subscriber threw: the picture may still hold old echoes.
    private bool _clearOwed;
    // Bad frames: once per socket. A too-slow link: once per machine.
    private LogGate _badFrameLog = LogGate.UntilRecovered();
    private LogGate _slowLinkLog = LogGate.Once();
    // Bumped whenever a socket opens or is dropped; see Interrupted.
    private int _generation;
    // A throwing frame handler: once per HandlerFailureLogInterval.
    private LogGate _handlerFailureLog;
    // A throwing subscriber: the same, on its own.
    private LogGate _subscriberFailureLog;

    /// <param name="radarId">Reported with every state and named in the logs.</param>
    /// <param name="url">The spoke URL; it may carry the session token, so
    /// it is never logged.</param>
    /// <param name="spokesPerRevolution">Named in the refusal log.</param>
    /// <param name="paused">The page is hidden: no socket until <see cref="Resume"/>.</param>
    public RadarStreamStateMachine(string radarId, Uri url, int spokesPerRevolution, bool paused,
        IRadarSpokeTransport transport, IRadarFrameHandler frames, TimeProvider time, ILogger logger)
    {
        _radarId = radarId;
        _url = url;
        _spokesPerRevolution = spokesPerRevolution;
        _paused = paused;
        _transport = transport;
        _frames = frames;
        _time = time;
        _logger = logger;
        _handlerFailureLog = LogGate.Interval(HandlerFailureLogInterval, time.TimestampFrequency);
        _subscriberFailureLog = LogGate.Interval(HandlerFailureLogInterval, time.TimestampFrequency);
        _watchdog = time.CreateTimer(static s => ((RadarStreamStateMachine)s!).OnWatchdog(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _retry = time.CreateTimer(static s => ((RadarStreamStateMachine)s!).OnRetryDue(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>(radarId, state) on every state change, state one of the
    /// <see cref="SpokeStreamState"/> strings; the shape
    /// of the overlay host's <c>SpokeStreamStateChanged</c>.</summary>
    public event Action<string, string>? StateChanged;

    /// <summary>The picture no longer describes the stream: clear it.</summary>
    public event Action? PictureLost;

    /// <summary>The picture stays over a gap in the stream: all it shows now
    /// is older than any spoke to come.</summary>
    public event Action? PictureKept;

    /// <summary>What the picture still shows from before the last
    /// <see cref="PictureKept"/> is too old: clear that, keep the rest.</summary>
    public event Action? OldEchoesLost;

    /// <summary>Null until the first report.</summary>
    public RadarStreamState? State { get; private set; }

    /// <summary>Sockets the server closed as too slow (1008) after they
    /// delivered spokes, each reopened with the picture kept: the health
    /// and bench counter for a link too slow for the radar. Counts for the
    /// machine's life (no reopen, pause or replacement resets it).</summary>
    public int ThroughputReconnects { get; private set; }

    /// <summary>Frames whose handler threw (dropped, the socket kept).</summary>
    public int FrameHandlerFailures { get; private set; }

    /// <summary>Shortest gap between two logs of a failing frame handler,
    /// and between two of a failing subscriber;
    /// a radar sends dozens of frames a second.</summary>
    public static readonly TimeSpan HandlerFailureLogInterval = TimeSpan.FromMinutes(1);

    /// <summary>The current socket's diagnostics.</summary>
    public ref readonly RadarSocketStats Stats => ref _stats;

    /// <summary>Opens the first socket; created paused, it reports closed
    /// and waits for <see cref="Resume"/>.</summary>
    public void Connect()
    {
        Open(keepPicture: false);
        if (_paused) SetState(RadarStreamState.Closed);
    }

    /// <summary>The page went hidden: close the socket and any pending
    /// retry, report closed. The picture stays for <see cref="Resume"/> to
    /// judge. Idempotent.</summary>
    public void Pause()
    {
        if (_disposed || _paused) return;
        _paused = true;
        CancelRetry();
        DropSocket();
        SetState(RadarStreamState.Closed);
    }

    /// <summary>The page is visible again: open a socket from the start
    /// of the backoff ladder, the picture kept if its last spoke is under
    /// <see cref="StaleAfter"/> old and lost otherwise. Idempotent.</summary>
    public void Resume()
    {
        if (_disposed || !_paused) return;
        _paused = false;
        ClockMoment now = Now();
        _reconnects = 0;
        bool keep = _lastSpokeAt is { } last && now.Utc >= last.Utc && Age(last, now) < StaleAfter;
        int generation = _generation;
        if (!keep)
        {
            RaisePictureLost();
        }
        else
        {
            // Now, not only with the socket: the picture goes at its age
            // also when the transport throws.
            ArmWatchdog();
            // Equal: no spoke since the last resume, the same old picture.
            if (_keptSpokeAt != _lastSpokeAt)
            {
                _keptSpokeAt = _lastSpokeAt;
                if (!Raise(PictureKept))
                {
                    // Its echoes may not be marked old, so none may stay.
                    keep = false;
                    RaisePictureLost();
                }
            }
        }
        if (Interrupted(generation)) return;
        Open(keep);
        if (keep) SetState(RadarStreamState.Connecting);
    }

    private ClockMoment Now() => ClockMoment.Now(_time);

    private TimeSpan Age(ClockMoment since, ClockMoment now) => now.Since(since, _time);

    /// <summary>Reports the current state again (a consumer that forgot
    /// it asks where the stream stands).</summary>
    public void ReportState()
    {
        if (_disposed || State is not { } state) return;
        RaiseState(state);
    }

    /// <summary>The overlay failed on its own (its map went away): report
    /// <see cref="RadarStreamState.Dropped"/>, then close for good.</summary>
    public void Drop()
    {
        SetState(RadarStreamState.Dropped);
        Dispose();
    }

    /// <summary>Closes for good: no reconnect, no further reports. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _socket?.Close();
        _socket = null;
        _watchdog.Dispose();
        _retry.Dispose();
    }

    void IRadarSpokeConnectionEvents.OnOpened(IRadarSpokeConnection connection)
    {
        if (_disposed || !ReferenceEquals(connection, _socket)) return;
        _openedAt = Now();
    }

    void IRadarSpokeConnectionEvents.OnFrame(IRadarSpokeConnection connection, ReadOnlySpan<byte> frame)
    {
        if (_disposed || !ReferenceEquals(connection, _socket)) return;
        ClockMoment now = Now();
        if (State != RadarStreamState.Stale && (_keptSpokeAt ?? _lastSpokeAt) is { } oldest && Age(oldest, now) >= StaleAfter)
        {
            // The device slept, the watchdog's timer with it: what is too
            // old goes before the new spokes paint into the picture.
            OnWatchdog();
            if (_disposed || !ReferenceEquals(connection, _socket)) return;
        }
        _stats.NoteFrame();
        if (_clearOwed)
        {
            RaisePictureLost();
            if (_clearOwed || _disposed || !ReferenceEquals(connection, _socket)) return;
        }
        RadarFrameOutcome outcome;
        try
        {
            outcome = _frames.HandleFrame(frame, ref _stats);
        }
        catch (Exception ex)
        {
            // A bug in decode or paint costs this frame, never the socket:
            // the JS socket's message listener throws past it and the
            // stream goes on. The frame proves nothing about the stream.
            NoteHandlerFailure(ex);
            return;
        }
        // The first frame the handler took resets the ladder (not the open).
        _reconnects = 0;
        switch (outcome)
        {
            case RadarFrameOutcome.BadFrame:
                if (_badFrameLog.ShouldLog())
                {
                    _logger.LogWarning("Radar {RadarId}: bad spoke frame ({Error})", _radarId, _stats.LastDecodeError);
                }
                break;
            case RadarFrameOutcome.Refused:
                break;
            case RadarFrameOutcome.Painted:
                _lastSpokeAt = now;
                SetState(RadarStreamState.Live);
                break;
            case RadarFrameOutcome.Unanchored:
                // The picture is relative to the antenna: it keeps painting
                // and comes back placed with the next fix.
                _lastSpokeAt = now;
                SetState(RadarStreamState.NoFix);
                break;
            case RadarFrameOutcome.Undrawable:
                _lastSpokeAt = now;
                SetState(RadarStreamState.NoGpu);
                break;
            case RadarFrameOutcome.Unplaced:
                _lastSpokeAt = now;
                if (State == RadarStreamState.NoHeading) break;
                // Whatever was painted under the last heading turns with
                // the boat from here on, so it goes.
                int generation = _generation;
                RaisePictureLost();
                if (Interrupted(generation)) break;
                SetState(RadarStreamState.NoHeading);
                break;
            default:
                throw new InvalidOperationException("Unknown radar frame outcome.");
        }
    }

    void IRadarSpokeConnectionEvents.OnClosed(IRadarSpokeConnection connection, int closeCode, string? reason)
    {
        // A socket replaced or paused closes late; only the current one counts.
        if (_disposed || _paused || !ReferenceEquals(connection, _socket)) return;
        // A too-slow close with nothing delivered may be a server that
        // never streams; that one backs off like any close.
        bool tooSlow = closeCode == CloseTooSlow && _stats.SpokesAccepted > 0;
        if (tooSlow) ThroughputReconnects++;
        _logger.LogInformation(
            "Radar {RadarId}: spoke socket closed {Code} \"{Reason}\" after {LifetimeMs} ms, {Frames} frames, {Accepted} accepted, {ThroughputReconnects} throughput reconnects",
            _radarId, closeCode, reason ?? "", Math.Round(Age(_openedAt ?? _createdAt, Now()).TotalMilliseconds),
            _stats.FramesReceived, _stats.SpokesAccepted, ThroughputReconnects);
        // No picture for a pause during the backoff to keep.
        if (!tooSlow) _lastSpokeAt = null;
        DropSocket();
        if (tooSlow) OnThroughputDrop();
        else OnSocketLost();
    }

    // Logs a throwing frame handler at most once per HandlerFailureLogInterval,
    // with the number of failures kept quiet since.
    private void NoteHandlerFailure(Exception ex)
    {
        FrameHandlerFailures++;
        if (!_handlerFailureLog.ShouldLog(_time.GetTimestamp())) return;
        _logger.LogError(ex, "Radar {RadarId}: spoke frame handler failed; frame dropped, socket kept ({Unlogged} more failures since the last log)",
            _radarId, _handlerFailureLog.Suppressed);
    }

    // The current socket closed: clear, report closed, reconnect with backoff.
    private void OnSocketLost()
    {
        int generation = _generation;
        RaisePictureLost();
        if (Interrupted(generation)) return;
        SetState(RadarStreamState.Closed);
        if (Interrupted(generation) || _paused) return;
        double delayMs = Backoff.Delay(FirstBackoff.TotalMilliseconds, ++_reconnects, MaxBackoff.TotalMilliseconds);
        ScheduleRetry(TimeSpan.FromMilliseconds(delayMs), keepPicture: false);
    }

    // The server dropped a socket that was delivering spokes because the
    // link cannot carry the data rate: keep picture and state, reopen soon.
    private void OnThroughputDrop()
    {
        if (_slowLinkLog.ShouldLog())
        {
            _logger.LogWarning("Radar {RadarId}: server dropped the spoke stream: link too slow for the radar data rate (code 1008)", _radarId);
        }
        ScheduleRetry(ThroughputReopenDelay, keepPicture: true);
    }

    // Opens a socket unless one is open, the page is paused or the machine
    // is gone. keepPicture (a reopen after a 1008, a resume with a fresh
    // picture): state and last-spoke time carry over, so the stale clock
    // still runs from the last spoke.
    private void Open(bool keepPicture)
    {
        if (_disposed || _paused || _socket is not null) return;
        _stats = default;
        _badFrameLog.Recover();
        _openedAt = null;
        _createdAt = Now();
        _socket = _transport.Open(_url, this);
        _generation++;
        if (!keepPicture)
        {
            _lastSpokeAt = null;
            SetState(RadarStreamState.Connecting);
        }
        ArmWatchdog();
    }

    private void OnRetryDue()
    {
        if (_disposed) return;
        // Gone stale in the wait, there is no picture whose clock to keep: on
        // it the new socket would be replaced as silent long too soon. After
        // a sleep this timer may come before the watchdog's.
        if (_retryKeepsPicture) OnWatchdog();
        Open(_retryKeepsPicture && State != RadarStreamState.Stale);
    }

    private void OnWatchdog()
    {
        if (_disposed || !Watching) return;
        ClockMoment now = Now();
        TimeSpan silent = Age(SilenceStart(), now);
        if (State == RadarStreamState.Stale)
        {
            if (silent >= DeadSocketAfter)
            {
                ReplaceSilentSocket(silent);
                return;
            }
        }
        else if (silent >= StaleAfter)
        {
            int generation = _generation;
            RaisePictureLost();
            if (Interrupted(generation)) return;
            SetState(RadarStreamState.Stale);
            if (Interrupted(generation)) return;
        }
        else if (_keptSpokeAt is { } kept && Age(kept, now) >= StaleAfter)
        {
            _keptSpokeAt = null;
            if (!Raise(OldEchoesLost)) RaisePictureLost();
        }
        ArmWatchdog();
    }

    // The current socket stayed silent for DeadSocketAfter, accepted or
    // still in its handshake: a fresh one, at once, from the bottom of the
    // ladder. The picture went with the stale report.
    private void ReplaceSilentSocket(TimeSpan silent)
    {
        _logger.LogWarning(
            "Radar {RadarId}: replacing silent spoke socket ({Handshake}), silent {SilentMs} ms, {Frames} frames, {Accepted} accepted, {Dropped} dropped; last rejected: {LastReject}",
            _radarId, _openedAt is null ? "handshake never completed" : "open", Math.Round(silent.TotalMilliseconds),
            _stats.FramesReceived, _stats.SpokesAccepted, _stats.SpokesRejected, _stats.DescribeLastReject(_spokesPerRevolution));
        DropSocket();
        _reconnects = 0;
        Open(keepPicture: false);
    }

    // Whether time can change anything: a socket goes stale or is replaced,
    // and a picture ages without one too (the wait for a 1008 reopen). What a
    // pause keeps is for the resume to judge.
    private bool Watching => !_paused
        && (_socket is not null || (_lastSpokeAt is not null && State != RadarStreamState.Stale));

    // Arms the watchdog for the next deadline: stale StaleAfter after the
    // silence began (sooner for a kept picture's echoes, which are never
    // newer), the socket replaced DeadSocketAfter after it once stale
    // (nothing is kept then).
    private void ArmWatchdog()
    {
        if (_disposed) return;
        if (!Watching)
        {
            _watchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        TimeSpan limit = State == RadarStreamState.Stale ? DeadSocketAfter : StaleAfter;
        // Whole milliseconds, rounded up: a system timer that fires a
        // fraction early then finds the deadline passed instead of
        // re-arming for the remainder over and over.
        double dueMs = Math.Ceiling((limit - Age(_keptSpokeAt ?? SilenceStart(), Now())).TotalMilliseconds);
        // The timer stands still while the device sleeps. Looking once a
        // second, an old picture goes, and a dead socket is replaced, within
        // one of waking.
        dueMs = Math.Min(dueMs, SleepLook.TotalMilliseconds);
        _watchdog.Change(TimeSpan.FromMilliseconds(Math.Max(0, dueMs)), Timeout.InfiniteTimeSpan);
    }

    private ClockMoment SilenceStart() => _lastSpokeAt ?? _openedAt ?? _createdAt;

    private void ScheduleRetry(TimeSpan delay, bool keepPicture)
    {
        _retryKeepsPicture = keepPicture;
        _retry.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void CancelRetry() => _retry.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    // Forgets and closes the current socket; its late events find it
    // replaced and do nothing.
    private void DropSocket()
    {
        var socket = _socket;
        _socket = null;
        _generation++;
        socket?.Close();
        ArmWatchdog();
    }

    // Whether an event handler raised since `generation` disposed the
    // machine or opened or dropped a socket (a pause, a resume); the step
    // that raised it then stops, so it reports nothing about a socket that
    // is gone.
    private bool Interrupted(int generation) => _disposed || generation != _generation;

    private void RaisePictureLost()
    {
        if (_disposed) return;
        _keptSpokeAt = null;
        _clearOwed = !Raise(PictureLost);
    }

    // Every event is raised through these two: a subscriber that throws must
    // not cost the stream the retry, the watchdog or the socket its step
    // sets up next. False when one threw.
    private bool Raise(Action? handlers)
    {
        try
        {
            handlers?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            NoteSubscriberFailure(ex);
            return false;
        }
    }

    private void RaiseState(RadarStreamState state)
    {
        try
        {
            StateChanged?.Invoke(_radarId, state.ToWire());
        }
        catch (Exception ex)
        {
            NoteSubscriberFailure(ex);
        }
    }

    private void NoteSubscriberFailure(Exception ex)
    {
        if (!_subscriberFailureLog.ShouldLog(_time.GetTimestamp())) return;
        _logger.LogHandledError($"Radar {_radarId}: a subscriber of the spoke stream failed ({_subscriberFailureLog.Suppressed} more failures since the last log)", ex);
    }

    private void SetState(RadarStreamState state)
    {
        if (_disposed || State == state) return;
        State = state;
        RaiseState(state);
    }
}

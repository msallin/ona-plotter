using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Radar;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// <see cref="RadarSpokeStream"/> over a scripted <see cref="WebSocket"/>:
/// the close paths of the browser runtime, as recorded in Chromium,
/// pinned without a browser, and the closing-handshake reply.
/// <list type="bullet">
/// <item>1000 and 1005 (no code) come back as a Close message, state
/// CloseReceived.</item>
/// <item>Every other code (1008, 1011, 1001) throws a
/// <see cref="WebSocketException"/> whose message is the reason, with
/// <see cref="WebSocket.CloseStatus"/> and the description still set and
/// the state CloseReceived.</item>
/// <item>A dropped link throws with CloseStatus 1006 and state CloseReceived;
/// an aborted socket throws with no CloseStatus.</item>
/// </list>
/// </summary>
public partial class RadarSpokeStreamTests
{
    private static readonly Uri FakeUrl = new("ws://boat.local/signalk/v2/api/vessels/self/radars/r1/spokes");

    /// <summary>One receive step of <see cref="ScriptedWebSocket"/>.</summary>
    internal abstract record ReceiveStep;

    internal sealed record FrameStep(byte[] Data) : ReceiveStep;

    /// <summary>The Close message path (1000 / 1005 in the browser).</summary>
    internal sealed record CloseMessageStep(WebSocketCloseStatus Status, string? Description) : ReceiveStep;

    /// <summary>The throwing path: the receive fails, leaving
    /// <paramref name="Status"/> (null: none) and <paramref name="State"/>.</summary>
    internal sealed record ThrowStep(int? Status, string Description, WebSocketState State) : ReceiveStep;

    /// <summary>A receive failing with an exception the runtime does not
    /// classify as a WebSocketException.</summary>
    internal sealed record ExceptionStep(Exception Error) : ReceiveStep;

    /// <summary>A <see cref="WebSocket"/> that plays receive steps in order,
    /// then waits for cancellation, and records the close reply.</summary>
    internal sealed class ScriptedWebSocket(params ReceiveStep[] steps) : WebSocket
    {
        private readonly Queue<ReceiveStep> _steps = new(steps);
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _status;
        private string? _description;

        public readonly TaskCompletionSource<WebSocketCloseStatus> CloseReplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HangCloseReply { get; init; }
        /// <summary>An abort disposes the socket under a waiting receive
        /// before its cancellation is seen.</summary>
        public bool AbortDisposesReceive { get; init; }
        public Exception? CloseReplyThrows { get; init; }
        /// <summary>Runs as a receive ends, before its result is seen.</summary>
        public Action? BeforeStep { get; init; }

        public override WebSocketCloseStatus? CloseStatus => _status;
        public override string? CloseStatusDescription => _description;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (!_steps.TryDequeue(out var step))
            {
                if (AbortDisposesReceive)
                {
                    await _aborted.Task;
                    throw new ObjectDisposedException(nameof(WebSocket));
                }
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
            BeforeStep?.Invoke();
            switch (step)
            {
                case FrameStep f:
                    f.Data.CopyTo(buffer);
                    return new ValueWebSocketReceiveResult(f.Data.Length, WebSocketMessageType.Binary, true);
                case CloseMessageStep c:
                    _state = WebSocketState.CloseReceived;
                    _status = c.Status;
                    _description = c.Description;
                    return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
                case ThrowStep t:
                    _state = t.State;
                    _status = t.Status is int code ? (WebSocketCloseStatus)code : null;
                    _description = t.Status is null ? null : t.Description;
                    throw new WebSocketException(WebSocketError.NativeError, t.Description);
                case ExceptionStep e:
                    _state = WebSocketState.Aborted;
                    throw e.Error;
                default:
                    throw new InvalidOperationException($"unknown step {step}");
            }
        }

        public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            CloseReplied.TrySetResult(closeStatus);
            if (CloseReplyThrows is { } ex) throw ex;
            if (HangCloseReply) await Task.Delay(Timeout.Infinite, cancellationToken);
            _state = WebSocketState.Closed;
        }

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _aborted.TrySetResult();
        }

        public override void Dispose() => Disposed.TrySetResult();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private static RadarSpokeStream Scripted(WebSocket ws, TimeProvider? time = null, ILogger? logger = null)
        => new(logger ?? new RecordingLogger<RadarSpokeStream>(), time ?? new FakeTimeProvider(), (_, _) => Task.FromResult(ws));

    public enum ClosePath { Message, Throws }

    [Test]
    // The Close message path: 1000 with its reason, 1005 without a code.
    [Arguments(ClosePath.Message, 1000, "done", WebSocketState.CloseReceived, "close 1000 done", 1000)]
    [Arguments(ClosePath.Message, 1005, null, WebSocketState.CloseReceived, "close 1005 ", 1000)]
    // The throwing path: the code survives in CloseStatus and is echoed.
    [Arguments(ClosePath.Throws, 1008, "Client cannot keep up with data rate", WebSocketState.CloseReceived,
        "close 1008 Client cannot keep up with data rate", 1008)]
    [Arguments(ClosePath.Throws, 1011, "radar gone", WebSocketState.CloseReceived, "close 1011 radar gone", 1011)]
    [Arguments(ClosePath.Throws, 1001, "Stream ended", WebSocketState.CloseReceived, "close 1001 Stream ended", 1001)]
    // A dropped link reads 1006, which no close frame may carry: 1000 back.
    [Arguments(ClosePath.Throws, 1006, "", WebSocketState.CloseReceived, "close 1006 ", 1000)]
    // Outside the codes a close frame may carry, either side.
    [Arguments(ClosePath.Throws, 999, "", WebSocketState.CloseReceived, "close 999 ", 1000)]
    [Arguments(ClosePath.Throws, 5000, "", WebSocketState.CloseReceived, "close 5000 ", 1000)]
    // An aborted socket with no status: 1006, nothing to answer.
    [Arguments(ClosePath.Throws, -1, "", WebSocketState.Aborted, "close 1006 ", -1)]
    public async Task EveryBrowserClosePath_ReportsItsCode_AndAnswersAServerClose(
        ClosePath path, int status, string? reason, WebSocketState stateAfter, string expected, int reply)
    {
        ReceiveStep close = path == ClosePath.Message
            ? new CloseMessageStep((WebSocketCloseStatus)status, reason)
            : new ThrowStep(status < 0 ? null : status, reason ?? "", stateAfter);
        var ws = new ScriptedWebSocket(new FrameStep([1, 2, 3]), close);
        var (_, listener) = Open(FakeUrl, Scripted(ws));
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 3");
        await Assert.That(await listener.NextAsync()).IsEqualTo(expected);
        await ws.Disposed.Task.WaitAsync(Bound);
        if (reply < 0)
        {
            await Assert.That(ws.CloseReplied.Task.IsCompleted).IsFalse();
        }
        else
        {
            await Assert.That((int)await ws.CloseReplied.Task.WaitAsync(Bound)).IsEqualTo(reply);
        }
        await Assert.That(listener.TryNext(out _)).IsFalse();
        await Assert.That(listener.CalledInsideOpen).IsFalse();
    }

    [Test]
    public async Task AHangingCloseReply_IsReportedFirst_AndGivenUpAfterTheTimeout()
    {
        // A link that died just after the server's close: the reply never
        // goes out. The state machine heard about the close already; the
        // socket is let go CloseReplyTimeout later.
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var ws = new ScriptedWebSocket(new ThrowStep(1008, "Client cannot keep up with data rate", WebSocketState.CloseReceived))
        {
            HangCloseReply = true,
        };
        var (_, listener) = Open(FakeUrl, Scripted(ws, time));
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1008 Client cannot keep up with data rate");
        await ws.CloseReplied.Task.WaitAsync(Bound);
        time.Advance(RadarSpokeStream.CloseReplyTimeout - TimeSpan.FromMilliseconds(1));
        await Assert.That(ws.Disposed.Task.IsCompleted).IsFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AFailingCloseReply_StaysInsideTheTransport(bool unexpected)
    {
        // An expected failure (the server already gone) is silent; anything
        // else is logged. Neither reaches the owner, which already has its
        // OnClosed.
        var log = new RecordingLogger<RadarSpokeStream>();
        var ws = new ScriptedWebSocket(new CloseMessageStep(WebSocketCloseStatus.NormalClosure, "bye"))
        {
            CloseReplyThrows = unexpected ? new InvalidOperationException("state") : new WebSocketException("gone"),
        };
        var (_, listener) = Open(FakeUrl, Scripted(ws, logger: log));
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1000 bye");
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(listener.TryNext(out _)).IsFalse();
        await Assert.That(log.Entries.Count).IsEqualTo(unexpected ? 1 : 0);
    }

    [Test]
    public async Task ACloseFromTheOwner_IsNotAnsweredAsAServerClose()
    {
        // Our own Close aborts the socket; no reply, no report.
        var ws = new ScriptedWebSocket();
        var (connection, listener) = Open(FakeUrl, Scripted(ws));
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        connection.Close();
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(ws.CloseReplied.Task.IsCompleted).IsFalse();
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AFailedHandshake_Reports1006_WithoutAnOpen(bool cannotOpen)
    {
        // A connect failure (refused, 401) as the browser surfaces it, and a
        // socket that cannot be opened at all (warned).
        var log = new RecordingLogger<RadarSpokeStream>();
        Exception failure = cannotOpen ? new PlatformNotSupportedException("no sockets") : new WebSocketException("net_webstatus_ConnectFailure");
        var stream = new RadarSpokeStream(log, new FakeTimeProvider(), (_, _) => Task.FromException<WebSocket>(failure));
        var (_, listener) = Open(FakeUrl, stream);
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1006 ");
        await Assert.That(log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(cannotOpen ? 1 : 0);
    }

    // A secret as a socket exception might quote it.
    private const string TokenInUrl = "ws://boat.local/spokes?token=eyJ.secret";

    [Test]
    public async Task AnyHandshakeFailure_Reports1006_AndLogsOnlyItsType()
    {
        // An exception no rule names (here one quoting the URL) must still
        // close the socket for the caller, and its message, which can carry
        // the token, must stay out of the log.
        var log = new RecordingLogger<RadarSpokeStream>();
        var stream = new RadarSpokeStream(log, new FakeTimeProvider(),
            (_, _) => Task.FromException<WebSocket>(new InvalidCastException($"cannot open {TokenInUrl}")));
        var (_, listener) = Open(FakeUrl, stream);
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1006 ");
        await Assert.That(log.Entries.Single().Message).IsEqualTo("Radar spoke socket cannot be opened: InvalidCastException");
    }

    [Test]
    public async Task AnUnclassifiedSocketFailure_Reports1006_AndLogsOnlyItsType()
    {
        var log = new RecordingLogger<RadarSpokeStream>();
        var ws = new ScriptedWebSocket(new FrameStep([1]), new ExceptionStep(new IOException($"reset by {TokenInUrl}")));
        var (_, listener) = Open(FakeUrl, Scripted(ws, logger: log));
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 1");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1006 ");
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(log.Entries.Single().Message).IsEqualTo("Radar spoke socket failed: IOException");
    }

    [Test]
    public async Task AnUnexpectedCloseReplyFailure_LogsOnlyItsType()
    {
        var log = new RecordingLogger<RadarSpokeStream>();
        var ws = new ScriptedWebSocket(new CloseMessageStep(WebSocketCloseStatus.NormalClosure, "bye"))
        {
            CloseReplyThrows = new InvalidOperationException($"bad state for {TokenInUrl}"),
        };
        var (_, listener) = Open(FakeUrl, Scripted(ws, logger: log));
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1000 bye");
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(log.Entries.Single().Message).IsEqualTo("Radar spoke socket close reply failed: InvalidOperationException");
    }

    [Test]
    public async Task CloseDuringAHandshake_CancelsIt_AndReportsNothing()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new RadarSpokeStream(new RecordingLogger<RadarSpokeStream>(), new FakeTimeProvider(), async (_, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                cancelled.TrySetResult();
            }
            throw new InvalidOperationException("unreachable");
        });
        var (connection, listener) = Open(FakeUrl, stream);
        await started.Task.WaitAsync(Bound);
        connection.Close();
        connection.Close();                                     // idempotent
        await cancelled.Task.WaitAsync(Bound);
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }

    [Test]
    public async Task ACloseRightAfterTheOpen_NeverConnects()
    {
        int connects = 0;
        var stream = new RadarSpokeStream(new RecordingLogger<RadarSpokeStream>(), new FakeTimeProvider(), (_, _) =>
        {
            connects++;
            return Task.FromResult<WebSocket>(new ScriptedWebSocket());
        });
        var (connection, listener) = Open(FakeUrl, stream);
        connection.Close();
        await Task.Yield();
        await Assert.That(connects).IsEqualTo(0);
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }

    [Test]
    public async Task ACloseAsTheHandshakeCompletes_LetsTheSocketGoUnreported()
    {
        var ws = new ScriptedWebSocket(new FrameStep([1]));
        IRadarSpokeConnection? connection = null;
        var stream = new RadarSpokeStream(new RecordingLogger<RadarSpokeStream>(), new FakeTimeProvider(), (_, _) =>
        {
            connection!.Close();
            return Task.FromResult<WebSocket>(ws);
        });
        (connection, var listener) = Open(FakeUrl, stream);
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }

    [Test]
    public async Task ACloseFromTheOpenedReport_ReadsNoFrame()
    {
        bool read = false;
        var ws = new ScriptedWebSocket(new FrameStep([1])) { BeforeStep = () => read = true };
        var listener = new Listener { OnOpenedAction = static c => c.Close() };
        Scripted(ws).Open(FakeUrl, listener);
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(listener.TryNext(out _)).IsFalse();
        await Assert.That(read).IsFalse();
    }

    // The runtime had the frame, or the failure, before it saw the abort.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AReceiveThatEndsAsTheOwnerCloses_IsNotReported(bool fails)
    {
        IRadarSpokeConnection? connection = null;
        ReceiveStep last = fails ? new ThrowStep(null, "aborted", WebSocketState.Aborted) : new FrameStep([1, 2]);
        var ws = new ScriptedWebSocket(last) { BeforeStep = () => connection!.Close() };
        (connection, var listener) = Open(FakeUrl, Scripted(ws));
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }

    [Test]
    public async Task ACloseFromTheOwner_UnderAWaitingReceive_IsNoLostLink()
    {
        var log = new RecordingLogger<RadarSpokeStream>();
        var ws = new ScriptedWebSocket(new FrameStep([1])) { AbortDisposesReceive = true };
        var (connection, listener) = Open(FakeUrl, Scripted(ws, logger: log));
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 1");
        connection.Close();
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(listener.TryNext(out _)).IsFalse();
        await Assert.That(log.Entries.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AThrowingCallback_Reports1011_AndNothingFollows()
    {
        var log = new RecordingLogger<RadarSpokeStream>();
        var ws = new ScriptedWebSocket(new FrameStep([1]), new FrameStep([2, 3]));
        var listener = new Listener { OnFrameAction = static _ => throw new InvalidOperationException("paint bug") };
        Scripted(ws, logger: log).Open(FakeUrl, listener);
        await ws.Disposed.Task.WaitAsync(Bound);

        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 1");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1011 paint bug");
        await Assert.That(listener.TryNext(out _)).IsFalse();
        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task AnOwnerThatFailsOnTheClose_IsLogged_AndTheSocketIsLetGo()
    {
        var log = new RecordingLogger<RadarSpokeStream>();
        var ws = new ScriptedWebSocket(new CloseMessageStep(WebSocketCloseStatus.NormalClosure, "bye"));
        var stream = Scripted(ws, logger: log);
        var listener = new Listener { OnClosedThrows = new InvalidOperationException("owner failed") };
        stream.Open(FakeUrl, listener);
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1000 bye");
        await ws.Disposed.Task.WaitAsync(Bound);
        await Assert.That(ws.CloseReplied.Task.IsCompleted).IsTrue();
        await Assert.That(log.Entries.Single(e => e.Level == LogLevel.Error).Message).IsEqualTo("Radar spoke socket close handler failed");
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }
}

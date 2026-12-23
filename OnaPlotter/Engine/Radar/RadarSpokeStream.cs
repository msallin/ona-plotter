using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Radar;

/// <summary>
/// The <see cref="IRadarSpokeTransport"/> over <see cref="ClientWebSocket"/>.
/// In Blazor WebAssembly that is the browser's own WebSocket underneath,
/// so it carries the same credentials the JS spoke socket does: the
/// <c>JAUTHENTICATION</c> cookie on a same-origin upgrade, or the
/// <c>?token=</c> the URL holds (headers cannot be set, in either).
/// <para>Close codes, as the browser runtime surfaces them: a 1000 or
/// 1005 close comes back from <c>ReceiveAsync</c> as a Close message (a
/// close without a code reads 1005 there, 1000 on the server runtime);
/// any other code (1008 too slow, 1011, 1001 stream ended) throws a
/// <see cref="WebSocketException"/> whose message is the close reason,
/// with <see cref="WebSocket.CloseStatus"/> still holding the code; a
/// dropped link throws with the status 1006 or none, and a refused or
/// 401 handshake fails the connect. All of them report the code through
/// <see cref="IRadarSpokeConnectionEvents.OnClosed"/>.</para>
/// <para>A close the server started is answered with a close frame once
/// the report is out (the closing handshake), at most
/// <see cref="CloseReplyTimeout"/> long and never failing the socket's
/// owner: the reply is a courtesy to the server, the stream is over
/// either way.</para>
/// <para>One connection's loop owns one receive buffer, grown by
/// doubling for a larger frame up to <see cref="MaxFrameBytes"/>, so
/// frames are delivered whole without a copy per frame. A frame past
/// that cap closes the socket as 1009 (message too big).</para>
/// </summary>
public sealed class RadarSpokeStream : IRadarSpokeTransport
{
    /// <summary>First receive buffer: a few spoke frames (a recreational
    /// radar sends 15-30 KB per frame).</summary>
    public const int InitialBufferBytes = 64 * 1024;

    /// <summary>Largest spoke frame accepted. A radar frame is tens of
    /// kilobytes; a server streaming without end-of-message would
    /// otherwise grow the buffer until the WASM heap is gone.</summary>
    public const int MaxFrameBytes = 4 * 1024 * 1024;

    /// <summary>Reported for a socket that ends without a close frame or
    /// never opens (RFC 6455 1006, as browsers report it).</summary>
    public const int AbnormalClosure = 1006;

    /// <summary>Reported for a frame over <see cref="MaxFrameBytes"/>
    /// (RFC 6455 1009).</summary>
    public const int MessageTooBig = 1009;

    /// <summary>Reported when the frame handler itself threw; the state
    /// machine then treats the socket as closed by the server.</summary>
    public const int InternalError = 1011;

    /// <summary>Longest wait for the close frame answering a server's
    /// close to go out; a dead link gives up then.</summary>
    public static readonly TimeSpan CloseReplyTimeout = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;

    public RadarSpokeStream(ILogger<RadarSpokeStream> logger, TimeProvider time)
        : this(logger, time, WebSocketCancellation.ConnectClientAsync)
    {
    }

    /// <summary>A transport logging to a logger of the caller's (the map
    /// page's, for the GL chart's radar layer).</summary>
    internal RadarSpokeStream(ILogger logger, TimeProvider time)
        : this(logger, time, WebSocketCancellation.ConnectClientAsync)
    {
    }

    /// <summary>Tests: <paramref name="connect"/> stands in for the
    /// <see cref="ClientWebSocket"/> handshake and returns the open socket.</summary>
    internal RadarSpokeStream(ILogger logger, TimeProvider time, Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        _logger = logger;
        _time = time;
        _connect = connect;
    }

    public IRadarSpokeConnection Open(Uri url, IRadarSpokeConnectionEvents events)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(events);
        var connection = new Connection(this, events);
        connection.Start(url);
        return connection;
    }

    // RFC 6455 7.4: codes a close frame may carry. 1005, 1006 and 1015 only
    // describe a close locally; 1004 is reserved.
    private static bool IsSendable(int code) => code is >= 1000 and <= 4999 and not (1004 or 1005 or 1006 or 1015);

    private sealed class Connection(RadarSpokeStream owner, IRadarSpokeConnectionEvents events) : IRadarSpokeConnection
    {
        // Cancels the handshake or the pending receive on Close. Never
        // disposed: it owns no timer or wait handle, and a Close racing the
        // end of the loop must find it usable.
        private readonly CancellationTokenSource _cts = new();
        private volatile WebSocket? _ws;
        // 1 once closed, by Close or by the one OnClosed report; set
        // atomically, so "one OnClosed, none after Close" holds on any
        // thread (the tests run the loop on the thread pool).
        private int _closed;

        private ILogger Logger => owner._logger;

        private bool IsClosed => Volatile.Read(ref _closed) != 0;

        private bool TryMarkClosed() => Interlocked.Exchange(ref _closed, 1) == 0;

        public void Start(Uri url) => _ = RunAsync(url);

        public void Close()
        {
            if (!TryMarkClosed()) return;
            _cts.Cancel();
            // At once: see WebSocketCancellation.AbortWhenCancelled.
            _ws?.Abort();
        }

        private async Task RunAsync(Uri url)
        {
            // The contract: no callback inside Open. Everything below runs
            // after the caller has stored this connection.
            await Task.Yield();
            if (IsClosed) return;
            WebSocket? ws = await ConnectAsync(url);
            if (ws is null) return;
            using (ws)
            {
                _ws = ws;
                try
                {
                    // A Close between the handshake and here missed this
                    // socket with its Abort.
                    if (IsClosed) return;
                    if (!Deliver(ws, opened: true, default)) return;
                    await ReceiveAsync(ws);
                }
                catch (OperationCanceledException) when (IsClosed)
                {
                    // Closed by the caller: nothing more to report.
                }
                catch (ObjectDisposedException) when (IsClosed)
                {
                    // Abort raced the receive; closed by the caller as well.
                }
                catch (Exception ex) when (!IsClosed)
                {
                    // Neither a WebSocketException nor a close: the socket
                    // failed in a way the runtime does not classify. To the
                    // caller it is a lost link. The type only: a socket
                    // exception's message can quote the URL and its token.
                    Logger.LogWarning("Radar spoke socket failed: {ErrorType}", ex.GetType().Name);
                    Report(ws, AbnormalClosure);
                }
                finally
                {
                    _ws = null;
                }
            }
        }

        // The open socket, or null when the handshake failed (reported) or
        // the caller closed the connection meanwhile.
        private async Task<WebSocket?> ConnectAsync(Uri url)
        {
            try
            {
                return await owner._connect(url, _cts.Token);
            }
            catch (Exception) when (IsClosed)
            {
                // Closed by the caller while connecting (usually a cancelled
                // handshake): nothing to report, whatever the failure.
                return null;
            }
            catch (WebSocketException)
            {
                // Refused, a 401 on the upgrade, or a dead link: the browser
                // tells no more than "connect failure", as it does JS.
                ReportCode(AbnormalClosure, null);
                return null;
            }
            catch (Exception ex) when (!IsClosed)
            {
                // Anything else (a URL or platform the socket cannot open at
                // all) is still a closed socket to the caller, retried with
                // backoff: an unreported failure would leave it connecting
                // until the 30 s replacement. The type only: the message can
                // quote the URL and its token.
                Logger.LogWarning("Radar spoke socket cannot be opened: {ErrorType}", ex.GetType().Name);
                ReportCode(AbnormalClosure, null);
                return null;
            }
        }

        // Raises OnOpened or OnFrame. A throwing callback is a bug (decode
        // and paint do not throw by design); it is reported as a server
        // error, so the state machine clears the picture and reconnects with
        // backoff instead of keeping a socket that silently stopped. False
        // when the socket is done.
        private bool Deliver(WebSocket ws, bool opened, ReadOnlySpan<byte> frame)
        {
            try
            {
                if (opened) events.OnOpened(this);
                else events.OnFrame(this, frame);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Radar spoke socket callback failed; closing the spoke socket");
                ws.Abort();
                ReportCode(InternalError, ex.Message);
                return false;
            }
            return !IsClosed;
        }

        private async Task ReceiveAsync(WebSocket ws)
        {
            byte[] buffer = new byte[InitialBufferBytes];
            int filled = 0;
            while (true)
            {
                ValueWebSocketReceiveResult result;
                try
                {
                    result = await ws.ReceiveAsync(buffer.AsMemory(filled), _cts.Token);
                }
                catch (WebSocketException)
                {
                    // The browser's path for every close but 1000 / 1005,
                    // with the code in CloseStatus; else a dropped link.
                    Report(ws, AbnormalClosure);
                    await ReplyToCloseAsync(ws);
                    return;
                }
                if (IsClosed) return;
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Report(ws, (int)WebSocketCloseStatus.Empty);
                    await ReplyToCloseAsync(ws);
                    return;
                }
                filled += result.Count;
                if (result.EndOfMessage)
                {
                    // A text message is no spoke frame: the JS socket, which
                    // takes binary as ArrayBuffer, decodes it to no spokes.
                    // Delivered empty, it still counts as a frame.
                    bool binary = result.MessageType == WebSocketMessageType.Binary;
                    if (!Deliver(ws, opened: false, binary ? buffer.AsSpan(0, filled) : default)) return;
                    filled = 0;
                    continue;
                }
                if (filled < buffer.Length) continue;
                if (buffer.Length >= MaxFrameBytes)
                {
                    ws.Abort();
                    ReportCode(MessageTooBig, $"spoke frame over {MaxFrameBytes} bytes");
                    return;
                }
                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, MaxFrameBytes));
            }
        }

        // The closing handshake for a close the server started: echo its code
        // (1000 for one a close frame cannot carry), bounded by
        // CloseReplyTimeout. Runs after OnClosed, so the owner never waits on
        // it, and nothing it throws reaches the owner.
        private async Task ReplyToCloseAsync(WebSocket ws)
        {
            if (ws.State != WebSocketState.CloseReceived) return;
            var status = ws.CloseStatus is { } s && IsSendable((int)s) ? s : WebSocketCloseStatus.NormalClosure;
            using var timeout = new CancellationTokenSource(CloseReplyTimeout, owner._time);
            try
            {
                await ws.CloseOutputAsync(status, null, timeout.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The server or the link went first, or the reply timed out:
                // the stream ended all the same.
            }
            catch (Exception ex)
            {
                // The type only, as for every socket failure (see above).
                Logger.LogWarning("Radar spoke socket close reply failed: {ErrorType}", ex.GetType().Name);
            }
        }

        // The code the socket ended with, from the close frame when there
        // was one (see the class remarks for how the browser surfaces it).
        private void Report(WebSocket ws, int fallback)
            => ReportCode(ws.CloseStatus is { } status ? (int)status : fallback, ws.CloseStatusDescription);

        private void ReportCode(int code, string? reason)
        {
            if (!TryMarkClosed()) return;
            try
            {
                events.OnClosed(this, code, reason);
            }
            catch (Exception ex)
            {
                // The socket is over and nothing is left to report; the loop's
                // task is discarded, so this is where the bug becomes visible.
                Logger.LogError(ex, "Radar spoke socket close handler failed");
            }
        }
    }
}

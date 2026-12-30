using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Radar;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// <see cref="RadarSpokeStream"/> against a real WebSocket peer: whole
/// binary frames (fragmented, larger than the buffer), the close code and
/// reason (1008 included), a dropped link, a refused or 401 handshake, the
/// oversize cap, a throwing callback, and that nothing is reported inside
/// <c>Open</c> or after <c>Close</c>. The handshakes and the dropped link
/// run on loopback; the frames go through memory
/// (<see cref="MemoryLink"/>), where a large one does not take a thread
/// hop per network read.
/// <para>On the server runtime a 1008 close comes back from
/// <c>ReceiveAsync</c> as a Close message; in the browser it throws with
/// <c>CloseStatus</c> set. Both reach the same report; the browser path was
/// checked in Chromium against signalk-server and a server sending the
/// same close frames.</para>
/// <para>The transport's loop runs between the steps of a test, as in the
/// browser: the listener queues its events, and every wait has a 10 s
/// bound.</para>
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public partial class RadarSpokeStreamTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>One-connection WebSocket server: accepts the upgrade (or
    /// refuses it, <see cref="RefuseAsync"/>), then hands the server
    /// socket to the test.</summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private TcpClient? _client;

        public LoopbackServer() => _listener.Start();

        public Uri Url => new($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/signalk/v2/api/vessels/self/radars/r1/spokes");

        public async Task<WebSocket> AcceptAsync()
        {
            var stream = await AcceptTcpAsync();
            string key = await ReadUpgradeKeyAsync(stream);
            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            return WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
        }

        /// <summary>Answers the upgrade with an HTTP error, as
        /// signalk-server does for a missing or bad token.</summary>
        public async Task RefuseAsync(int status)
        {
            var stream = await AcceptTcpAsync();
            await ReadUpgradeKeyAsync(stream);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Unauthorized\r\nContent-Length: 0\r\n\r\n"));
            _client!.Close();
        }

        /// <summary>Accepts TCP and never answers: a handshake on a dead link.
        /// Signals <paramref name="requestSeen"/> once the upgrade request
        /// arrived; completes once the client side goes away.</summary>
        public async Task AcceptSilentlyUntilClosedAsync(TaskCompletionSource requestSeen)
        {
            var stream = await AcceptTcpAsync();
            var buffer = new byte[4096];
            while (await stream.ReadAsync(buffer) > 0) requestSeen.TrySetResult();
        }

        /// <summary>Drops the TCP connection without a close frame.</summary>
        public void DropLink() => _client!.Client.Close(0);

        private async Task<NetworkStream> AcceptTcpAsync()
        {
            using var cts = new CancellationTokenSource(Bound);
            _client = await _listener.AcceptTcpClientAsync(cts.Token);
            return _client.GetStream();
        }

        private static async Task<string> ReadUpgradeKeyAsync(NetworkStream stream)
        {
            var request = new StringBuilder();
            var one = new byte[1];
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one) == 0) throw new IOException("client went away during the upgrade");
                request.Append((char)one[0]);
            }
            const string header = "Sec-WebSocket-Key:";
            string line = request.ToString().Split("\r\n").First(l => l.StartsWith(header, StringComparison.OrdinalIgnoreCase));
            return line[header.Length..].Trim();
        }

        public ValueTask DisposeAsync()
        {
            _client?.Dispose();
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A server's WebSocket and a <see cref="RadarSpokeStream"/>
    /// whose handshake returns the client's end of it, joined in memory. The
    /// pipes take any amount, so a send never waits for the reader.</summary>
    private sealed class MemoryLink
    {
        private readonly PipeEnd _serverEnd;

        public MemoryLink(ILogger<RadarSpokeStream>? logger = null)
        {
            var unbounded = new PipeOptions(pauseWriterThreshold: 0);
            Pipe toClient = new(unbounded), toServer = new(unbounded);
            _serverEnd = new PipeEnd(toServer.Reader, toClient.Writer);
            Server = WebSocket.CreateFromStream(_serverEnd, new WebSocketCreationOptions { IsServer = true });
            var client = WebSocket.CreateFromStream(new PipeEnd(toClient.Reader, toServer.Writer), new WebSocketCreationOptions());
            Stream = new RadarSpokeStream(logger ?? NullLogger<RadarSpokeStream>.Instance, new FakeTimeProvider(),
                (_, _) => Task.FromResult(client));
        }

        public WebSocket Server { get; }
        public RadarSpokeStream Stream { get; }

        /// <summary>A close frame without a payload (no status code). The
        /// managed server cannot send one: for
        /// <see cref="WebSocketCloseStatus.Empty"/> it puts 1005 on the wire,
        /// which RFC 6455 forbids.</summary>
        public ValueTask SendCloseWithoutStatusAsync() => _serverEnd.WriteAsync(new byte[] { 0x88, 0x00 });

        /// <summary>One end: reads one pipe, writes the other, and ends both
        /// when disposed.</summary>
        private sealed class PipeEnd(PipeReader input, PipeWriter output) : Stream
        {
            private readonly Stream _in = input.AsStream(), _out = output.AsStream();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                _in.ReadAsync(buffer, cancellationToken);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                _out.WriteAsync(buffer, cancellationToken);
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            protected override void Dispose(bool disposing)
            {
                _in.Dispose();
                _out.Dispose();
                base.Dispose(disposing);
            }

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    /// <summary>Queues every callback as text; frames keep their bytes.</summary>
    private sealed class Listener : IRadarSpokeConnectionEvents
    {
        private readonly Channel<string> _events = Channel.CreateUnbounded<string>();
        public readonly List<byte[]> Frames = [];
        public bool CalledInsideOpen;
        public Action<IRadarSpokeConnection>? OnOpenedAction;
        public Action<IRadarSpokeConnection>? OnFrameAction;
        public Exception? OnClosedThrows;

        public void OnOpened(IRadarSpokeConnection connection)
        {
            Add("open");
            OnOpenedAction?.Invoke(connection);
        }

        public void OnFrame(IRadarSpokeConnection connection, ReadOnlySpan<byte> frame)
        {
            Frames.Add(frame.ToArray());
            Add($"frame {frame.Length}");
            OnFrameAction?.Invoke(connection);
        }

        public void OnClosed(IRadarSpokeConnection connection, int closeCode, string? reason)
        {
            Add($"close {closeCode} {reason}");
            if (OnClosedThrows is { } ex) throw ex;
        }

        private void Add(string e)
        {
            if (InsideOpen) CalledInsideOpen = true;
            _events.Writer.TryWrite(e);
        }

        public async Task<string> NextAsync()
        {
            using var cts = new CancellationTokenSource(Bound);
            return await _events.Reader.ReadAsync(cts.Token);
        }

        public bool TryNext(out string e) => _events.Reader.TryRead(out e!);
    }

    // Set on the opening thread for the duration of Open: a callback that
    // ran inside Open would run on that thread's stack and see it.
    [ThreadStatic] private static bool InsideOpen;

    private static (IRadarSpokeConnection Connection, Listener Listener) Open(Uri url, ILogger<RadarSpokeStream>? logger = null)
        => Open(url, new RadarSpokeStream(logger ?? NullLogger<RadarSpokeStream>.Instance, new FakeTimeProvider()));

    private static (IRadarSpokeConnection Connection, Listener Listener) Open(Uri url, RadarSpokeStream stream)
    {
        var listener = new Listener();
        InsideOpen = true;
        try
        {
            var connection = stream.Open(url, listener);
            return (connection, listener);
        }
        finally
        {
            InsideOpen = false;
        }
    }

    private static byte[] Bytes(int length, int seed)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    [Test]
    public async Task BinaryFrames_ArriveWhole_FragmentedOrLargerThanTheBuffer()
    {
        var link = new MemoryLink();
        var (_, listener) = Open(FakeUrl, link.Stream);
        using var ws = link.Server;
        byte[] small = Bytes(100, 1);
        byte[] large = Bytes(200_000, 2);                       // three buffer doublings
        byte[] fragmented = Bytes(30_000, 3);
        await ws.SendAsync(small, WebSocketMessageType.Binary, true, default);
        await ws.SendAsync(large, WebSocketMessageType.Binary, true, default);
        await ws.SendAsync(fragmented.AsMemory(0, 10_000), WebSocketMessageType.Binary, false, default);
        await ws.SendAsync(fragmented.AsMemory(10_000, 10_000), WebSocketMessageType.Binary, false, default);
        await ws.SendAsync(fragmented.AsMemory(20_000), WebSocketMessageType.Binary, true, default);
        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", default);

        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 100");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 200000");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 30000");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1000 done");
        await Assert.That(listener.Frames[0].SequenceEqual(small)).IsTrue();
        await Assert.That(listener.Frames[1].SequenceEqual(large)).IsTrue();
        await Assert.That(listener.Frames[2].SequenceEqual(fragmented)).IsTrue();
        await Assert.That(listener.CalledInsideOpen).IsFalse();
    }

    [Test]
    public async Task ATextMessage_IsAnEmptyFrame()
    {
        // A text message holds no spokes; it still counts as a frame.
        var link = new MemoryLink();
        var (_, listener) = Open(FakeUrl, link.Stream);
        using var ws = link.Server;
        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"hello\":1}"), WebSocketMessageType.Text, true, default);
        await ws.SendAsync(Bytes(7, 9), WebSocketMessageType.Binary, true, default);
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 0");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 7");
    }

    [Test]
    public async Task A1008Close_ComesThroughWithItsReason()
    {
        // signalk-server's binary stream manager, for a client that cannot
        // keep up: ws.close(1008, 'Client cannot keep up with data rate').
        var link = new MemoryLink();
        var (_, listener) = Open(FakeUrl, link.Stream);
        using var ws = link.Server;
        await ws.SendAsync(Bytes(1000, 4), WebSocketMessageType.Binary, true, default);
        await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Client cannot keep up with data rate", default);
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 1000");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1008 Client cannot keep up with data rate");
    }

    [Test]
    public async Task ACloseWithoutACode_IsAPlainClose()
    {
        // The managed client reads a close without a payload as 1000; the
        // browser runtime reports 1005. Either is a plain close (backoff)
        // to the state machine; only 1008 is special.
        var link = new MemoryLink();
        var (_, listener) = Open(FakeUrl, link.Stream);
        using var ws = link.Server;
        await link.SendCloseWithoutStatusAsync();
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1000 ");
    }

    [Test]
    public async Task ADroppedLink_Reports1006()
    {
        await using var server = new LoopbackServer();
        var (_, listener) = Open(server.Url);
        using var ws = await server.AcceptAsync();
        await ws.SendAsync(Bytes(10, 5), WebSocketMessageType.Binary, true, default);
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 10");
        server.DropLink();
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1006 ");
    }

    [Test]
    public async Task ARefusedConnection_Reports1006_WithoutAnOpen_AndNeverInsideOpen()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var (_, listener) = Open(new Uri($"ws://127.0.0.1:{port}/spokes"));
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1006 ");
        await Assert.That(listener.CalledInsideOpen).IsFalse();
    }

    [Test]
    public async Task A401OnTheUpgrade_Reports1006_WithoutAnOpen()
    {
        // A missing or bad token: signalk-server answers 401 to the upgrade.
        await using var server = new LoopbackServer();
        var (_, listener) = Open(server.Url);
        await server.RefuseAsync(401);
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1006 ");
    }

    [Test]
    public async Task AUrlTheSocketCannotOpen_Reports1006_AndWarns()
    {
        var log = new RecordingLogger<RadarSpokeStream>();
        var (_, listener) = Open(new Uri("http://127.0.0.1/spokes"), log);
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1006 ");
        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task AFrameOverTheCap_Reports1009()
    {
        var link = new MemoryLink();
        var (_, listener) = Open(FakeUrl, link.Stream);
        using var ws = link.Server;
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        try
        {
            await ws.SendAsync(new byte[RadarSpokeStream.MaxFrameBytes + 1], WebSocketMessageType.Binary, true, default);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            // The client aborts mid-frame.
        }
        await Assert.That(await listener.NextAsync()).IsEqualTo($"close 1009 spoke frame over {RadarSpokeStream.MaxFrameBytes} bytes");
    }

    [Test]
    public async Task AFrameAtTheCap_IsDelivered()
    {
        var link = new MemoryLink();
        var (_, listener) = Open(FakeUrl, link.Stream);
        using var ws = link.Server;
        await ws.SendAsync(new byte[RadarSpokeStream.MaxFrameBytes], WebSocketMessageType.Binary, true, default);
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo($"frame {RadarSpokeStream.MaxFrameBytes}");
    }

    [Test]
    public async Task AThrowingCallback_Reports1011_AndLogsAnError()
    {
        var log = new RecordingLogger<RadarSpokeStream>();
        var link = new MemoryLink(log);
        var (_, listener) = Open(FakeUrl, link.Stream);
        listener.OnFrameAction = _ => throw new InvalidOperationException("paint bug");
        using var ws = link.Server;
        await ws.SendAsync(Bytes(10, 6), WebSocketMessageType.Binary, true, default);
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 10");
        await Assert.That(await listener.NextAsync()).IsEqualTo("close 1011 paint bug");
        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task CloseFromInsideAFrame_StopsEveryCallback()
    {
        // The state machine closes a socket from its frame or close
        // handling; nothing of that socket may follow.
        var link = new MemoryLink();
        var (_, listener) = Open(FakeUrl, link.Stream);
        listener.OnFrameAction = c => c.Close();
        using var ws = link.Server;
        using var bound = new CancellationTokenSource(Bound);
        try
        {
            for (int i = 0; i < 20; i++)
                await ws.SendAsync(Bytes(100, i), WebSocketMessageType.Binary, true, bound.Token);
            // Until the client is gone.
            var buffer = new byte[16];
            while (ws.State == WebSocketState.Open) await ws.ReceiveAsync(buffer, bound.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException) { }
        await Assert.That(await listener.NextAsync()).IsEqualTo("open");
        await Assert.That(await listener.NextAsync()).IsEqualTo("frame 100");
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }

    [Test]
    public async Task CloseDuringTheHandshake_ReportsNothing()
    {
        await using var server = new LoopbackServer();
        var (connection, listener) = Open(server.Url);
        var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var silent = server.AcceptSilentlyUntilClosedAsync(requestSeen);
        // The upgrade request is on its way; give up on it.
        await requestSeen.Task.WaitAsync(Bound);
        connection.Close();
        connection.Close();                                     // idempotent
        await silent.WaitAsync(Bound);
        await Assert.That(listener.TryNext(out _)).IsFalse();
    }
}

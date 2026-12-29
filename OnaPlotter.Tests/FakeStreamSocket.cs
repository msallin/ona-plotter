using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace OnaPlotter.Tests;

/// <summary>An open Signal K stream without a server: the test says what
/// arrives and reads what the client sent.</summary>
internal sealed class FakeStreamSocket : WebSocket
{
    private readonly Channel<string> _arriving = Channel.CreateUnbounded<string>();
    private readonly List<string> _sent = [];
    private volatile WebSocketState _state = WebSocketState.Open;

    public string[] Sent
    {
        get { lock (_sent) return [.. _sent]; }
    }

    public void Deliver(string message) => _arriving.Writer.TryWrite(message);

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
    {
        string message = await _arriving.Reader.ReadAsync(ct);
        int length = Encoding.UTF8.GetBytes(message, buffer.AsSpan());
        return new WebSocketReceiveResult(length, WebSocketMessageType.Text, true);
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
    {
        lock (_sent) _sent.Add(Encoding.UTF8.GetString(buffer));
        return Task.CompletedTask;
    }

    public override WebSocketState State => _state;
    public override void Abort() => _state = WebSocketState.Aborted;
    public override void Dispose() { }
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
}

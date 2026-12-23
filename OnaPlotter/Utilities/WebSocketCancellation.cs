using System.Net.WebSockets;

namespace OnaPlotter.Utilities;

internal static class WebSocketCancellation
{
    /// <summary>An open socket to <paramref name="url"/>. A cancelled
    /// connect closes the browser's socket too
    /// (<see cref="AbortWhenCancelled"/>), and throws whatever the platform
    /// makes of that abort: often a <see cref="WebSocketException"/>, not an
    /// <see cref="OperationCanceledException"/>.</summary>
    public static async Task<WebSocket> ConnectClientAsync(Uri url, CancellationToken cancel)
    {
        var ws = new ClientWebSocket();
        using var abort = ws.AbortWhenCancelled(cancel);
        try
        {
            await ws.ConnectAsync(url, cancel);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Closes the socket when <paramref name="cancel"/> is cancelled, also
    /// while it is connecting. Register before the first call that takes the
    /// token, and keep it for as long as such a call may wait, unless the
    /// canceller itself aborts the socket right after it cancels.
    /// <para>In the browser, a cancelled connect or receive only marks the
    /// socket as aborted: the page's own WebSocket stays open, and
    /// <see cref="WebSocket.Abort"/> and Dispose then do nothing. The server
    /// would go on sending to a link nobody reads, next to the one that
    /// replaced it. An abort within the cancellation comes before that
    /// mark.</para>
    /// </summary>
    public static CancellationTokenRegistration AbortWhenCancelled(this WebSocket socket, CancellationToken cancel) =>
        cancel.UnsafeRegister(static ws => ((WebSocket)ws!).Abort(), socket);
}

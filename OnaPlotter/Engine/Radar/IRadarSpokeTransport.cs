namespace OnaPlotter.Engine.Radar;

/// <summary>
/// Opens spoke sockets for <see cref="RadarStreamStateMachine"/>: one
/// binary WebSocket per <see cref="Open"/>, with no policy of its own.
/// Reconnects, backoff, the stale watchdog and stream states all live in
/// the state machine, so a transport only moves bytes and reports how a
/// socket ended.
/// <para><see cref="RadarSpokeStream"/> is the <c>ClientWebSocket</c>
/// transport. A transport on the browser's own socket would fit the same
/// shape: a small JS module opens <c>new WebSocket(url)</c> and forwards
/// <c>open</c>, <c>message</c> (the ArrayBuffer as a memory view, copied into
/// WASM memory for the call) and <c>close</c> (code and reason) to three
/// exported methods that raise the matching
/// <see cref="IRadarSpokeConnectionEvents"/> callbacks.</para>
/// <para>Contract for every implementation:</para>
/// <list type="bullet">
/// <item>No callback runs inside <see cref="Open"/> or
/// <see cref="IRadarSpokeConnection.Close"/>; the caller has stored the
/// connection before its first event.</item>
/// <item><see cref="IRadarSpokeConnectionEvents.OnClosed"/> comes exactly
/// once per connection unless the caller closed it first; after
/// <see cref="IRadarSpokeConnection.Close"/> no callback comes at all.
/// A socket that never opens (refused, 401 on the upgrade, a dead link)
/// reports <c>OnClosed(1006)</c>, as a browser does.</item>
/// <item>A failure is always reported, never thrown: <see cref="Open"/>
/// does not throw for a socket that cannot be created.</item>
/// <item>Callbacks arrive on the caller's synchronisation context, one
/// at a time (Blazor WebAssembly's single thread).</item>
/// </list>
/// </summary>
public interface IRadarSpokeTransport
{
    /// <summary>Starts opening a spoke socket on <paramref name="url"/>
    /// (absolute ws:// or wss://, possibly carrying the session token, so
    /// never logged) and returns it at once; its events go to
    /// <paramref name="events"/>.</summary>
    IRadarSpokeConnection Open(Uri url, IRadarSpokeConnectionEvents events);
}

/// <summary>One spoke socket opened by an <see cref="IRadarSpokeTransport"/>.</summary>
public interface IRadarSpokeConnection
{
    /// <summary>Closes the socket; no callback for it follows. Idempotent.</summary>
    void Close();
}

/// <summary>What a spoke socket reports. Each callback names its
/// connection, so a late event of a replaced socket is recognised.</summary>
public interface IRadarSpokeConnectionEvents
{
    /// <summary>The WebSocket handshake completed.</summary>
    void OnOpened(IRadarSpokeConnection connection);

    /// <summary>One whole binary message. <paramref name="frame"/> is
    /// valid only during the call.</summary>
    void OnFrame(IRadarSpokeConnection connection, ReadOnlySpan<byte> frame);

    /// <summary>The socket ended: the close code the server sent (1008
    /// for signalk-server's "Client cannot keep up with data rate"), 1005
    /// for a close without a code (in the browser), 1006 for a socket that
    /// never opened or dropped without a close frame.</summary>
    void OnClosed(IRadarSpokeConnection connection, int closeCode, string? reason);
}

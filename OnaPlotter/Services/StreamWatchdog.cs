namespace OnaPlotter.Services;

/// <summary>
/// The watchdog of one Signal K stream connection, from its connect to its
/// drop: <see cref="Token"/> is cancelled when the connection is presumed
/// dead. Three limits, one at a time:
/// <code>
/// connecting                HandshakeLimit    no answer
/// open                      ReceiveLimit      silence since the last frame
/// suspect after a resume    ResumeLimit       not proved since the resume
/// </code>
/// <para>A sleeping tablet's network drops the socket without telling
/// anyone, and what the browser had queued by then still arrives at the
/// wake. So a frame says nothing about a suspect link
/// (<see cref="Suspected"/>); only <see cref="Proved"/> clears it.</para>
/// <para>Not synchronised: Blazor WASM runs on a single thread.</para>
/// </summary>
internal sealed class StreamWatchdog : IDisposable
{
    /// <summary>For a handshake over a slow marine link (several round
    /// trips of a satellite connection); the browser's own limit is
    /// minutes.</summary>
    internal static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Silence after which the socket is presumed half-open and torn down.
    /// When an access point drops without a FIN, ReceiveAsync otherwise
    /// waits for the browser's TCP timeout (minutes) while the helm sits
    /// on frozen data. Far above the 1 s self tier so a GPS hiccup doesn't
    /// churn the connection; a server with every source silent reconnects
    /// once a minute, which clears and replays what every reconnect does.
    /// </summary>
    internal static readonly TimeSpan ReceiveLimit = TimeSpan.FromSeconds(60);

    /// <summary>For a suspect link: one round trip, a satellite's included.
    /// A page that needs longer to work through what had queued is live
    /// sooner on a new link, which drops the queue.</summary>
    internal static readonly TimeSpan ResumeLimit = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _silence;
    private readonly CancellationTokenSource _linked;

    public StreamWatchdog(TimeProvider time, CancellationToken stop)
    {
        Limit = HandshakeLimit;
        _silence = new CancellationTokenSource(Limit, time);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(stop, _silence.Token);
    }

    public CancellationToken Token => _linked.Token;

    /// <summary>The connection did not keep to <see cref="Limit"/>.</summary>
    public bool Expired => _silence.IsCancellationRequested;

    /// <summary>The limit that runs, or that expired.</summary>
    public TimeSpan Limit { get; private set; }

    /// <summary>The page resumed and the connection has not proved itself
    /// since.</summary>
    public bool Suspect { get; private set; }

    /// <summary>The page resumed: the connection has
    /// <see cref="ResumeLimit"/> to prove itself, whatever limit ran.</summary>
    public void Suspected()
    {
        Suspect = true;
        Arm(ResumeLimit);
    }

    /// <summary>The connection opened, or answered a question asked after
    /// the resume.</summary>
    public void Proved()
    {
        if (Expired) return;
        Suspect = false;
        Arm(ReceiveLimit);
    }

    /// <summary>The connection brought a frame.</summary>
    public void Heard()
    {
        if (!Suspect) Arm(ReceiveLimit);
    }

    // A connection that expired while the last frame was worked on stays
    // expired.
    private void Arm(TimeSpan limit)
    {
        if (Expired) return;
        Limit = limit;
        _silence.CancelAfter(limit);
    }

    public void Dispose()
    {
        _linked.Dispose();
        _silence.Dispose();
    }
}

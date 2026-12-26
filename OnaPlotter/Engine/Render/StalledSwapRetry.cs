namespace OnaPlotter.Engine.Render;

/// <summary>What <see cref="StalledSwapRetry.Take"/> found.</summary>
internal enum RetrySign
{
    None,
    /// <summary>A settled move: only once the address's wait is over
    /// (<see cref="StalledAddress.NotBeforeMs"/>).</summary>
    Moved,
    /// <summary>The network came back or the tile address was put in doubt:
    /// at once.</summary>
    Now,
}

/// <summary>
/// When a stalled and cancelled swap may be staged again (contract §8.4):
/// nothing else asks for that address again. A sign of it is the network
/// coming back, the tile address put in doubt or a settled move. While
/// <see cref="Waiting"/>, a sign asks for a frame, in which the owner takes it
/// (<see cref="Take"/>), checks the link and stages.
/// </summary>
internal sealed class StalledSwapRetry : IDisposable
{
    private readonly GlEngineHost _host;
    private RetrySign _due;

    public StalledSwapRetry(GlEngineHost host)
    {
        _host = host;
        host.NetworkOnline += SignNow;
        host.VectorTiles.AddressDoubted += SignNow;
        host.Camera.BoundsChanged += OnBoundsChanged;
    }

    /// <summary>Whether the owner has a stalled swap to stage again.</summary>
    public bool Waiting { get; set; }

    /// <summary>The strongest sign since the last call, while
    /// waiting.</summary>
    public RetrySign Take()
    {
        var due = Waiting ? _due : RetrySign.None;
        _due = RetrySign.None;
        return due;
    }

    private void SignNow() => Sign(RetrySign.Now);

    private void OnBoundsChanged(GeoBounds bounds) => Sign(RetrySign.Moved);

    private void Sign(RetrySign sign)
    {
        if (!Waiting) return;
        if (sign > _due) _due = sign;
        _host.RequestFrame();
    }

    public void Dispose()
    {
        _host.NetworkOnline -= SignNow;
        _host.VectorTiles.AddressDoubted -= SignNow;
        _host.Camera.BoundsChanged -= OnBoundsChanged;
    }
}

/// <summary>What is known of a layer's address that stalled: the helm pans all
/// day, so a move asks for it again only after a wait that doubles with every
/// stall, and it is logged once.</summary>
/// <param name="Url">The address.</param>
/// <param name="WaitMs">The wait since its last stall.</param>
/// <param name="NotBeforeMs">Frame time from which a move may ask.</param>
internal readonly record struct StalledAddress(string? Url, double WaitMs, double NotBeforeMs)
{
    public const double FirstWaitMs = 30_000;
    public const double LongestWaitMs = 600_000;

    /// <summary>After a stall of <paramref name="url"/> at
    /// <paramref name="nowMs"/>; another address starts over.</summary>
    public StalledAddress Stalled(string url, double nowMs)
    {
        double wait = url == Url ? Math.Min(2 * WaitMs, LongestWaitMs) : FirstWaitMs;
        return new(url, wait, nowMs + wait);
    }

    public bool MayAsk(RetrySign sign, double nowMs) =>
        sign == RetrySign.Now || (sign == RetrySign.Moved && nowMs >= NotBeforeMs);
}

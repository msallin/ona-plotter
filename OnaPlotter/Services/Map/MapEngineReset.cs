namespace OnaPlotter.Services.Map;

/// <summary>What <see cref="MapEngineReset.RequestReinit"/> did.</summary>
public enum MapEngineReinitOutcome
{
    /// <summary>The engine is rebuilding: a context loss and restore
    /// follow.</summary>
    Started,
    /// <summary>An edit is in progress; it runs once the edit ends
    /// (<see cref="MapEngineReset.PollDeferred"/>).</summary>
    Deferred,
    /// <summary>The context is already lost (its restore rebuilds
    /// everything), or the page is gone.</summary>
    Ignored,
    /// <summary>The engine cannot rebuild itself (no
    /// <c>WEBGL_lose_context</c>).</summary>
    Unavailable,
    /// <summary>The link is down: the tiles stalled for want of a network,
    /// which a rebuild cannot bring back.</summary>
    Offline,
    /// <summary>A reinit ran less than <see cref="MapEngineReset.ReinitCooldown"/>
    /// ago: a stall that comes back after one is not the engine's.</summary>
    CoolingDown,
}

/// <summary>
/// What the Map page keeps about the chart engine's GPU context (contract
/// §9.1): whether it is lost, and when the engine may be asked to rebuild it.
/// The engine restores what is on the chart from its own state, so nothing
/// is pushed again after a loss.
/// <list type="bullet">
/// <item><description><see cref="OnContextLost"/>: <see cref="ContextLost"/>
/// turns true (the page shows the relative plot) and a deferred reinit is
/// dropped, since the restore rebuilds everything anyway.
/// <see cref="OnContextRestored"/> turns it false.</description></item>
/// <item><description><see cref="RequestReinit"/>: a reinit the page asks
/// for (a tile stall) only while the link is up and once per
/// <see cref="ReinitCooldown"/>; it waits while an edit is in progress
/// (<see cref="IEditSessionState"/>), so the chart never goes away under
/// the helm's hand, and <see cref="PollDeferred"/> runs it once the edit
/// ends.</description></item>
/// </list>
/// <para>Single-threaded, like the page: every call comes through the
/// page's renderer dispatcher.</para>
/// </summary>
public sealed class MapEngineReset : IDisposable
{
    /// <summary>The least time between two reinits.</summary>
    public static readonly TimeSpan ReinitCooldown = TimeSpan.FromMinutes(5);

    private readonly IEditSessionState _edits;
    private readonly Func<bool> _reinit;
    private readonly Func<bool> _linkUp;
    private readonly TimeProvider _time;
    private bool _disposed;
    private long? _lastReinitTimestamp;

    /// <param name="edits">Whether an edit is in progress.</param>
    /// <param name="reinit">Asks the engine to rebuild itself; false when
    /// it cannot.</param>
    /// <param name="linkUp">Whether the network is up (the Signal K
    /// connection).</param>
    /// <param name="time">The reinit cooldown's clock.</param>
    public MapEngineReset(IEditSessionState edits, Func<bool> reinit, Func<bool> linkUp, TimeProvider time)
    {
        _edits = edits ?? throw new ArgumentNullException(nameof(edits));
        _reinit = reinit ?? throw new ArgumentNullException(nameof(reinit));
        _linkUp = linkUp ?? throw new ArgumentNullException(nameof(linkUp));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>True from a context loss to its restore: the page shows the
    /// relative plot instead of the chart.</summary>
    public bool ContextLost { get; private set; }

    /// <summary>A reinit waits for an edit to end.</summary>
    public bool ReinitPending { get; private set; }

    /// <summary>The engine lost its GPU context.</summary>
    public void OnContextLost()
    {
        if (_disposed) return;
        ContextLost = true;
        ReinitPending = false;
    }

    /// <summary>The engine has its context back, and its chart with it.</summary>
    public void OnContextRestored()
    {
        if (_disposed) return;
        ContextLost = false;
    }

    /// <summary>
    /// Asks the engine to rebuild itself (the page's answer to a tile
    /// stall): only while the link is up and once per
    /// <see cref="ReinitCooldown"/>; deferred while an edit is in progress;
    /// ignored while the context is lost, whose restore rebuilds everything anyway.
    /// </summary>
    public MapEngineReinitOutcome RequestReinit()
    {
        if (_disposed || ContextLost) return MapEngineReinitOutcome.Ignored;
        if (!_linkUp())
        {
            ReinitPending = false;
            return MapEngineReinitOutcome.Offline;
        }
        if (_lastReinitTimestamp is long last && _time.GetElapsedTime(last) < ReinitCooldown)
        {
            ReinitPending = false;
            return MapEngineReinitOutcome.CoolingDown;
        }
        if (_edits.IsActive)
        {
            ReinitPending = true;
            return MapEngineReinitOutcome.Deferred;
        }
        ReinitPending = false;
        if (!_reinit()) return MapEngineReinitOutcome.Unavailable;
        _lastReinitTimestamp = _time.GetTimestamp();
        return MapEngineReinitOutcome.Started;
    }

    /// <summary>Runs a deferred reinit once no edit is in progress. Cheap
    /// enough for every render and tick: a flag check while none is
    /// pending.</summary>
    public MapEngineReinitOutcome? PollDeferred()
    {
        if (!ReinitPending || _edits.IsActive) return null;
        return RequestReinit();
    }

    public void Dispose()
    {
        _disposed = true;
        ReinitPending = false;
    }
}

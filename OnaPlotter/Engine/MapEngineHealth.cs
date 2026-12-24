namespace OnaPlotter.Engine;

/// <summary>
/// Lifecycle signals of the running chart engine: the engine raises them,
/// the page that owns the map observes them.
/// </summary>
public interface IMapEngineHealth
{
    /// <summary>The GPU context is gone; the chart shows nothing until
    /// <see cref="ContextRestored"/>.</summary>
    event Action? ContextLost;

    /// <summary>A lost context is back; every layer must be re-pushed.</summary>
    event Action? ContextRestored;

    /// <summary>Tiles are pending but none has completed for the stall
    /// window while the connection is up.</summary>
    event Action? TilesStalled;

    /// <summary>The engine drew its first complete frame.</summary>
    event Action? FirstFrame;

    /// <summary>The engine draws nothing: it could not start, its frames
    /// keep failing, or a lost context did not come back or could not be
    /// rebuilt. Raised once per failure: not again before
    /// <see cref="Recovered"/>.</summary>
    event Action? Failed;

    /// <summary>A failed engine draws again, proven by frames it really
    /// drew. An engine that never started does not recover.</summary>
    event Action? Recovered;

    /// <summary>True once <see cref="FirstFrame"/> has fired.</summary>
    bool HasDrawnFirstFrame { get; }

    /// <summary>True from <see cref="Failed"/> to
    /// <see cref="Recovered"/>.</summary>
    bool HasFailed { get; }
}

/// <summary>
/// <see cref="IMapEngineHealth"/> whose events the owning engine session
/// raises.
/// </summary>
public sealed class MapEngineHealth : IMapEngineHealth
{
    public event Action? ContextLost;
    public event Action? ContextRestored;
    public event Action? TilesStalled;
    public event Action? FirstFrame;
    public event Action? Failed;
    public event Action? Recovered;

    public bool HasDrawnFirstFrame { get; private set; }

    public bool HasFailed { get; private set; }

    public void RaiseContextLost() => ContextLost?.Invoke();
    public void RaiseContextRestored() => ContextRestored?.Invoke();
    public void RaiseTilesStalled() => TilesStalled?.Invoke();

    /// <summary>Raises <see cref="Failed"/>, unless it stands
    /// already.</summary>
    public void RaiseFailed()
    {
        if (HasFailed) return;
        HasFailed = true;
        Failed?.Invoke();
    }

    /// <summary>Ends a failure and raises <see cref="Recovered"/>; nothing
    /// without one.</summary>
    public void RaiseRecovered()
    {
        if (!HasFailed) return;
        HasFailed = false;
        Recovered?.Invoke();
    }

    /// <summary>Raises <see cref="FirstFrame"/> the first time only.</summary>
    public void RaiseFirstFrame()
    {
        if (HasDrawnFirstFrame) return;
        HasDrawnFirstFrame = true;
        FirstFrame?.Invoke();
    }
}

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

    /// <summary>The engine draws nothing, for good: it could not start, its
    /// frames keep failing, or a lost context did not come back or could
    /// not be rebuilt. Raised once.</summary>
    event Action? Failed;

    /// <summary>True once <see cref="FirstFrame"/> has fired.</summary>
    bool HasDrawnFirstFrame { get; }

    /// <summary>True once <see cref="Failed"/> has fired.</summary>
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

    public bool HasDrawnFirstFrame { get; private set; }

    public bool HasFailed { get; private set; }

    public void RaiseContextLost() => ContextLost?.Invoke();
    public void RaiseContextRestored() => ContextRestored?.Invoke();
    public void RaiseTilesStalled() => TilesStalled?.Invoke();

    /// <summary>Raises <see cref="Failed"/> the first time only.</summary>
    public void RaiseFailed()
    {
        if (HasFailed) return;
        HasFailed = true;
        Failed?.Invoke();
    }

    /// <summary>Raises <see cref="FirstFrame"/> the first time only.</summary>
    public void RaiseFirstFrame()
    {
        if (HasDrawnFirstFrame) return;
        HasDrawnFirstFrame = true;
        FirstFrame?.Invoke();
    }
}

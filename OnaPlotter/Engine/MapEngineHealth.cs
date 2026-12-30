namespace OnaPlotter.Engine;

/// <summary>Why the chart engine draws nothing.</summary>
public enum MapEngineFailure
{
    /// <summary>The renderer's module did not load, or not in
    /// time.</summary>
    NotLoaded,

    /// <summary>The module loaded, but the browser gives it no WebGL2
    /// context that fits.</summary>
    NoWebGl2,

    /// <summary>It had its context and stopped: the start or its frames
    /// throw, or a lost context did not come back or could not be
    /// rebuilt.</summary>
    Stopped,
}

/// <summary>
/// Lifecycle signals of the running chart engine: the engine raises them,
/// the page that owns the map observes them.
/// </summary>
public interface IMapEngineHealth
{
    /// <summary>The GPU context is gone; the chart shows nothing until
    /// <see cref="ContextRestored"/>.</summary>
    event Action? ContextLost;

    /// <summary>A lost context is back, and the engine draws every layer
    /// again from its own state.</summary>
    event Action? ContextRestored;

    /// <summary>Tiles are pending but none has completed for the stall
    /// window, whatever the network does: the listener checks the
    /// link.</summary>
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
    bool HasFailed => Failure is not null;

    /// <summary>Why it failed; null while it has not.</summary>
    MapEngineFailure? Failure { get; }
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

    public MapEngineFailure? Failure { get; private set; }

    public bool HasFailed => Failure is not null;

    public void RaiseContextLost() => ContextLost?.Invoke();
    public void RaiseContextRestored() => ContextRestored?.Invoke();
    public void RaiseTilesStalled() => TilesStalled?.Invoke();

    /// <summary>Raises <see cref="Failed"/>, unless it stands
    /// already.</summary>
    public void RaiseFailed(MapEngineFailure failure)
    {
        if (HasFailed) return;
        Failure = failure;
        Failed?.Invoke();
    }

    /// <summary>Ends a failure and raises <see cref="Recovered"/>; nothing
    /// without one.</summary>
    public void RaiseRecovered()
    {
        if (!HasFailed) return;
        Failure = null;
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

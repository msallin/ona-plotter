namespace OnaPlotter.Engine;

/// <summary>
/// Lifecycle signals of the running chart engine. The Map page and the
/// engine factory (<c>Services/Js/MapEngineFactory</c>) observe them; the
/// engine raises them.
/// <para>Leaflet has no GPU context and no tile-stall watchdog, so it
/// raises only <see cref="FirstFrame"/> (once its map is initialised).
/// The GL engine raises all of them.</para>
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

    /// <summary>The engine draws and goes on drawing: a while has passed
    /// since <see cref="FirstFrame"/> without <see cref="Failed"/>, or its
    /// page was hidden or left before that. Raised at most once, and never
    /// after <see cref="Failed"/>. The boot no longer counts as an attempt
    /// (<c>MapEngineBootGuard</c>); one that takes the page down soon after
    /// it drew never gets here and stays counted.</summary>
    event Action? Settled;

    /// <summary>The engine stopped drawing for good: its frames keep
    /// failing, or a restored context could not be rebuilt. Raised once.
    /// The factory counts the boot as failed, so the next start falls
    /// back to Leaflet if it happens again.</summary>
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
    public event Action? Settled;
    public event Action? Failed;

    private bool _settled;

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

    /// <summary>Raises <see cref="Settled"/> the first time only, once the
    /// first frame was drawn and as long as the engine has not
    /// failed.</summary>
    public void RaiseSettled()
    {
        if (_settled || HasFailed || !HasDrawnFirstFrame) return;
        _settled = true;
        Settled?.Invoke();
    }

    /// <summary>Raises <see cref="FirstFrame"/> the first time only.</summary>
    public void RaiseFirstFrame()
    {
        if (HasDrawnFirstFrame) return;
        HasDrawnFirstFrame = true;
        FirstFrame?.Invoke();
    }
}

namespace OnaPlotter.Services;

/// <summary>
/// Environment-derived capabilities of the client device. Consumed by the Map
/// page to size the chart's tile caches. These are NOT user preferences -
/// they're detected once at startup from <c>navigator</c> and stay fixed for
/// the session, so they live in their own service rather than IAppSettings.
/// </summary>
public interface IClientCapabilities
{
    /// <summary>True for low-power devices (Raspberry Pi, ARM tablet, any
    /// client reporting <c>navigator.hardwareConcurrency &lt;= 4</c>). Drives
    /// the chart's tile budget
    /// (<see cref="OnaPlotter.Engine.Tiles.TileBudget.For"/>).
    /// <para>Defaults to <c>false</c> until <see cref="InitializeAsync"/>
    /// runs, so a pre-bootstrap consumer reads the desktop-class
    /// behaviour and a slow Pi only loses one or two render frames
    /// before the flag is correct.</para></summary>
    bool IsSlowClient { get; }

    /// <summary>One-shot bootstrap. Pulls
    /// <c>navigator.hardwareConcurrency</c> + <c>navigator.userAgent</c>
    /// via JS interop and resolves <see cref="IsSlowClient"/>. Safe to
    /// call multiple times; subsequent calls re-evaluate (cheap).</summary>
    Task InitializeAsync();
}

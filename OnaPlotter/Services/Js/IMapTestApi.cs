namespace OnaPlotter.Services.Js;

/// <summary>
/// Engine hooks for tests, the bench and the rollback rehearsal:
/// forcing a GPU context loss and its restore. Engines without a GPU
/// context implement both as no-ops (<see cref="NoGpuContextTestApi"/>).
/// <para><b>JS side: <c>window.__onaMap</c></b> (<c>wwwroot/js/mapTestHandle.js</c>).
/// Every engine installs it for its live map and removes it with the map,
/// so <c>bench.js</c> and the Playwright specs read any engine the same
/// way. Contract, per engine:</para>
/// <list type="bullet">
///   <item><description><c>cameraInto(out: Float64Array)</c>: writes the
///     camera of the engine's latest drawn frame (not a target it is still
///     animating towards) into <c>out[0..4)</c> and returns nothing. The
///     bench calls it every frame while it probes input, so it must not
///     allocate beyond what the engine's own camera read costs.
///     <list type="number">
///       <item><description><c>out[0]</c> latitude of the viewport centre,
///         WGS84 degrees.</description></item>
///       <item><description><c>out[1]</c> longitude of the viewport centre,
///         WGS84 degrees, wrapped to <c>[-180, 180)</c> (an engine's
///         unwrapped centre after crossing the antimeridian is folded).</description></item>
///       <item><description><c>out[2]</c> the 256-px Web-Mercator zoom,
///         <c>log2(worldWidthCssPx / 256)</c>, whatever tile size the engine
///         draws with. Leaflet: <c>map.getZoom()</c> (its EPSG:3857 world is
///         <c>256 * 2^zoom</c> px). Engine A: <c>MapCamera.Zoom</c>, which is
///         <c>log2(scale / 256)</c> for <c>scale = CameraExport[Scale]</c>
///         (CSS px per world unit, one unit being the whole world).
///         MapLibre: <c>map.getZoom() + 1</c> (its world is
///         <c>512 * 2^zoom</c> px, so its own zoom reads one
///         lower).</description></item>
///       <item><description><c>out[3]</c> the true bearing that points up
///         the screen, degrees clockwise from north in <c>[0, 360)</c>:
///         0 = north-up, 90 = east up.</description></item>
///     </list></description></item>
/// </list>
/// <para>Beside it, for the UI tests: <c>panBy</c>, <c>setView</c> and
/// <c>screenPointOf</c> on every engine, <c>loseContext</c> /
/// <c>restoreContext</c> on Engine A (<c>mapTestHandle.js</c> spells them
/// out). Leaflet's adapter is <c>leafletTestHandle</c> on the chart and
/// History maps.</para>
/// </summary>
public interface IMapTestApi
{
    /// <summary>Drop the GPU context as the browser would under memory
    /// pressure.</summary>
    Task LoseContextAsync();

    /// <summary>Restore a context dropped by <see cref="LoseContextAsync"/>.</summary>
    Task RestoreContextAsync();
}

/// <summary><see cref="IMapTestApi"/> for engines without a GPU context.</summary>
public sealed class NoGpuContextTestApi : IMapTestApi
{
    public static NoGpuContextTestApi Instance { get; } = new();

    private NoGpuContextTestApi() { }

    public Task LoseContextAsync() => Task.CompletedTask;
    public Task RestoreContextAsync() => Task.CompletedTask;
}

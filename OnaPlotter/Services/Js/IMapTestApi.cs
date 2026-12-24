namespace OnaPlotter.Services.Js;

/// <summary>
/// Engine hooks for tests: forcing a GPU context loss and its restore.
/// <para><b>JS side: <c>window.__onaMap</c></b> (<c>wwwroot/js/mapTestHandle.js</c>).
/// The engine installs it for its live map and removes it with the map, for
/// the Playwright specs. Contract:</para>
/// <list type="bullet">
///   <item><description><c>cameraInto(out: Float64Array)</c>: writes the
///     camera of the latest drawn frame (not a target it is still
///     animating towards) into <c>out[0..4)</c> and returns nothing.
///     <list type="number">
///       <item><description><c>out[0]</c> latitude of the viewport centre,
///         WGS84 degrees.</description></item>
///       <item><description><c>out[1]</c> longitude of the viewport centre,
///         WGS84 degrees, wrapped to <c>[-180, 180)</c> (the camera's
///         unwrapped centre after crossing the antimeridian is
///         folded).</description></item>
///       <item><description><c>out[2]</c> the 256-px Web-Mercator zoom,
///         <c>log2(worldWidthCssPx / 256)</c>, whatever tile size is
///         drawn with: <c>MapCamera.Zoom</c>, which is
///         <c>log2(scale / 256)</c> for <c>scale = CameraExport[Scale]</c>
///         (CSS px per world unit, one unit being the whole
///         world).</description></item>
///       <item><description><c>out[3]</c> the true bearing that points up
///         the screen, degrees clockwise from north in <c>[0, 360)</c>:
///         0 = north-up, 90 = east up.</description></item>
///     </list></description></item>
/// </list>
/// <para>Beside it, for the UI tests: <c>panBy</c>, <c>setView</c>,
/// <c>screenPointOf</c>, <c>loseContext</c> and <c>restoreContext</c>
/// (<c>mapTestHandle.js</c> spells them out).</para>
/// </summary>
public interface IMapTestApi
{
    /// <summary>Drop the GPU context as the browser would under memory
    /// pressure.</summary>
    Task LoseContextAsync();

    /// <summary>Restore a context dropped by <see cref="LoseContextAsync"/>.</summary>
    Task RestoreContextAsync();
}

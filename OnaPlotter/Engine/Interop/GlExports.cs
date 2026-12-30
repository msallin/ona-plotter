using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// The renderer's events into C#: <c>glInterop.js</c> takes these from
/// <c>getDotnetRuntime(0).getAssemblyExports("OnaPlotter.dll")</c> and calls
/// them with numbers only. Each forwards to the one connected
/// <see cref="IGlRendererEvents"/> (the live engine host) and is a JS entry
/// point, so an exception is logged here and never thrown into the
/// renderer's animation frame.
/// </summary>
[SupportedOSPlatform("browser")]
public static partial class GlExports
{
    // [JSExport]s are static, so the live map's engine is reached through a
    // field.
    private static Connection? s_live;

    private sealed record Connection(IGlRendererEvents Events, FailureLog Failures);

    /// <summary>Routes the events to <paramref name="events"/>, in the place of
    /// another map's.</summary>
    /// <param name="failures">The connecting bridge's own log.</param>
    internal static void Connect(IGlRendererEvents events, FailureLog failures) => s_live = new(events, failures);

    /// <summary>Stops routing events to the engine that connected with
    /// <paramref name="failures"/>, unless another map's took over
    /// meanwhile.</summary>
    internal static void Disconnect(FailureLog failures)
    {
        if (ReferenceEquals(s_live?.Failures, failures)) s_live = null;
    }

    [JSExport]
    public static void Frame(double nowMs) => Send(nowMs, static (to, t) => to.OnFrame(t));

    [JSExport]
    public static void Wake(double nowMs) => Send(nowMs, static (to, t) => to.OnWake(t));

    [JSExport]
    public static void NetworkOnline(double nowMs) => Send(nowMs, static (to, t) => to.OnNetworkOnline(t));

    [JSExport]
    public static void RendererFailed(double nowMs) => Send(nowMs, static (to, t) => to.OnRendererFailed(t));

    [JSExport]
    public static void CameraStep(double lat, double lon, double zoom, double bearingDeg) =>
        Send((lat, lon, zoom, bearingDeg), static (to, e) => to.OnCameraStep(e.lat, e.lon, e.zoom, e.bearingDeg));

    [JSExport]
    public static void CameraEnd() => Send(0, static (to, _) => to.OnCameraEnd());

    [JSExport]
    public static void CameraPanBy(double dx, double dy) => Send((dx, dy), static (to, e) => to.OnCameraPanBy(e.dx, e.dy));

    [JSExport]
    public static void CameraJump(double lat, double lon, double zoom) =>
        Send((lat, lon, zoom), static (to, e) => to.OnCameraJump(e.lat, e.lon, e.zoom));

    [JSExport]
    public static void Pointer(double type, double pointerId, double x, double y, double wheelDelta,
        double timeMs, double buttons, double kind) =>
        Send((type, pointerId, x, y, wheelDelta, timeMs, buttons, kind),
            static (to, e) => to.OnPointer(e.type, e.pointerId, e.x, e.y, e.wheelDelta, e.timeMs, e.buttons, e.kind));

    [JSExport]
    public static void PointerLeave(double nowMs) => Send(nowMs, static (to, t) => to.OnPointerLeave(t));

    [JSExport]
    public static void CancelInput(double nowMs) => Send(nowMs, static (to, t) => to.OnCancelInput(t));

    [JSExport]
    public static void Resize(double width, double height, double devicePixelRatio) =>
        Send((width, height, devicePixelRatio), static (to, e) => to.OnResize(e.width, e.height, e.devicePixelRatio));

    [JSExport]
    public static void ReducedMotion(bool reduced) => Send(reduced, static (to, r) => to.OnReducedMotion(r));

    [JSExport]
    public static void ZoomButton(double direction) => Send(direction, static (to, d) => to.OnZoomButton(d));

    [JSExport]
    public static void TileLoaded(int id, int widthPx, int heightPx, int page, int pageLayers, double nowMs) =>
        Send((id, widthPx, heightPx, page, pageLayers, nowMs),
            static (to, e) => to.OnTileLoaded(e.id, e.widthPx, e.heightPx, e.page, e.pageLayers, e.nowMs));

    [JSExport]
    public static void TileFailed(int id, int httpStatus, double nowMs) =>
        Send((id, httpStatus, nowMs), static (to, e) => to.OnTileFailed(e.id, e.httpStatus, e.nowMs));

    [JSExport]
    public static void TileBytesReady(int id, int length, double nowMs) =>
        Send((id, length, nowMs), static (to, e) => to.OnTileBytesReady(e.id, e.length, e.nowMs));

    [JSExport]
    public static void ContextLost(double nowMs) => Send(nowMs, static (to, t) => to.OnContextLost(t));

    [JSExport]
    public static void ContextRestored(double nowMs) => Send(nowMs, static (to, t) => to.OnContextRestored(t));

    // Every call is static with its arguments beside it, so an event
    // allocates nothing.
    private static void Send<T>(T args, Action<IGlRendererEvents, T> call, [CallerMemberName] string entry = "")
    {
        if (s_live is not { } live) return;
        try { call(live.Events, args); }
        catch (Exception ex) { live.Failures.Log(entry, ex); }
    }
}

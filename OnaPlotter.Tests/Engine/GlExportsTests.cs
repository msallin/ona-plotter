using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Tests.Engine;

/// <summary>The renderer's way into C#: each event reaches the live map's
/// engine as it was sent, and a fault there never reaches the renderer's
/// animation frame. One test at a time: the way in is static.</summary>
[SupportedOSPlatform("browser")]
[NotInParallel(nameof(GlExports))]
public class GlExportsTests
{
    /// <summary>The live engine: keeps the last event, or fails in it.</summary>
    private sealed class Engine(Action? onEvent = null) : IGlRendererEvents
    {
        public string? Heard { get; private set; }

        private void Hear(string heard)
        {
            Heard = heard;
            onEvent?.Invoke();
        }

        public void OnFrame(double nowMs) => Hear($"Frame {nowMs}");
        public void OnWake(double nowMs) => Hear($"Wake {nowMs}");
        public void OnNetworkOnline(double nowMs) => Hear($"NetworkOnline {nowMs}");
        public void OnRendererFailed(double nowMs) => Hear($"RendererFailed {nowMs}");
        public void OnCameraStep(double lat, double lon, double zoom, double bearingDeg) => Hear($"CameraStep {lat} {lon} {zoom} {bearingDeg}");
        public void OnCameraEnd() => Hear("CameraEnd");
        public void OnCameraPanBy(double dx, double dy) => Hear($"CameraPanBy {dx} {dy}");
        public void OnCameraJump(double lat, double lon, double zoom) => Hear($"CameraJump {lat} {lon} {zoom}");

        public void OnPointer(double type, double pointerId, double x, double y, double wheelDelta, double timeMs, double buttons,
            double kind) => Hear($"Pointer {type} {pointerId} {x} {y} {wheelDelta} {timeMs} {buttons} {kind}");

        public void OnPointerLeave(double nowMs) => Hear($"PointerLeave {nowMs}");
        public void OnCancelInput(double nowMs) => Hear($"CancelInput {nowMs}");
        public void OnResize(double width, double height, double devicePixelRatio) => Hear($"Resize {width} {height} {devicePixelRatio}");
        public void OnReducedMotion(bool reduced) => Hear($"ReducedMotion {reduced}");
        public void OnZoomButton(double direction) => Hear($"ZoomButton {direction}");

        public void OnTileLoaded(int id, int widthPx, int heightPx, int page, int pageLayers, double nowMs) =>
            Hear($"TileLoaded {id} {widthPx} {heightPx} {page} {pageLayers} {nowMs}");

        public void OnTileFailed(int id, int httpStatus, double nowMs) => Hear($"TileFailed {id} {httpStatus} {nowMs}");
        public void OnTileBytesReady(int id, int length, double nowMs) => Hear($"TileBytesReady {id} {length} {nowMs}");
        public void OnContextLost(double nowMs) => Hear($"ContextLost {nowMs}");
        public void OnContextRestored(double nowMs) => Hear($"ContextRestored {nowMs}");
    }

    public static IEnumerable<(string Heard, Action Send)> Events() =>
    [
        ("Frame 1", () => GlExports.Frame(1)),
        ("Wake 1", () => GlExports.Wake(1)),
        ("NetworkOnline 1", () => GlExports.NetworkOnline(1)),
        ("RendererFailed 1", () => GlExports.RendererFailed(1)),
        ("CameraStep 1 2 3 4", () => GlExports.CameraStep(1, 2, 3, 4)),
        ("CameraEnd", GlExports.CameraEnd),
        ("CameraPanBy 1 2", () => GlExports.CameraPanBy(1, 2)),
        ("CameraJump 1 2 3", () => GlExports.CameraJump(1, 2, 3)),
        ("Pointer 1 2 3 4 5 6 7 8", () => GlExports.Pointer(1, 2, 3, 4, 5, 6, 7, 8)),
        ("PointerLeave 1", () => GlExports.PointerLeave(1)),
        ("CancelInput 1", () => GlExports.CancelInput(1)),
        ("Resize 1 2 3", () => GlExports.Resize(1, 2, 3)),
        ("ReducedMotion True", () => GlExports.ReducedMotion(true)),
        ("ZoomButton -1", () => GlExports.ZoomButton(-1)),
        ("TileLoaded 1 2 3 4 5 6", () => GlExports.TileLoaded(1, 2, 3, 4, 5, 6)),
        ("TileFailed 1 2 3", () => GlExports.TileFailed(1, 2, 3)),
        ("TileBytesReady 1 2 3", () => GlExports.TileBytesReady(1, 2, 3)),
        ("ContextLost 1", () => GlExports.ContextLost(1)),
        ("ContextRestored 1", () => GlExports.ContextRestored(1)),
    ];

    private readonly RecordingLogger<GlExportsTests> _log = new();

    [Test]
    [MethodDataSource(nameof(Events))]
    public async Task An_Event_Reaches_The_Engine_And_Its_Fault_Only_The_Log(string heard, Action send)
    {
        var failures = new FailureLog(_log);
        var engine = new Engine(() => throw new InvalidOperationException("layer"));
        GlExports.Connect(engine, failures);

        send();

        await Assert.That(engine.Heard).IsEqualTo(heard);
        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
        await Assert.That(_log.Entries[0].Message).StartsWith($"[gl] {heard.Split(' ')[0]} failed");
        GlExports.Disconnect(failures);
    }

    [Test]
    public async Task A_Map_That_Leaves_Hears_No_More_And_Does_Not_Cut_Off_The_Next()
    {
        var (first, next) = (new Engine(), new Engine());
        var (firstLog, nextLog) = (new FailureLog(_log), new FailureLog(_log));
        GlExports.Connect(first, firstLog);
        GlExports.Connect(next, nextLog);

        GlExports.Disconnect(firstLog);
        GlExports.Frame(1);
        await Assert.That(first.Heard).IsNull();
        await Assert.That(next.Heard).IsEqualTo("Frame 1");

        GlExports.Disconnect(nextLog);
        GlExports.Frame(2);
        GlExports.Disconnect(nextLog);

        await Assert.That(next.Heard).IsEqualTo("Frame 1");
    }

    [Test]
    public async Task A_Fault_Of_The_Event_In_Which_The_Map_Left_Is_Still_Logged()
    {
        var failures = new FailureLog(_log);
        GlExports.Connect(new Engine(() =>
        {
            GlExports.Disconnect(failures);
            throw new InvalidOperationException("teardown");
        }), failures);

        GlExports.Wake(1);

        await Assert.That(_log.Entries.Single().Message).StartsWith("[gl] Wake failed");
    }
}

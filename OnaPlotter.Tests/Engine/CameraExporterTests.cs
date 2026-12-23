using OnaPlotter.Engine;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="CameraExporter"/>: one export per camera
/// <see cref="MapCamera.Version"/>, the same doubles as
/// <see cref="MapCamera.WriteExport"/>, again after a restore, and none
/// allocates.</summary>
public class CameraExporterTests
{
    private static MapCamera Camera()
    {
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 0);
        return cam;
    }

    // The export sent, copied out of the reused buffer; null for none.
    private static double[]? Export(CameraExporter exporter) =>
        exporter.TryExport(out var export) ? export.ToArray() : null;

    private static double[] Expected(MapCamera cam)
    {
        var expected = new double[CameraExport.Length];
        cam.WriteExport(expected);
        return expected;
    }

    [Test]
    public async Task TryExport_TheFirstTime_ThenOnlyAfterTheCameraMoved()
    {
        var cam = Camera();
        var exporter = new CameraExporter(cam);
        await Assert.That(Export(exporter)).IsEquivalentTo(Expected(cam), CollectionOrdering.Matching);
        await Assert.That(Export(exporter)).IsNull();
        // A burst of moves between frames is one export, of the last camera.
        cam.PanByScreen(10, 0);
        cam.SetZoom(12.5);
        await Assert.That(Export(exporter)).IsEquivalentTo(Expected(cam), CollectionOrdering.Matching);
        await Assert.That(Export(exporter)).IsNull();
    }

    [Test]
    public async Task Invalidate_ExportsAgain_WithoutAMove()
    {
        var cam = Camera();
        var exporter = new CameraExporter(cam);
        Export(exporter);
        exporter.Invalidate();
        await Assert.That(Export(exporter)).IsEquivalentTo(Expected(cam), CollectionOrdering.Matching);
        await Assert.That(Export(exporter)).IsNull();
    }

    [Test]
    public async Task Constructor_NeedsACamera()
    {
        await Assert.That(() => new CameraExporter(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task TryExport_MovingAndIdle_AllocatesNothing()
    {
        var cam = Camera();
        var exporter = new CameraExporter(cam);
        int sent = 0;
        int step = 0;
        Action frame = () =>
        {
            cam.PanByScreen(step++ % 2 == 0 ? 3 : -3, 0);
            if (exporter.TryExport(out _)) sent++;
            if (exporter.TryExport(out _)) sent++;
        };
        await Assert.That(Allocations.MinOf(frame, iterations: 100)).IsEqualTo(0L);
        // One per move; the second call of each frame sends nothing.
        await Assert.That(sent).IsEqualTo(step);
    }
}

using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Editing;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine.Editing;

public class RecordBufferTests
{
    private static readonly Rgba Ink = new(10, 20, 30, 255);
    private static readonly AtlasRect Picture = new(0, 0, 1, 1, 20, 10);

    private static float[] Written(Action<RecordBuffer> write, BatchKind kind)
    {
        var scene = new SceneBuffers();
        var batch = scene.Create(SceneSlot.EditHandles, kind);
        var buffer = new RecordBuffer();
        buffer.Clear(new WorldPoint(0.5, 0.5));
        write(buffer);
        buffer.Commit(scene, batch, 0);
        return scene[batch].Vertices.ToArray();
    }

    [Test]
    public async Task The_Dashes_Of_A_Shape_Run_On_Round_Its_Corners()
    {
        var shape = new WorldLine();
        shape.Set([[10, 20], [10.1, 20.1], [10, 20.2], [9.9, 20.1]]);

        float[] lines = Written(b => b.Path(shape, closed: true, 2, 6, 4, Ink), BatchKind.Lines);

        await Assert.That(lines.Length).IsEqualTo(4 * LineRecord.Floats);
        double along = 0;
        for (int i = 0; i < 4; i++)
        {
            var line = lines.AsSpan(i * LineRecord.Floats, LineRecord.Floats).ToArray();
            await Assert.That((double)line[LineRecord.Length]).IsEqualTo(along).Within(1e-7);
            double dx = line[LineRecord.X1] - line[LineRecord.X0], dy = line[LineRecord.Y1] - line[LineRecord.Y0];
            along += Math.Sqrt(dx * dx + dy * dy);
        }
    }

    [Test]
    public async Task Handles_And_Their_Texts_Stay_Upright_As_The_Chart_Turns()
    {
        var label = new LabelCandidate(1, new WorldPoint(0.5, 0.5), 0, 0, LabelAlign.Above, default, default, "1", 0);

        float[] quads = Written(b =>
        {
            b.Sprite(new WorldPoint(0.5, 0.5), Picture);
            b.Label(label, Picture);
        }, BatchKind.TexturedQuads);

        await Assert.That(quads[QuadRecord.NorthUp]).IsEqualTo(0f);
        await Assert.That(quads[QuadRecord.Floats + QuadRecord.NorthUp]).IsEqualTo(0f);
    }

    [Test]
    public async Task A_Fill_Is_Written_In_The_World_Copy_Asked_For()
    {
        WorldPoint[] corners = [new(0.5, 0.5), new(0.6, 0.5), new(0.6, 0.6)];

        float[] fill = Written(b => b.Triangles(corners, 1, Ink), BatchKind.Triangles);

        await Assert.That((double)fill[TriangleVertex.X]).IsEqualTo(1).Within(1e-6);
    }
}

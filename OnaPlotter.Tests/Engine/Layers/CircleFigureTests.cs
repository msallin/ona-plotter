using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine.Layers;

public class CircleFigureTests
{
    private static readonly RingStyle Style = new(true, new Rgba(200, 30, 30, 255), 2, 6, 4, 1.0, 0.25);
    private static readonly WorldPoint Center = new(0.5, 0.4);

    private static (SceneBuffers Scene, CircleFigure Figure) Figure()
    {
        var scene = new SceneBuffers();
        return (scene, new CircleFigure(scene, SceneSlot.Icons, 0, 1));
    }

    [Test]
    [Arguments(1.0, CircleFigure.MinSegments)]
    [Arguments(1e9, CircleFigure.MaxSegments)]
    public async Task A_Circle_Takes_From_64_To_1024_Chords(double radiusPx, int chords) =>
        await Assert.That(CircleFigure.SegmentsFor(radiusPx)).IsEqualTo(chords);

    [Test]
    public async Task The_Edge_Is_A_Closed_Dashed_Ring_Clockwise_From_North_Round_A_Fill_To_Its_Centre()
    {
        const double radius = 0.01;
        const int chords = CircleFigure.MinSegments;
        var (scene, figure) = Figure();
        figure.Write(Style, radius, chords, Center);
        float[] edge = scene[figure.Edge].Vertices.ToArray(), fill = scene[figure.Fill].Vertices.ToArray();

        await Assert.That(edge.Length).IsEqualTo(chords * LineRecord.Floats);
        await Assert.That(fill.Length).IsEqualTo(chords * 3 * TriangleVertex.Floats);

        var off = new List<string>();
        void Expect(string what, int s, double actual, double expected)
        {
            if (Math.Abs(actual - expected) > 1e-7) off.Add($"{what} of chord {s}: {actual}, not {expected}");
        }
        double step = 2 * Math.PI / chords, chord = 2 * radius * Math.Sin(step / 2);
        for (int s = 0; s < chords; s++)
        {
            var line = edge.AsSpan(s * LineRecord.Floats, LineRecord.Floats).ToArray();
            double x0 = radius * Math.Sin(s * step), y0 = -radius * Math.Cos(s * step);
            double x1 = radius * Math.Sin((s + 1) * step), y1 = -radius * Math.Cos((s + 1) * step);
            Expect("x0", s, line[LineRecord.X0], x0);
            Expect("y0", s, line[LineRecord.Y0], y0);
            Expect("x1", s, line[LineRecord.X1], x1);
            Expect("y1", s, line[LineRecord.Y1], y1);
            Expect("length", s, line[LineRecord.Length], s * chord);
            (double X, double Y)[] corners = [(0, 0), (x0, y0), (x1, y1)];
            for (int v = 0; v < 3; v++)
            {
                int at = (s * 3 + v) * TriangleVertex.Floats;
                Expect($"fill corner {v} x", s, fill[at + TriangleVertex.X], corners[v].X);
                Expect($"fill corner {v} y", s, fill[at + TriangleVertex.Y], corners[v].Y);
            }
        }
        await Assert.That(off).IsEmpty();
    }

    [Test]
    public async Task A_Circle_Of_No_Radius_Is_Taken_Out()
    {
        var (scene, figure) = Figure();
        figure.Write(Style, 0.01, CircleFigure.MinSegments, Center);

        figure.Write(Style, 0, CircleFigure.MinSegments, Center);

        await Assert.That(scene.Contains(figure.Edge)).IsFalse();
        await Assert.That(scene.Contains(figure.Fill)).IsFalse();
    }

    [Test]
    public async Task A_Radius_That_No_Zoom_Would_Show_As_Changed_Is_Not_Written_Again()
    {
        // Small enough for a float to tell the two radii apart.
        const double radius = 1e-6, change = 0.5 * CircleFigure.RadiusTolerancePx / CircleFigure.ToleranceScale;
        var (scene, figure) = Figure();
        figure.Write(Style, radius, CircleFigure.MinSegments, Center);
        float[] edge = scene[figure.Edge].Vertices.ToArray();

        figure.Write(Style, radius + change, CircleFigure.MinSegments, Center);
        await Assert.That(scene[figure.Edge].Vertices.ToArray().SequenceEqual(edge)).IsTrue();

        figure.Write(Style, radius + 4 * change, CircleFigure.MinSegments, Center);
        await Assert.That(scene[figure.Edge].Vertices.ToArray().SequenceEqual(edge)).IsFalse();
    }
}

using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>A drawn track as the unbroken lines of one colour that the helm
/// sees.</summary>
internal static class TrackLines
{
    public static WorldPoint W(double lat, double lon) => Projection.ToWorld(lat, lon);

    public static List<(int Bucket, List<WorldPoint> Points)> LinesOf(ReadOnlySpan<TrackStroke> strokes)
    {
        var lines = new List<(int Bucket, List<WorldPoint> Points)>();
        for (int i = 0; i < strokes.Length; i++)
        {
            var s = strokes[i];
            if (i == 0 || s.Bucket != strokes[i - 1].Bucket || s.Start != strokes[i - 1].End) lines.Add((s.Bucket, [s.Start]));
            lines[^1].Points.Add(s.End);
        }
        return lines;
    }

    public static async Task AssertLine((int Bucket, List<WorldPoint> Points) line, int bucket, params (double Lat, double Lon)[] points)
    {
        await Assert.That(line.Bucket).IsEqualTo(bucket);
        await Assert.That(line.Points.SequenceEqual(points.Select(p => W(p.Lat, p.Lon)))).IsTrue();
    }
}

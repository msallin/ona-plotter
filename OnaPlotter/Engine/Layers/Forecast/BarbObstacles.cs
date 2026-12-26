using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Forecast;

/// <summary>The wind barbs of a <see cref="FlowLayer"/> as what lower labels
/// go around: the wind is drawn over them.</summary>
internal sealed class BarbObstacles(MapCamera camera, FlowLayer wind) : IVersionedObstacles
{
    // The staff, from its foot on the position.
    private const double StaffPx = 2 * WindBarbs.FootPx;

    // The ends of the feathers from the staff, which only its outer half has.
    private const double FeatherPx = 12;

    // The ring of a calm.
    private const float RingPx = 14;

    public long ObstacleVersion => wind.MarksVersion;

    /// <summary>A barb is two lines, its staff and the ends of its feathers:
    /// no label is small enough to fit between them.</summary>
    public void AddObstaclesTo(LabelGrid grid)
    {
        double px = 1 / camera.Scale;
        for (int i = 0; i < wind.Count; i++)
        {
            var (world, mark) = wind.MarkAt(i);
            var foot = WorldWrap.NearView(world, camera);
            var at = camera.WorldToScreen(foot);
            var around = LabelLayout.Symbol(at, 2 * (float)(StaffPx + FeatherPx), LabelLayout.NoOwner);
            if (!LabelLayout.Intersects(around, camera.ViewportWidth, camera.ViewportHeight)) continue;
            if (mark.Shape == SpriteShape.WindBarb0)
            {
                grid.Add(LabelLayout.Padded(LabelLayout.Symbol(at, RingPx, LabelLayout.NoOwner)));
                continue;
            }
            // Along the staff (true north up, clockwise) and to the side of its feathers.
            var (sin, cos) = Math.SinCos(mark.RotationRad);
            double side = mark.Mirrored ? -FeatherPx : FeatherPx;
            AddLine(at, At(StaffPx, 0));
            AddLine(At(StaffPx / 2, side), At(StaffPx, side));

            // World y grows southwards.
            ScreenPoint At(double up, double right) => camera.WorldToScreen(
                new WorldPoint(foot.X + (up * sin + right * cos) * px, foot.Y + (right * sin - up * cos) * px));
        }

        void AddLine(ScreenPoint a, ScreenPoint b) => grid.Add(LabelBox.Segment(a.X, a.Y, b.X, b.Y, LabelLayout.NoOwner));
    }
}

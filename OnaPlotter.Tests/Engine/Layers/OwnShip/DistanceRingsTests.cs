using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.OwnShip;

/// <summary>
/// <see cref="DistanceRings"/> on their own: what a change of the settings
/// reports, the labels after one, and the records of a ring. On the chart they
/// are <see cref="OwnShipLayerTests"/>.
/// </summary>
public class DistanceRingsTests
{
    [Test]
    public async Task Settings_Change_What_Is_Drawn_Only_While_The_Rings_Are_On()
    {
        var rings = new DistanceRings();

        await Assert.That(rings.Set(false, 2, 6)).IsFalse();
        await Assert.That(rings.Set(true, 2, 6)).IsTrue();
        await Assert.That(rings.Set(true, 2, 6)).IsFalse();
        await Assert.That(rings.Set(true, 1, 6)).IsTrue();
        await Assert.That(rings.Set(true, 1, 5)).IsTrue();
        await Assert.That(rings.Set(false, 1, 5)).IsTrue();
    }

    [Test]
    public async Task A_Label_Follows_The_Base_The_Count_And_The_Unit()
    {
        var rings = new DistanceRings();
        rings.Set(true, 0.5, 2);
        await Assert.That(rings.Label(1)).IsEqualTo("1 nm");

        rings.Set(true, 0.5, DistanceRings.MaxCount);
        await Assert.That(rings.Label(DistanceRings.MaxCount - 1)).IsEqualTo("4 nm");

        rings.Set(true, 2, DistanceRings.MaxCount);
        await Assert.That(rings.Label(1)).IsEqualTo("4 nm");

        rings.LabelUnit = Unit.Kilometers;
        await Assert.That(rings.Label(1)).IsEqualTo("7.4 km");
    }

    [Test]
    public async Task A_Ring_Is_One_Closed_Dashed_Circle_Round_The_Boat_Clockwise_From_North()
    {
        var rings = new DistanceRings();
        rings.Set(true, 1, 2);
        var records = new float[rings.Drawn * DistanceRings.Segments * LineRecord.Floats];
        var origin = Projection.ToWorld(54, 10);
        var centre = origin with { X = origin.X + 1e-4, Y = origin.Y + 2e-4 };

        await Assert.That(rings.Write(records, centre, 54, origin, default)).IsEqualTo(2 * DistanceRings.Segments);

        double radius = rings.RadiusMeters(1) / Projection.MetersPerWorldUnit(54);
        double chord = 2 * radius * Math.Sin(Math.PI / DistanceRings.Segments);
        var ring = records.AsMemory(DistanceRings.Segments * LineRecord.Floats);
        for (int s = 0; s < DistanceRings.Segments; s++)
        {
            var line = ring.Slice(s * LineRecord.Floats, LineRecord.Floats).ToArray();
            var next = ring.Slice((s + 1) % DistanceRings.Segments * LineRecord.Floats, LineRecord.Floats).ToArray();
            double bearing = 2 * Math.PI * s / DistanceRings.Segments;
            await Assert.That(line[LineRecord.X0] - 1e-4).IsEqualTo(radius * Math.Sin(bearing)).Within(1e-9);
            await Assert.That(line[LineRecord.Y0] - 2e-4).IsEqualTo(-radius * Math.Cos(bearing)).Within(1e-9);
            await Assert.That(line[LineRecord.X1]).IsEqualTo(next[LineRecord.X0]);
            await Assert.That(line[LineRecord.Y1]).IsEqualTo(next[LineRecord.Y0]);
            await Assert.That((double)line[LineRecord.Length]).IsEqualTo(s * chord).Within(1e-9);
        }
    }
}

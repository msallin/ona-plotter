using OnaPlotter.Engine.Radar;

namespace OnaPlotter.Tests.Engine.Radar;

public class RadarSpokeOriginsTests
{
    private const int Spokes = 130, Cells = 64;

    private static void NoneOutOfReach(int row) => throw new InvalidOperationException($"row {row} out of reach");

    [Test]
    public async Task Moves_Too_Small_For_A_Step_Add_Up()
    {
        var origins = new RadarSpokeOrigins(Spokes, Cells);
        origins.Place(5);
        for (int k = 0; k < 1000; k++) origins.Move(0.003, -0.002, NoneOutOfReach);

        var (x, y) = origins.Of(5);
        await Assert.That(x).IsEqualTo(-3).Within(1.0 / RadarSpokeOrigins.StepsPerCell);
        await Assert.That(y).IsEqualTo(2).Within(1.0 / RadarSpokeOrigins.StepsPerCell);
    }

    [Test]
    public async Task A_Row_Not_Painted_Yet_Is_Left_Behind_With_The_Others_And_One_Painted_Again_Is_On_The_Boat()
    {
        var origins = new RadarSpokeOrigins(Spokes, Cells);
        origins.Place(5);
        origins.Place(129);
        origins.Move(2, 0, NoneOutOfReach);
        origins.Place(5);

        await Assert.That(origins.Of(4)).IsEqualTo((-2.0, 0.0));
        await Assert.That(origins.Of(5)).IsEqualTo((0.0, 0.0));
        await Assert.That(origins.Of(129)).IsEqualTo((-2.0, 0.0));
    }

    [Test]
    public async Task A_Row_A_Radius_Behind_Is_Told_Once_And_Is_On_The_Boat_Again()
    {
        var origins = new RadarSpokeOrigins(Spokes, Cells);
        var gone = new List<int>();
        origins.Place(5);
        origins.Move(0, 40, gone.Add);
        origins.Place(6);
        origins.Move(0, 30, gone.Add);
        await Assert.That(origins.Of(5)).IsEqualTo((0.0, 0.0));
        origins.Move(0, 30, gone.Add);

        await Assert.That(gone).IsEquivalentTo([5]);
        await Assert.That(origins.Of(6)).IsEqualTo((0.0, -60.0));
        await Assert.That(origins.MaxOffsetCells).IsEqualTo(60);
    }
}

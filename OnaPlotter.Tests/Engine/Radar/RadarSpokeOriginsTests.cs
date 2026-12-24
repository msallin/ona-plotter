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
        origins.Place(5, hasEchoes: true);
        for (int k = 0; k < 1000; k++) origins.Move(0.003, -0.002, NoneOutOfReach);

        var (x, y) = origins.Of(5);
        await Assert.That(x).IsEqualTo(-3).Within(1.0 / RadarSpokeOrigins.StepsPerCell);
        await Assert.That(y).IsEqualTo(2).Within(1.0 / RadarSpokeOrigins.StepsPerCell);
    }

    [Test]
    public async Task A_Row_Not_Painted_Yet_Is_Left_Behind_With_The_Others_And_One_Painted_Again_Is_On_The_Boat()
    {
        var origins = new RadarSpokeOrigins(Spokes, Cells);
        origins.Place(5, hasEchoes: true);
        origins.Place(129, hasEchoes: true);
        origins.Move(2, 0, NoneOutOfReach);
        origins.Place(5, hasEchoes: true);

        await Assert.That(origins.Of(4)).IsEqualTo((-2.0, 0.0));
        await Assert.That(origins.Of(5)).IsEqualTo((0.0, 0.0));
        await Assert.That(origins.Of(129)).IsEqualTo((-2.0, 0.0));
    }

    [Test]
    public async Task Only_Rows_With_Echoes_Widen_The_Picture()
    {
        var origins = new RadarSpokeOrigins(Spokes, Cells);
        origins.Place(5, hasEchoes: true);
        origins.Move(3, 0, NoneOutOfReach);
        origins.Place(6, hasEchoes: false);
        origins.Move(3, 0, NoneOutOfReach);
        await Assert.That(origins.MaxOffsetCells).IsEqualTo(6);

        origins.Emptied(5);
        origins.Move(3, 0, NoneOutOfReach);
        await Assert.That(origins.MaxOffsetCells).IsEqualTo(0);
    }

    [Test]
    public async Task A_Row_A_Radius_Behind_Is_Told_Once_And_Is_On_The_Boat_Again()
    {
        var origins = new RadarSpokeOrigins(Spokes, Cells);
        var gone = new List<int>();
        origins.Place(5, hasEchoes: true);
        origins.Move(0, 40, gone.Add);
        origins.Place(6, hasEchoes: true);
        origins.Move(0, 30, gone.Add);
        await Assert.That(origins.Of(5)).IsEqualTo((0.0, 0.0));
        origins.Move(0, 30, gone.Add);

        await Assert.That(gone).IsEquivalentTo([5]);
        await Assert.That(origins.Of(6)).IsEqualTo((0.0, -60.0));
        await Assert.That(origins.MaxOffsetCells).IsEqualTo(60);
    }
}

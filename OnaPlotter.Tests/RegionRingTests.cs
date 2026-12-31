using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Tests;

/// <summary>
/// Layered coverage for <see cref="RegionRing.Contains"/>: white-
/// box edge crossings (point above / below / on the ring),
/// equivalence-class boundaries (null / sub-3 / closed-ring duplicate),
/// and realistic anchorage / no-go scenarios that drive the
/// hazard alarm.
/// </summary>
public class RegionRingTests
{
    // 10x10 axis-aligned square centred at (5, 5). [lat, lon] order.
    private static readonly double[][] Square =
    [
        [0.0, 0.0],
        [0.0, 10.0],
        [10.0, 10.0],
        [10.0, 0.0],
    ];

    // Same square but explicitly closed (last point == first), as
    // SignalK regions arrive after RegionRing.ParseRing.
    private static readonly double[][] ClosedSquare =
    [
        [0.0, 0.0],
        [0.0, 10.0],
        [10.0, 10.0],
        [10.0, 0.0],
        [0.0, 0.0],
    ];

    // Concave "L" shape so a horizontal ray through it crosses 4 edges
    // for some y - catches a refactor that breaks the inside/outside
    // alternation when the ray hits more than two edges.
    private static readonly double[][] ConcaveL =
    [
        [0, 0],
        [0, 10],
        [4, 10],
        [4, 4],
        [10, 4],
        [10, 0],
    ];

    // --- white box --------------------------------------------------

    [Test]
    public async Task Contains_PointInsideSquare_ReturnsTrue()
    {
        await Assert.That(RegionRing.Contains(Square, 5.0, 5.0)).IsTrue();
    }

    [Test]
    public async Task Contains_PointOutsideSquare_ReturnsFalse()
    {
        // Outside on each side.
        await Assert.That(RegionRing.Contains(Square, -1.0, 5.0)).IsFalse();
        await Assert.That(RegionRing.Contains(Square, 11.0, 5.0)).IsFalse();
        await Assert.That(RegionRing.Contains(Square, 5.0, -1.0)).IsFalse();
        await Assert.That(RegionRing.Contains(Square, 5.0, 11.0)).IsFalse();
    }

    [Test]
    public async Task Contains_ClosedRing_BehavesSameAsOpen()
    {
        // GeoJSON regions arrive with the first vertex repeated at the
        // end. The crossing-number walker mustn't double-count the
        // closing edge.
        await Assert.That(RegionRing.Contains(ClosedSquare, 5.0, 5.0)).IsTrue();
        await Assert.That(RegionRing.Contains(ClosedSquare, -1.0, 5.0)).IsFalse();
    }

    [Test]
    public async Task Contains_ConcaveShape_HandlesNotchInsideOutside()
    {
        // Inside the L's vertical arm.
        await Assert.That(RegionRing.Contains(ConcaveL, 8.0, 2.0)).IsTrue();
        // Inside the L's horizontal arm.
        await Assert.That(RegionRing.Contains(ConcaveL, 2.0, 6.0)).IsTrue();
        // The notch - visually inside the bounding box, but OUTSIDE
        // the L itself. Most algorithm bugs surface here.
        await Assert.That(RegionRing.Contains(ConcaveL, 8.0, 8.0)).IsFalse();
    }

    // --- equivalence classes ----------------------------------------

    [Test]
    public async Task Contains_NullRing_ReturnsFalse()
    {
        await Assert.That(RegionRing.Contains(null, 5.0, 5.0)).IsFalse();
    }

    [Test]
    public async Task Contains_SubTriangleRing_ReturnsFalse()
    {
        // Two-vertex "ring" is a line segment; not an enclosed area.
        double[][] line = [[0, 0], [10, 10]];
        await Assert.That(RegionRing.Contains(line, 5.0, 5.0)).IsFalse();

        // Empty ring.
        double[][] empty = [];
        await Assert.That(RegionRing.Contains(empty, 5.0, 5.0)).IsFalse();
    }

    [Test]
    public async Task A_Corner_That_Is_No_Position_Is_Passed_Over_And_Its_Neighbours_Joined()
    {
        // Each on a side the boat's parallel crosses: the ring's first
        // corner, and one half way up its east side.
        double[][][] rings =
        [
            [[0], [0, 0], [0, 10], [10, 10], [10, 0]],
            [[0, 0], [0, 10], [double.NaN, 10], [10, 10], [10, 0]],
        ];
        foreach (var ring in rings)
        {
            await Assert.That(RegionRing.Contains(ring, 5, 5)).IsTrue();
            await Assert.That(RegionRing.Contains(ring, 5, -5)).IsFalse();
            await Assert.That(RegionRing.Contains(ring, 5, 15)).IsFalse();
        }
    }

    // --- realistic-scenario coverage --------------------------------

    [Test]
    public async Task Contains_LakeOfConstance_NoGoZone_FiresInsideOnly()
    {
        // Approximate ferry-lane no-go area near Konstanz in Lake
        // Constance. Coordinates picked to bracket a real-ish region;
        // the boat is either on the ferry lane (fire) or just outside.
        // [lat, lon] in degrees.
        double[][] ferryLane =
        [
            [47.6580, 9.1700],
            [47.6580, 9.1820],
            [47.6620, 9.1820],
            [47.6620, 9.1700],
            [47.6580, 9.1700],
        ];

        // Boat in the middle of the lane - alarm should fire.
        await Assert.That(RegionRing.Contains(ferryLane, 47.6600, 9.1760)).IsTrue();
        // Boat ~150 m north of the lane - safe.
        await Assert.That(RegionRing.Contains(ferryLane, 47.6635, 9.1760)).IsFalse();
    }

    [Test]
    public async Task Contains_PointOnTheSouthernOrWesternEdge_ReturnsTrue()
    {
        // The southern and the western edge sound the hazard alarm.
        await Assert.That(RegionRing.Contains(Square, 0.0, 5.0)).IsTrue();
        await Assert.That(RegionRing.Contains(Square, 5.0, 0.0)).IsTrue();
    }

    // --- round the world ---------------------------------------------

    [Test]
    [Arguments(179.0, -179.0)]
    [Arguments(179.0, 181.0)]
    [Arguments(-181.0, -179.0)]
    public async Task Contains_BoxOverTheAntimeridian_IsItsTwoDegrees(double west, double east)
    {
        double[][] box = [[-1, west], [-1, east], [1, east], [1, west]];
        foreach (double lon in new[] { 179.5, -179.5, 180, -180, 539.5 })
            await Assert.That(RegionRing.Contains(box, 0, lon)).IsTrue();
        foreach (double lon in new[] { 178.5, -178.5, 0 })
            await Assert.That(RegionRing.Contains(box, 0, lon)).IsFalse();
    }

    [Test]
    public async Task Contains_WorldBand_HoldsEveryLongitude()
    {
        // With and without corners on the way; the middle ones off centre,
        // so the short way folds only one of the band's halves.
        double[][][] bands =
        [
            [[-5, -180], [-5, 180], [5, 180], [5, -180]],
            [[-5, -180], [-5, 10], [-5, 180], [5, 180], [5, 10], [5, -180]],
        ];
        foreach (var band in bands)
        {
            foreach (double lon in new[] { -179.9, -90, 0, 5, 11, 90, 179.9 })
            {
                await Assert.That(RegionRing.Contains(band, 0, lon)).IsTrue();
                await Assert.That(RegionRing.Contains(band, 6, lon)).IsFalse();
            }
        }
    }

    [Test]
    public async Task Contains_CornersOnBothSidesOfTheAntimeridian_TakesTheShortWay()
    {
        double[][] box = [[0, 179], [0, 180], [1, -180], [1, -179]];
        await Assert.That(RegionRing.Of(box).ShortWay).IsTrue();
        await Assert.That(RegionRing.Of(box).East - RegionRing.Of(box).West).IsEqualTo(2).Within(1e-9);
        await Assert.That(RegionRing.Contains(box, 0.5, 0)).IsFalse();
    }

    [Test]
    public async Task Contains_AnEdgeLongerThanHalfTheWorld_GoesTheShortWayUnlessItHasACornerOnIt()
    {
        double[][] box = [[-5, -100], [-5, 100], [5, 100], [5, -100]];
        await Assert.That(RegionRing.Contains(box, 0, 0)).IsFalse();
        await Assert.That(RegionRing.Contains(box, 0, 180)).IsTrue();
        double[][] cornered = [[-5, -100], [-5, 0], [-5, 100], [5, 100], [5, 0], [5, -100]];
        await Assert.That(RegionRing.Contains(cornered, 0, 0)).IsTrue();
        await Assert.That(RegionRing.Contains(cornered, 0, 180)).IsFalse();
    }

    [Test]
    public async Task Contains_RingRoundAPole_ReadsItsLongitudesAsGiven()
    {
        double[][] cap = [[70, -180], [70, -60], [70, 60], [70, 180], [89, 180], [89, -180]];
        foreach (double lon in new[] { -170d, 0, 170 })
            await Assert.That(RegionRing.Contains(cap, 80, lon)).IsTrue();
        await Assert.That(RegionRing.Contains(cap, 60, 0)).IsFalse();
        // North of the Mercator chart too.
        await Assert.That(RegionRing.Contains(cap, 87, 0)).IsTrue();
        await Assert.That(RegionRing.Contains(cap, 89.5, 0)).IsFalse();
    }

    [Test]
    public async Task Contains_FigureEightOverTheAntimeridian_IsNotTakenForAWorldBand()
    {
        // Its lobes cancel, as a band's edges do that the short way folds.
        double[][] eight = [[-1, 179], [0, 180], [1, -179], [-1, -179], [0, 180], [1, 179]];
        await Assert.That(RegionRing.Of(eight).ShortWay).IsTrue();
        await Assert.That(RegionRing.Contains(eight, 0, 179.2)).IsTrue();
        await Assert.That(RegionRing.Contains(eight, 0, -179.2)).IsTrue();
        await Assert.That(RegionRing.Contains(eight, 0, 0)).IsFalse();
    }

    [Test]
    public async Task Contains_EdgeOfExactlyHalfTheWorldAfterAnUnwrappedOne_GoesAsGiven()
    {
        // -179 is read as 181, and the 180 degrees to 1 run east from it.
        double[][] ring = [[0, 179], [0, -179], [10, 1], [10, -90]];
        await Assert.That((RegionRing.Of(ring).West, RegionRing.Of(ring).East)).IsEqualTo((179d, 361d));
        await Assert.That(RegionRing.Contains(ring, 1, -166)).IsTrue();
        await Assert.That(RegionRing.Contains(ring, 1, 175)).IsFalse();
    }

    [Test]
    public async Task Contains_LongitudesNoChartHas_IsFalse()
    {
        double[][] far = [[0, 1e20], [1, 1e20], [2, 1e20]];
        await Assert.That(RegionRing.Of(far).IsUsable).IsFalse();
        await Assert.That(RegionRing.Contains(far, 1, 0)).IsFalse();
        await Assert.That(RegionRing.Contains(Square, 5, double.NaN)).IsFalse();
        await Assert.That(RegionRing.Contains(Square, 5, 1e35)).IsFalse();
    }

    [Test]
    [Arguments(0, 720, 1, true)]       // two turns round the world
    [Arguments(0, 721, 1, false)]
    [Arguments(35_999, 36_000, 1, true)]
    [Arguments(36_000, 36_001, 1, false)]
    [Arguments(-36_000, -35_999, 1, true)]
    [Arguments(-36_001, -36_000, 1, false)]
    public async Task A_Ring_Is_Usable_Up_To_Two_Turns_Wide_And_A_Hundred_Turns_Away(
        double west, double east, double height, bool usable)
    {
        // Corners less than half a turn apart, so the ring is as wide as given.
        double[][] ring = [.. Enumerable.Range(0, 6).Select(i => new[] { 0, west + (east - west) * i / 5 }), [height, east]];

        await Assert.That(RegionRing.Of(ring).IsUsable).IsEqualTo(usable);
    }

    [Test]
    public async Task Contains_APositionAHundredTurnsRound_IsRead() =>
        // On the western edge, which is inside.
        await Assert.That(RegionRing.Contains(Square, 5, 36_000)).IsTrue();

    [Test]
    public async Task Contains_JustInsideTheNorthernEdge() =>
        // Nearer to the edge than latitudes are told apart before they are projected.
        await Assert.That(RegionRing.Contains(Square, 10 - 1e-10, 5)).IsTrue();

    [Test]
    public async Task Contains_AtTheEdgeOfTheChart_GoesByTheDegrees()
    {
        double[][] cap = [[70, -180], [70, -60], [70, 60], [70, 180], [89, 180], [89, -180]];

        await Assert.That(RegionRing.Contains(cap, Projection.MaxLatitude, 0)).IsTrue();
    }

    [Test]
    public async Task Contains_WorldBandThatFoldsToASliver_IsStillABand()
    {
        // A corner a hair off leaves the short way a sliver of area, not nothing.
        double[][] band = [[-5, -180], [-5, 10], [-5, 180], [5, 180], [5, 10 + 1e-10], [5, -180]];

        await Assert.That(RegionRing.Of(band).ShortWay).IsFalse();
        await Assert.That(RegionRing.Contains(band, 0, 0)).IsTrue();
    }

    [Test]
    public async Task IsOutline_TakesOnlyARingThatIsWhole()
    {
        await Assert.That(RegionRing.IsOutline(Square)).IsTrue();
        await Assert.That(RegionRing.IsOutline([[90, 0], [89, 170], [89, -170]])).IsTrue();
        await Assert.That(RegionRing.IsOutline(null)).IsFalse();
        await Assert.That(RegionRing.IsOutline([])).IsFalse();
        // A figure eight, and a harbour of a few metres over the antimeridian.
        await Assert.That(RegionRing.IsOutline([[0, 0], [1, 1], [0, 1], [1, 0]])).IsTrue();
        await Assert.That(RegionRing.IsOutline([[10, 180], [10.0001, -179.9999], [10, -179.9998]])).IsTrue();
        // Nothing but a line, however many corners it has.
        await Assert.That(RegionRing.IsOutline([[0, 0], [1, 1], [0, 0], [1, 1]])).IsFalse();
        await Assert.That(RegionRing.IsOutline([[47, 8], [47.1, 8.1], [47.2, 8.2], [47, 8]])).IsFalse();
        await Assert.That(RegionRing.IsOutline([[10, 179], [11, 180], [12, -179]])).IsFalse();
        await Assert.That(RegionRing.IsOutline([[0, 0], [91, 0], [1, 1], [0, 1]])).IsFalse();
        await Assert.That(RegionRing.IsOutline([[0, 0], [1, double.NaN], [1, 1], [0, 1]])).IsFalse();
        await Assert.That(RegionRing.IsOutline([[0, 1e20], [1, 1e20], [1, 2e20]])).IsFalse();
    }

    [Test]
    public async Task Contains_IsWhatTheChartFills()
    {
        // Slanted edges, so where they run between their corners counts.
        var rng = new Random(0x4EC7);
        var rings = new RegionRings();
        for (int run = 0; run < 300; run++)
        {
            double lat0 = -75 + 150 * rng.NextDouble(), lon0 = -180 + 360 * rng.NextDouble(), size = 0.01 + 8 * rng.NextDouble();
            double[] At() => [lat0 + size * (rng.NextDouble() - 0.5), Projection.NormalizeLongitude(lon0 + size * (rng.NextDouble() - 0.5))];
            double[][] ring = [.. Enumerable.Range(0, 3 + rng.Next(8)).Select(_ => At())];
            // Now and then a band round the world, at places in it.
            if (run % 20 == 0)
            {
                ring = [[lat0, -180], [lat0 + 1, 0], [lat0, 180], [lat0 + size, 180], [lat0 + size, -180]];
                lon0 = 0;
            }
            rings.Read([ring]);
            var points = rings[0].ToArray();
            var corners = points.AsMemory(..^1);
            double middle = (points.Min(p => p.X) + points.Max(p => p.X)) / 2;
            for (int i = 0; i < 40; i++)
            {
                var at = At();
                bool filled = EvenOdd.Contains(corners.Span, WorldWrap.Near(Projection.ToWorld(at[0], at[1]), middle));
                if (RegionRing.Contains(ring, at[0], at[1]) != filled)
                    throw new InvalidOperationException($"run {run}: the chart {(filled ? "fills" : "leaves")} {at[0]}, {at[1]}");
            }
        }
        await Assert.That(rings.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Band_Round_The_World_With_Rounding_In_Its_Corners_Is_Still_Read_As_Given()
    {
        var reading = RegionRing.Of([[0, -180], [0, 180.0000000000001], [1, 180.0000000000001], [1, -180]]);

        await Assert.That((reading.ShortWay, reading.West, reading.East)).IsEqualTo((false, -180.0, 180.0000000000001));
    }

    [Test]
    public async Task A_Band_Folded_To_Just_The_Least_Area_Is_Read_As_Given()
    {
        // The short way round the area is, to the bit, a millionth of a
        // millionth of the area as given.
        var reading = RegionRing.Of(
            [[0, -180], [0, 180], [1, 180], [1, -180], [1.546188226558454, -180], [0, -180 + 4.656612873077393e-10]]);

        await Assert.That(reading.ShortWay).IsFalse();
    }
}

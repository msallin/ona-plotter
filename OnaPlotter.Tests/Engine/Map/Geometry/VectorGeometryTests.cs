using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="GeoPosition"/>, <see cref="VectorGeometry"/>,
/// <see cref="CogVector"/> and <see cref="CurrentArrow"/>. The expected
/// endpoints and labels are computed outside them, the ring's as the ellipse
/// a ground circle projects to.
/// </summary>
public class VectorGeometryTests
{
    private const double WorldTolerance = 1e-12;

    private static readonly GeoPosition Kiel = new(54.3, 10.15);

    private static async Task AssertWorld(WorldPoint actual, double lat, double lon)
    {
        var expected = Projection.ToWorld(lat, lon);
        await Assert.That(actual.X).IsEqualTo(expected.X).Within(WorldTolerance);
        await Assert.That(actual.Y).IsEqualTo(expected.Y).Within(WorldTolerance);
    }

    private static FramePos Pos(in GeoPosition at, double? cogRad, double? sogMs, double? headingRad = null) =>
        new(at.Lat, at.Lon, headingRad, cogRad, sogMs, null, default);

    // --- GeoPosition ---

    [Test]
    public async Task GeoPosition_ProjectsOnce_AndComparesByCoordinates()
    {
        var p = new GeoPosition(54.3, 10.15);
        await Assert.That(p.World).IsEqualTo(Projection.ToWorld(54.3, 10.15));
        await Assert.That(new GeoPosition(0.0, 10).Equals(new GeoPosition(-0.0, 10))).IsTrue();
        await Assert.That(new GeoPosition(54.3, 10.15).Equals(new GeoPosition(54.3, 10.16))).IsFalse();
    }

    [Test]
    public async Task GeoPosition_Default_IsNotAPosition()
    {
        await Assert.That(() => default(GeoPosition).World).Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(double.NaN, 0.0)]
    [Arguments(0.0, double.PositiveInfinity)]
    public async Task GeoPosition_NonFinite_Throws(double lat, double lon)
    {
        await Assert.That(() => new GeoPosition(lat, lon)).Throws<ArgumentOutOfRangeException>();
    }

    // --- Destination ---

    [Test]
    public async Task Destination_ZeroDistance_IsTheStart()
    {
        await AssertWorld(VectorGeometry.Destination(47, 8, 0, 0), 47, 8);
    }

    [Test]
    public async Task Destination_North_IncreasesLatitude_East_IncreasesLongitude()
    {
        var start = Projection.ToWorld(47, 8);
        // North on the chart is up: world Y shrinks.
        await Assert.That(VectorGeometry.Destination(47, 8, 0, 10_000).Y).IsLessThan(start.Y);
        await Assert.That(VectorGeometry.Destination(47, 8, Math.PI / 2, 10_000).X).IsGreaterThan(start.X);
    }

    [Test]
    public async Task Destination_IsTheGreatCirclePoint()
    {
        // 3000 m due north on the sphere: 10 minutes at 5 m/s.
        await AssertWorld(VectorGeometry.Destination(47, 8, 0, 3000), 47.02697964817756, 8);
    }

    [Test]
    public async Task Destination_AcrossTheAntimeridian_StaysInTheStartsWorldCopy()
    {
        // Lon 180.02896050704427, not wrapped to -179.97: the vector ends just
        // past X = 1.
        var end = VectorGeometry.Destination(-33.8, 179.99, Math.PI / 2, 6 * 600);
        await AssertWorld(end, -33.79999387656473, 180.02896050704427);
        await Assert.That(end.X).IsGreaterThan(1.0);
    }

    [Test]
    [Arguments(double.NaN, 100.0)]
    [Arguments(0.0, double.PositiveInfinity)]
    public async Task Destination_NonFiniteBearingOrDistance_Throws(double bearing, double meters)
    {
        await Assert.That(() => VectorGeometry.Destination(47, 8, bearing, meters)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Destination_NonFiniteStart_Throws()
    {
        await Assert.That(() => VectorGeometry.Destination(double.NaN, 8, 0, 100)).Throws<ArgumentOutOfRangeException>();
    }

    // --- Circle ---

    [Test]
    public async Task Circle_IsClosed_ClockwiseFromNorth_AndEveryVertexIsOnTheCircle()
    {
        const double lat = 54.45, lon = 10.30, radius = 250;
        var ring = new WorldPoint[33];
        VectorGeometry.Circle(lat, lon, radius, ring);
        await Assert.That(ring[32]).IsEqualTo(ring[0]);
        var centre = Projection.ToWorld(lat, lon);
        // Vertex 0 due north, vertex 8 due east (32 vertices: 90 degrees).
        await Assert.That(ring[0].X).IsEqualTo(centre.X).Within(1e-15);
        await Assert.That(ring[0].Y).IsLessThan(centre.Y);
        await Assert.That(ring[8].X).IsGreaterThan(centre.X);
        for (int i = 0; i < 32; i++)
        {
            var (vLat, vLon) = Projection.ToLatLon(ring[i]);
            await Assert.That(GeoMath.HaversineMeters(lat, lon, vLat, vLon)).IsEqualTo(radius).Within(1e-6);
            // Angular difference, so 359.9999999 matches 0.
            double off = GeoMath.BearingDeg(lat, lon, vLat, vLon) - i * 360.0 / 32;
            await Assert.That(Math.Abs((off % 360 + 540) % 360 - 180)).IsLessThan(1e-6);
        }
    }

    [Test]
    [Arguments(54.45, 1000.0)]
    [Arguments(-33.8, 500.0)]
    [Arguments(0.0, 100.0)]
    public async Task Circle_IsTheProjectedEllipse(double lat, double radius)
    {
        // In world units: the ellipse through the circle's north and south
        // points, centred between them on the projected plane, with the
        // east radius at that centre's latitude.
        const double lon = 10.3, d = Math.PI / 180;
        double latR = radius / 6371000 / d;
        var top = Projection.ToWorld(lat + latR, lon);
        var bottom = Projection.ToWorld(lat - latR, lon);
        var p = new WorldPoint(0.5 * (top.X + bottom.X), 0.5 * (top.Y + bottom.Y));
        double lat2 = Projection.ToLatLon(p).Lat;
        double lngR = Math.Acos((Math.Cos(latR * d) - Math.Sin(lat * d) * Math.Sin(lat2 * d))
            / (Math.Cos(lat * d) * Math.Cos(lat2 * d))) / d;
        double rx = p.X - Projection.ToWorld(lat2, lon - lngR).X;
        double ry = p.Y - top.Y;

        var ring = new WorldPoint[CourseLineGeometry.RingSegments + 1];
        VectorGeometry.Circle(lat, lon, radius, ring);
        double worst = 0;
        foreach (var v in ring)
        {
            double ex = (v.X - p.X) / rx, ey = (v.Y - p.Y) / ry;
            worst = Math.Max(worst, Math.Abs(Math.Sqrt(ex * ex + ey * ey) - 1));
        }
        // Under 2 parts in 10^4 of the radius: 0.2 px on a ring 1000 px
        // across on screen.
        await Assert.That(worst).IsLessThan(2e-4);
    }

    [Test]
    public async Task Circle_RejectsTooFewPointsAndBadRadii()
    {
        await Assert.That(() => VectorGeometry.Circle(54, 10, 100, new WorldPoint[3])).ThrowsExactly<ArgumentException>();
        foreach (double r in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity })
            await Assert.That(() => VectorGeometry.Circle(54, 10, r, new WorldPoint[4])).Throws<ArgumentOutOfRangeException>();
    }

    // --- CogVector ---

    [Test]
    [Arguments(double.NaN, null)]
    [Arguments(null, double.PositiveInfinity)]
    public async Task CogVector_ANonFiniteCourseOrSpeed_Throws_EvenWithoutTheOther(double? cogRad, double? sogMs)
    {
        await Assert.That(() => new CogVector().Update(Kiel, Pos(Kiel, cogRad, sogMs), 10)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task CurrentArrow_AnEndlessDrift_Throws()
    {
        var current = new FrameCurrentArrow(Kiel.Lat, Kiel.Lon, 1, double.PositiveInfinity);
        await Assert.That(() => new CurrentArrow().Update(Kiel, current)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task CogVector_NullCog_NullSog_OrBelowTenthOfAMetrePerSecond_IsHidden()
    {
        var north = new GeoPosition(47, 8);
        foreach (var pos in new[] { Pos(north, null, 5), Pos(north, 0, null), Pos(north, 0, 0.05) })
        {
            var v = new CogVector();
            await Assert.That(v.Update(north, pos, 10)).IsEqualTo(CogVectorChanges.None);
            await Assert.That(v.IsVisible).IsFalse();
            await Assert.That(v.Label.Length).IsEqualTo(0);
        }
    }

    [Test]
    public async Task CogVector_ValidInputs_PointAheadWithTheLabel()
    {
        // 10 minutes due north at 5 m/s: 47.02697964817756 N, and 3000 m is
        // 1.6 nm.
        var north = new GeoPosition(47, 8);
        var v = new CogVector();
        await Assert.That(v.Update(north, Pos(north, 0, 5), 10)).IsEqualTo(CogVectorChanges.Vector | CogVectorChanges.Label);
        await Assert.That(v.IsVisible).IsTrue();
        await Assert.That(v.Segment.Start).IsEqualTo(north.World);
        await AssertWorld(v.Segment.End, 47.02697964817756, 8);
        await Assert.That(v.Label.ToString()).IsEqualTo("10min / 1.6nm");
    }

    [Test]
    public async Task CogVector_ExplicitAndFallbackMinutes_GiveTheEndpoint()
    {
        // 6 minutes at 3.4 m/s; 0 minutes falls back to 10.
        var v = new CogVector();
        v.Update(Kiel, Pos(Kiel, 1.2, 3.4), 6);
        await AssertWorld(v.Segment.End, 54.30398744571036, 10.167583329179982);
        await Assert.That(v.Label.ToString()).IsEqualTo("6min / 0.7nm");
        v.Update(Kiel, Pos(Kiel, 1.2, 3.4), 0);
        await AssertWorld(v.Segment.End, 54.306644322071215, 10.179307440719795);
        await Assert.That(v.Label.ToString()).IsEqualTo("10min / 1.1nm");
    }

    [Test]
    [Arguments(5.0, 10.0, "10min / 1.6nm")]
    [Arguments(2.5, 10.0, "10min / 0.8nm")]
    [Arguments(0.1, 10.0, "10min / 0.0nm")]
    [Arguments(3.087, 6.0, "6min / 0.6nm")]
    [Arguments(1.2345, 2.5, "3min / 0.1nm")]
    [Arguments(7.716, 15.0, "15min / 3.7nm")]
    [Arguments(0.1543, 1.0, "1min / 0.0nm")]
    [Arguments(4.63, 0.5, "1min / 0.1nm")]
    public async Task CogVector_Label_RoundsHalfUp(double sogMs, double minutes, string expected)
    {
        // 2.5 and 0.5 minutes are ties, which go up.
        var v = new CogVector();
        v.Update(Kiel, Pos(Kiel, 0.3, sogMs), minutes);
        await Assert.That(v.Label.ToString()).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0.5, 0.05, "1min / 0.1nm")]
    [Arguments(1.5, 0.15, "2min / 0.1nm")]
    [Arguments(2.5, 0.25, "3min / 0.3nm")]
    [Arguments(3.5, 0.35, "4min / 0.3nm")]
    [Arguments(10.0, 0.45, "10min / 0.5nm")]
    [Arguments(10.0, 0.75, "10min / 0.8nm")]
    [Arguments(10.0, 1.05, "10min / 1.1nm")]
    [Arguments(10.0, 2.25, "10min / 2.3nm")]
    [Arguments(10.0, 1.625, "10min / 1.6nm")]
    public async Task TryFormatLabel_RoundsTiesUp_AndEverythingElseOnTheExactValue(
        double minutes, double distNm, string expected)
    {
        // Rounded half up. 0.5, 1.5, 2.5, 3.5, 0.25, 0.75 and 2.25 are exact
        // ties (half to even would print 0, 2, 2, 4, 0.2, 0.8 and 2.2); 0.15
        // and 0.35 sit just below a tie, 0.05, 0.45 and 1.05 just above.
        var buffer = new char[32];
        await Assert.That(CogVector.TryFormatLabel(buffer, minutes, distNm, Unit.NauticalMiles, out int written)).IsTrue();
        await Assert.That(new string(buffer, 0, written)).IsEqualTo(expected);
    }

    [Test]
    public async Task TryFormatLabel_TooShortABuffer_ReportsFalse()
    {
        // "10min / 1.6nm" is 13 characters; every part must fit.
        for (int length = 0; length < 13; length++)
            await Assert.That(CogVector.TryFormatLabel(new char[length], 10, 1.62, Unit.NauticalMiles, out _)).IsFalse();
        await Assert.That(CogVector.TryFormatLabel(new char[13], 10, 1.62, Unit.NauticalMiles, out int written)).IsTrue();
        await Assert.That(written).IsEqualTo(13);
    }

    [Test]
    public async Task CogVector_ALabelPastTheBuffer_GrowsIt()
    {
        var v = new CogVector();
        v.Update(Kiel, Pos(Kiel, 0.3, 0.2), 1e30);
        await Assert.That(v.Label.ToString()).IsEqualTo(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{1e30:F0}min / {0.2 * 1e30 * 60 * (1.0 / 1852):F1}nm"));
        await Assert.That(v.Update(Kiel, Pos(Kiel, 0.3, 5), 10)).IsEqualTo(CogVectorChanges.Vector | CogVectorChanges.Label);
        await Assert.That(v.Label.ToString()).IsEqualTo("10min / 1.6nm");
    }

    [Test]
    public async Task CogVector_NewInputsWithTheSameResult_ReportNoChange()
    {
        // An invalid look-ahead and an explicit 10 minutes draw the same
        // vector with the same label.
        var v = new CogVector();
        v.Update(Kiel, Pos(Kiel, 1.2, 3.4), 0);
        await Assert.That(v.Update(Kiel, Pos(Kiel, 1.2, 3.4), 10)).IsEqualTo(CogVectorChanges.None);
        await Assert.That(v.Update(Kiel, Pos(Kiel, 1.2, 3.4), double.NaN)).IsEqualTo(CogVectorChanges.None);
    }

    [Test]
    public async Task WorldsAway_IsTheShiftProjectionUnwrapNearApplies()
    {
        var rng = new Random(0xA17);
        for (int i = 0; i < 2000; i++)
        {
            double x = rng.NextDouble() * 6 - 3, reference = rng.NextDouble() * 6 - 3;
            await Assert.That(x - VectorGeometry.WorldsAway(x, reference)).IsEqualTo(Projection.UnwrapNear(x, reference));
        }
        await Assert.That(VectorGeometry.WorldsAway(Projection.ToWorld(0, -179.9).X, Projection.ToWorld(0, 179.9).X)).IsEqualTo(-1.0);
    }

    [Test]
    public async Task CogVector_ReportsOnlyWhatChanged()
    {
        var v = new CogVector();
        v.Update(Kiel, Pos(Kiel, 1.2, 3.4), 10);
        // Same inputs; a heading change does not move the vector either.
        await Assert.That(v.Update(Kiel, Pos(Kiel, 1.2, 3.4), 10)).IsEqualTo(CogVectorChanges.None);
        await Assert.That(v.Update(Kiel, Pos(Kiel, 1.2, 3.4, headingRad: 2.0), 10)).IsEqualTo(CogVectorChanges.None);
        // The boat moves: the vector does, its label text does not.
        var moved = new GeoPosition(54.301, 10.15);
        await Assert.That(v.Update(moved, Pos(moved, 1.2, 3.4), 10)).IsEqualTo(CogVectorChanges.Vector);
        // A speed change too small for the label's 0.1 nm.
        await Assert.That(v.Update(moved, Pos(moved, 1.2, 3.41), 10)).IsEqualTo(CogVectorChanges.Vector);
        // Too slow: both go.
        await Assert.That(v.Update(moved, Pos(moved, 1.2, 0.05), 10)).IsEqualTo(CogVectorChanges.Vector | CogVectorChanges.Label);
        await Assert.That(v.IsVisible).IsFalse();
        // Still too slow, other inputs: nothing to redraw.
        await Assert.That(v.Update(moved, Pos(moved, 1.3, 0.06), 10)).IsEqualTo(CogVectorChanges.None);
    }

    [Test]
    public async Task CogVector_Clear_HidesUntilTheNextUpdateDrawsItAgain()
    {
        var v = new CogVector();
        v.Update(Kiel, Pos(Kiel, 1.2, 3.4), 10);
        v.Clear();
        await Assert.That(v.IsVisible).IsFalse();
        await Assert.That(v.Label.Length).IsEqualTo(0);
        await Assert.That(v.Update(Kiel, Pos(Kiel, 1.2, 3.4), 10)).IsEqualTo(CogVectorChanges.Vector | CogVectorChanges.Label);
    }

    [Test]
    public async Task CogVector_RejectsAnotherFixOrNonFiniteInputs()
    {
        var v = new CogVector();
        await Assert.That(() => v.Update(Kiel, Pos(new GeoPosition(54.4, 10.15), 1.2, 3.4), 10)).ThrowsExactly<ArgumentException>();
        await Assert.That(() => v.Update(Kiel, Pos(Kiel, double.NaN, 3.4), 10)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => v.Update(Kiel, Pos(Kiel, 1.2, double.PositiveInfinity), 10)).Throws<ArgumentOutOfRangeException>();
    }

    // --- CurrentArrow ---

    [Test]
    [Arguments(0.0, 200.0)]
    [Arguments(0.5, 200.0)]
    [Arguments(1.0, 400.0)]
    [Arguments(2.5, 1000.0)]
    [Arguments(10.0, 1000.0)]
    public async Task CurrentArrow_Length_IsDriftTimes400_ClampedTo200To1000(double drift, double meters)
    {
        await Assert.That(CurrentArrow.LengthMeters(drift)).IsEqualTo(meters);
    }

    [Test]
    [Arguments(0.2, 50.8992514715948, -1.397406789139185)]
    [Arguments(1.0, 50.89850288574686, -1.394813661652841)]
    [Arguments(3.0, 50.89625678358024, -1.387034779455541)]
    public async Task CurrentArrow_End_ScalesWithTheDrift(double drift, double endLat, double endLon)
    {
        // The great-circle point from the boat on 2.0 rad, 400 m per m/s of
        // drift, at least 200 m and at most 1000 m.
        var boat = new GeoPosition(50.9, -1.4);
        var arrow = new CurrentArrow();
        await Assert.That(arrow.Update(boat, new FrameCurrentArrow(50.9, -1.4, 2.0, drift))).IsTrue();
        await Assert.That(arrow.IsVisible).IsTrue();
        await Assert.That(arrow.Segment.Start).IsEqualTo(boat.World);
        await AssertWorld(arrow.Segment.End, endLat, endLon);
    }

    [Test]
    public async Task CurrentArrow_ReportsOnlyAMovedArrow()
    {
        var boat = new GeoPosition(50.9, -1.4);
        var arrow = new CurrentArrow();
        arrow.Update(boat, new FrameCurrentArrow(50.9, -1.4, 2.0, 0.1));
        await Assert.That(arrow.Update(boat, new FrameCurrentArrow(50.9, -1.4, 2.0, 0.1))).IsFalse();
        // 0.1 and 0.2 m/s both clamp to 200 m.
        await Assert.That(arrow.Update(boat, new FrameCurrentArrow(50.9, -1.4, 2.0, 0.2))).IsFalse();
        await Assert.That(arrow.Update(boat, new FrameCurrentArrow(50.9, -1.4, 2.1, 0.2))).IsTrue();
        arrow.Clear();
        await Assert.That(arrow.IsVisible).IsFalse();
        await Assert.That(arrow.Update(boat, new FrameCurrentArrow(50.9, -1.4, 2.1, 0.2))).IsTrue();
    }

    [Test]
    public async Task CurrentArrow_RejectsAnotherFixOrNonFiniteInputs()
    {
        var boat = new GeoPosition(50.9, -1.4);
        var arrow = new CurrentArrow();
        await Assert.That(() => arrow.Update(boat, new FrameCurrentArrow(50.8, -1.4, 2.0, 1))).ThrowsExactly<ArgumentException>();
        await Assert.That(() => arrow.Update(boat, new FrameCurrentArrow(50.9, -1.4, double.NaN, 1))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => arrow.Update(boat, new FrameCurrentArrow(50.9, -1.4, 2.0, double.NaN))).Throws<ArgumentOutOfRangeException>();
    }
}

using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ChartOrientation"/>: the persisted modes, the true up-angle
/// with north up when it is missing, the 1° gate on frame angles, a mode
/// switch that lands at once, and the short-way helpers.
/// </summary>
public class ChartOrientationTests
{
    private static double Rad(double deg) => deg * Math.PI / 180;

    [Test]
    [Arguments("north", OrientationMode.North)]
    [Arguments("course", OrientationMode.Course)]
    [Arguments("head", OrientationMode.Head)]
    [Arguments("waypoint", OrientationMode.Waypoint)]
    [Arguments("Head", OrientationMode.North)]
    [Arguments("", OrientationMode.North)]
    [Arguments(null, OrientationMode.North)]
    public async Task Parse_Reads_The_Persisted_Modes_And_Anything_Else_As_North(string? mode, OrientationMode expected)
    {
        await Assert.That(ChartOrientation.Parse(mode)).IsEqualTo(expected);
    }

    // The names are what browsers hold in their storage.
    [Test]
    [Arguments(OrientationMode.North, "north")]
    [Arguments(OrientationMode.Course, "course")]
    [Arguments(OrientationMode.Head, "head")]
    [Arguments(OrientationMode.Waypoint, "waypoint")]
    public async Task A_Mode_Is_Persisted_By_Its_Name(OrientationMode mode, string name)
    {
        await Assert.That(ChartOrientation.Persisted(mode)).IsEqualTo(name);
    }

    [Test]
    public async Task Up_Bearing_Is_The_Modes_True_Angle_Or_North_Without_One()
    {
        var both = new UpAngles(Rad(100), Rad(250), Rad(30));

        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Waypoint, both)).IsEqualTo(30.0).Within(1e-9);
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Waypoint, new UpAngles(Rad(100), Rad(250)))).IsEqualTo(0.0);
        await Assert.That(ChartOrientation.Turns(OrientationMode.Waypoint, both)).IsTrue();
        await Assert.That(ChartOrientation.Turns(OrientationMode.Waypoint, new UpAngles(Rad(100), Rad(250)))).IsFalse();
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.North, both)).IsEqualTo(0.0);
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Head, both)).IsEqualTo(100.0).Within(1e-9);
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Course, both)).IsEqualTo(250.0).Within(1e-9);
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Head, new UpAngles(null, Rad(250)))).IsEqualTo(0.0);
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Course, new UpAngles(Rad(100), null))).IsEqualTo(0.0);
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Head, new UpAngles(double.NaN, null))).IsEqualTo(0.0);
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Head, new UpAngles(Rad(-10), null))).IsEqualTo(350.0).Within(1e-9);
        await Assert.That(ChartOrientation.UpBearingDeg(OrientationMode.Head, new UpAngles(Rad(725), null))).IsEqualTo(5.0).Within(1e-9);
    }

    [Test]
    public async Task A_Frame_Angle_Turns_The_Chart_From_One_Degree_On()
    {
        var o = new ChartOrientation();
        o.SetMode(OrientationMode.Head);

        await Assert.That(o.Update(new UpAngles(Rad(100), null), out double b)).IsTrue();
        await Assert.That(b).IsEqualTo(100.0).Within(1e-9);
        await Assert.That(o.Update(new UpAngles(Rad(100.9), null), out _)).IsFalse();
        await Assert.That(o.Update(new UpAngles(Rad(99.2), null), out _)).IsFalse();
        await Assert.That(o.Update(new UpAngles(Rad(101.0), null), out b)).IsTrue();
        await Assert.That(b).IsEqualTo(101.0).Within(1e-9);
        // Across north the gate measures the short way.
        o.Update(new UpAngles(Rad(359.5), null), out _);
        await Assert.That(o.Update(new UpAngles(Rad(0.2), null), out _)).IsFalse();
        // The heading goes: north up at once.
        o.Update(new UpAngles(Rad(120), null), out _);
        await Assert.That(o.Update(new UpAngles(null, null), out b)).IsTrue();
        await Assert.That(b).IsEqualTo(0.0);
    }

    [Test]
    public async Task A_Mode_Switch_Lands_At_Once_However_Small_The_Change()
    {
        var o = new ChartOrientation();
        var angles = new UpAngles(Rad(0.4), Rad(0.6));
        o.SetMode(OrientationMode.Head);
        o.Update(angles, out _);

        o.SetMode(OrientationMode.Course);

        await Assert.That(o.Mode).IsEqualTo(OrientationMode.Course);
        await Assert.That(o.Update(angles, out double b)).IsTrue();
        await Assert.That(b).IsEqualTo(0.6).Within(1e-9);
    }

    [Test]
    public async Task Unwrap_Takes_The_Short_Way_And_Keeps_Accumulating()
    {
        await Assert.That(ChartOrientation.Unwrap(359, 1)).IsEqualTo(361.0);
        await Assert.That(ChartOrientation.Unwrap(1, 359)).IsEqualTo(-1.0);
        double r = 0;
        foreach (double cog in new double[] { 90, 180, 270, 0, 90 }) r = ChartOrientation.Unwrap(r, cog);
        await Assert.That(r).IsEqualTo(450.0);
        await Assert.That(ChartOrientation.Unwrap(361, 0)).IsEqualTo(360.0);
        await Assert.That(ChartOrientation.Unwrap(-359, 0)).IsEqualTo(-360.0);
        await Assert.That(ChartOrientation.Unwrap(42, 42)).IsEqualTo(42.0);
        await Assert.That(ChartOrientation.Unwrap(402, 42)).IsEqualTo(402.0);
    }
}

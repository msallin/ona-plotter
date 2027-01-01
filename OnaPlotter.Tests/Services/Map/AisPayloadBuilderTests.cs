using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>Pins single fields of what the chart gets of one target.</summary>
public class AisPayloadBuilderTests
{
    private const string Context = "vessels.urn:mrn:imo:mmsi:211234567";
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    /// <summary>A target 0.3 nm north of own ship, heading south.</summary>
    private static AisVessel Target(string context = Context) => TestAis.Vessel(context).With(v =>
    {
        v.Latitude = 47.0 + 555.6 / 111_320.0;
        v.Longitude = 8.0;
        v.CourseOverGround = Math.PI;
        v.SpeedOverGround = 5.0;
        v.LastAisSeen = Now;
        v.PositionUpdatedUtc = Now;
    });

    /// <summary>Own ship at 47N 8E heading north at 5 m/s.</summary>
    private static NavigationData Own()
    {
        var own = new NavigationData(TestClock.New());
        own.ApplyPosition(47.0, 8.0);
        own.Apply("navigation.courseOverGroundTrue", 0.0);
        own.Apply("navigation.speedOverGround", 5.0);
        return own;
    }

    private static AisVesselPayload Build(AisVessel v, NavigationData? own = null, FakeSettings? settings = null)
    {
        own ??= Own();
        settings ??= new FakeSettings();
        var rated = TestTargetThreats.Create().Begin(own, settings, Now);
        return AisPayloadBuilder.Build(v, v.Latitude!.Value, v.Longitude!.Value, rated.Judge(v),
            AisPayloadBuilder.Tick.Of(own, rated.Own, settings, UnitSystem.NauticalMetric, Now));
    }

    private static AisVesselStatic Identity(AisVessel v) =>
        AisPayloadBuilder.BuildStatic(v, AisPayloadBuilder.KeyOf(v, Unit.Meters));

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:970123456", AisLabel.Always)]   // SART
    [Arguments("vessels.urn:mrn:imo:mmsi:972123456", AisLabel.Always)]   // AIS-MOB
    [Arguments("vessels.urn:mrn:imo:mmsi:974123456", AisLabel.Always)]   // EPIRB
    [Arguments(Context, AisLabel.Declutter)]
    public async Task ABeaconIsAlwaysLabelled_AnotherTargetGivesWay(string context, AisLabel expected)
    {
        var v = Target(context);
        v.Mmsi = context[^9..];

        await Assert.That(Build(v).Label).IsEqualTo(expected);
    }

    [Test]
    [Arguments(5, 5, false, 1.0, AisLabel.Declutter)]
    [Arguments(120, 5, false, 0.8, AisLabel.Declutter)]
    [Arguments(120, 1, false, 0.25, AisLabel.Hidden)]
    [Arguments(120, 1, true, 1.0, AisLabel.Declutter)]    // a friend stays
    public async Task ASilentTarget_FadesAndLosesItsLabel(
        int secondsSilent, double inactiveMinutes, bool buddy, double opacity, AisLabel label)
    {
        var v = Target();
        v.Name = "ALPHA";
        v.IsBuddy = buddy;
        v.LastAisSeen = Now.AddSeconds(-secondsSilent);

        var payload = Build(v, settings: new FakeSettings { AisInactiveMinutes = inactiveMinutes });

        await Assert.That((payload.Opacity, payload.Label)).IsEqualTo((opacity, label));
    }

    [Test]
    public async Task LastSeen_IsInWholeSeconds_OrNoneWithoutAKnownAge()
    {
        var v = Target();
        v.LastAisSeen = Now.AddMilliseconds(-100);
        await Assert.That(Build(v).LastAisSeen).IsEqualTo(Now.AddSeconds(-1));

        v.LastAisSeen = DateTime.MinValue;
        await Assert.That(Build(v).LastAisSeen).IsNull();
    }

    [Test]
    public async Task AFriend_IsStarredAndInItsOwnTone()
    {
        var v = Target();
        v.Name = "Friend";
        v.IsBuddy = true;

        var payload = Build(v);

        await Assert.That((Identity(v).DisplayName, Identity(v).Title)).IsEqualTo(("★ Friend", "★ Friend"));
        await Assert.That((payload.MarkerTone, payload.VectorTone)).IsEqualTo((AisTone.Buddy, AisTone.Buddy));
    }

    [Test]
    public async Task TheHull_IsInTheSubtitle_OnlyWhenReported()
    {
        var v = Target();
        v.Mmsi = "211234567";
        await Assert.That(Identity(v).Subtitle).IsEqualTo("MMSI 211234567");

        v.LengthOverallMeters = 32.5;
        v.BeamMeters = 6.2;
        await Assert.That(Identity(v).Subtitle).IsEqualTo("MMSI 211234567 · 32.5 × 6.2 m");
    }

    [Test]
    [Arguments(true, "170°M", "350°M")]    // 10 deg east
    [Arguments(false, "180°T", "000°T")]
    public async Task Directions_ReadInTheHelmsReference_TrueWithoutAVariation(bool variation, string cog, string bearing)
    {
        var own = Own();
        own.PreferMagneticCourse = true;
        if (variation) own.Apply("navigation.magneticVariation", 10 * Math.PI / 180);

        var payload = Build(Target(), own);

        await Assert.That((payload.CogText, payload.BearingText, payload.HeadingText)).IsEqualTo((cog, bearing, "--°"));
    }

    [Test]
    public async Task APointOrAngleThatIsNoNumber_IsLeftOut()
    {
        // A finite but absurd speed projects the COG vector to no point.
        var fast = Target();
        fast.SpeedOverGround = 1e308;
        var payload = Build(fast);
        await Assert.That(payload.RotationRad).IsEqualTo(Math.PI);
        await Assert.That((payload.VectorEndLat, payload.VectorEndLon)).IsEqualTo((null, null));
        await Assert.That((payload.CpaPointLat, payload.OwnCpaPointLat)).IsEqualTo((null, null));

        var still = Target();
        (still.CourseOverGround, still.SpeedOverGround, still.Heading) = (null, null, double.NaN);
        await Assert.That(Build(still).RotationRad).IsNull();
    }

    [Test]
    public async Task TheCpaPoints_AreWhereBothBoatsAreThen_AStoppedOneWhereItIs()
    {
        // Head-on at 5 m/s each: they meet half way.
        var meeting = Build(Target());
        await Assert.That(meeting.CpaPointLat!.Value).IsEqualTo(47.0 + 277.8 / 111_320.0).Within(1e-5);
        await Assert.That(meeting.OwnCpaPointLat!.Value).IsEqualTo(meeting.CpaPointLat.Value).Within(1e-5);

        var stopped = Target();
        (stopped.CourseOverGround, stopped.SpeedOverGround) = (null, 0.1);
        var payload = Build(stopped);
        await Assert.That(payload.CpaPointLat!.Value).IsEqualTo(stopped.Latitude!.Value).Within(1e-9);
        await Assert.That(payload.OwnCpaPointLat!.Value).IsEqualTo(stopped.Latitude.Value).Within(1e-5);
    }

    [Test]
    public async Task OnlyAnAisTarget_CarriesItsShipTypeGlyph()
    {
        var v = Target();
        v.ShipType = "Sailing";
        await Assert.That(Identity(v).GlyphCategory).IsEqualTo(ShipCategory.Sail);

        v.Source = TargetSource.Radar;
        await Assert.That(Identity(v).GlyphCategory).IsEqualTo(ShipCategory.None);
    }

    [Test]
    public async Task TheBearing_IsToTheTarget()
    {
        var v = Target();
        (v.Latitude, v.Longitude) = (47.0, 8.01);

        await Assert.That(Build(v).BearingText).IsEqualTo("090°T");
    }

    [Test]
    public async Task ABoatAtTheStationarySpeed_MovesOnToTheClosestApproach()
    {
        var target = Target();
        target.SpeedOverGround = Cpa.StationaryMs;
        await Assert.That(Build(target).CpaPointLat!.Value).IsLessThan(target.Latitude!.Value);

        var own = Own();
        own.Apply("navigation.speedOverGround", Cpa.StationaryMs);
        await Assert.That(Build(Target(), own).OwnCpaPointLat!.Value).IsGreaterThan(47.0);
    }
}

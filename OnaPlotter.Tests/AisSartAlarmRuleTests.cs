using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class AisSartAlarmRuleTests
{
    // --- AisSart classifier --------------------------------------------

    [Test]
    [Arguments("970123456", BeaconKind.Sart, "SART")]
    [Arguments("972987654", BeaconKind.Mob, "AIS-MOB")]
    [Arguments("974111222", BeaconKind.Epirb, "EPIRB")]
    public async Task Category_DistressRanges(string mmsi, BeaconKind expected, string name)
    {
        await Assert.That(AisSart.Category(mmsi)).IsEqualTo(expected);
        await Assert.That(AisSart.BeaconText(expected)).IsEqualTo(name);
    }

    [Test]
    [Arguments("211234567")]     // German flag (21x) - normal vessel
    [Arguments("123456789")]     // no known prefix
    [Arguments("971234567")]     // 971 is reserved but not one of the three we watch
    [Arguments("979999999")]     // 979 ditto
    [Arguments("")]              // empty
    [Arguments("97012345")]      // only 8 digits
    [Arguments("9701234567")]    // 10 digits
    public async Task Category_NonDistress_ReturnsNone(string mmsi)
        => await Assert.That(AisSart.Category(mmsi)).IsEqualTo(BeaconKind.None);

    [Test]
    public async Task Category_Null_ReturnsNone()
        => await Assert.That(AisSart.Category(null)).IsEqualTo(BeaconKind.None);

    [Test]
    public async Task BeaconText_OfNoBeacon_Throws()
        => await Assert.That(() => AisSart.BeaconText(BeaconKind.None)).Throws<ArgumentOutOfRangeException>();

    [Test]
    public async Task CategoryFromAny_UsesContextWhenMmsiMissing()
    {
        // When the MMSI delta hasn't landed yet, fall back to extracting
        // from the context string. This matters because position often
        // arrives before the MMSI, so we want SART detection to kick in
        // on the first position fix, not on the second delta.
        var cat = AisSart.CategoryFromAny(null, "vessels.urn:mrn:imo:mmsi:972111222");
        await Assert.That(cat).IsEqualTo(BeaconKind.Mob);
    }

    [Test]
    [Arguments("970123456", "vessels.urn:mrn:imo:mmsi:970123456", true)]   // SART
    [Arguments("972987654", "vessels.urn:mrn:imo:mmsi:972987654", true)]   // AIS-MOB
    [Arguments("974111222", "vessels.urn:mrn:imo:mmsi:974111222", true)]   // EPIRB
    [Arguments(null, "vessels.urn:mrn:imo:mmsi:972111222", true)]          // MMSI not landed yet
    [Arguments("211234567", "vessels.urn:mrn:imo:mmsi:211234567", false)]
    [Arguments("971234567", "vessels.urn:mrn:imo:mmsi:971234567", false)]
    [Arguments(null, "vessels.urn:mrn:imo:mmsi:211234567", false)]
    [Arguments(null, "vessels.radar.target.12", false)]
    public async Task IsDistressBeacon_MatchesCategory(string? mmsi, string context, bool expected)
        => await Assert.That(AisSart.IsDistressBeacon(mmsi, context)).IsEqualTo(expected);

    [Test]
    [Arguments("sar.urn:mrn:imo:mmsi:970123456", "vessels.urn:mrn:imo:mmsi:970123456")]
    [Arguments("sar.urn:mrn:imo:mmsi:979123456", "vessels.urn:mrn:imo:mmsi:979123456")]
    [Arguments("sar.urn:mrn:imo:mmsi:111232001", null)]
    [Arguments("sar.urn:mrn:imo:mmsi:97012345", null)]      // 8 digits
    [Arguments("sar.urn:mrn:imo:mmsi:9701234567", null)]    // 10 digits
    [Arguments("sar.urn:mrn:imo:mmsi:", null)]
    [Arguments("sar.helicopter", null)]
    [Arguments("sar.", null)]
    [Arguments("vessels.urn:mrn:imo:mmsi:970123456", "vessels.urn:mrn:imo:mmsi:970123456")]
    [Arguments("vessels.sar.1", "vessels.sar.1")]
    [Arguments("aircraft.urn:mrn:imo:mmsi:111232001", null)]
    public async Task TrackedContext_FoldsBeaconsIntoTheVessels_AndDropsTheRest(string context, string? expected)
        => await Assert.That(AisSart.TrackedContext(context)).IsEqualTo(expected);

    // --- Alarm rule ----------------------------------------------------

    private static AisVessel MakeVessel(string context, string? mmsi, double? lat = null, double? lon = null)
    {
        var v = TestAis.Vessel(context);
        v.Mmsi = mmsi;
        if (lat is not null) v.Latitude = lat;
        if (lon is not null) v.Longitude = lon;
        return v;
    }

    private static AlarmEvaluationContext Ctx(IReadOnlyCollection<AisVessel> vessels,
        double? ownLat = null, double? ownLon = null)
    {
        var nav = new NavigationData(TestClock.New());
        if (ownLat is not null && ownLon is not null) nav.ApplyPosition(ownLat.Value, ownLon.Value);
        return new AlarmEvaluationContext(nav, vessels, new FakeSettings(), TestClock.FixedUtcNow, _ => false);
    }

    [Test]
    public async Task NoVessels_NoAlarm()
    {
        var rule = new AisSartAlarmRule();
        await Assert.That(rule.Only(Ctx([]))).IsNull();
    }

    [Test]
    public async Task OnlyRegularVessels_NoAlarm()
    {
        var rule = new AisSartAlarmRule();
        var vessels = new[]
        {
            MakeVessel("vessels.urn:mrn:imo:mmsi:211234567", "211234567", 47.5, 8.5),
            MakeVessel("vessels.urn:mrn:imo:mmsi:538123456", "538123456", 47.6, 8.6),
        };
        await Assert.That(rule.Only(Ctx(vessels))).IsNull();
    }

    [Test]
    public async Task SartPresent_FiresDangerAlarm()
    {
        var rule = new AisSartAlarmRule();
        var vessels = new[]
        {
            MakeVessel("vessels.urn:mrn:imo:mmsi:970111222", "970111222", 47.401, 8.501),
        };

        var alarm = rule.Only(Ctx(vessels, ownLat: 47.4, ownLon: 8.5));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Title).IsEqualTo("SART");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Danger);
        // Life-safety: the Snoozeable flag must be false so the UI
        // hides the snooze button and the manager refuses snooze calls.
        await Assert.That(alarm.Snoozeable).IsFalse();
    }

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:972555555", "972555555", "AIS-MOB")]
    [Arguments("vessels.urn:mrn:imo:mmsi:974777777", "974777777", "EPIRB")]
    public async Task DistressMmsi_FiresWithItsOwnTitle(string context, string mmsi, string title)
    {
        var rule = new AisSartAlarmRule();
        var alarm = rule.Only(Ctx([MakeVessel(context, mmsi, 47.5, 8.5)]));
        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Title).IsEqualTo(title);
    }

    [Test]
    public async Task TwoBeacons_EachHasItsOwnAlarm()
    {
        // A crew member's MOB beacon must not go under because a SART is
        // nearer.
        var rule = new AisSartAlarmRule();
        var vessels = new[]
        {
            MakeVessel("vessels.urn:mrn:imo:mmsi:970000001", "970000001", 47.41, 8.5),
            MakeVessel("vessels.urn:mrn:imo:mmsi:211234567", "211234567", 47.42, 8.5),
            MakeVessel("vessels.urn:mrn:imo:mmsi:972000002", "972000002", 47.5, 8.5),
        };

        var alarms = rule.CheckMany(Ctx(vessels, ownLat: 47.4, ownLon: 8.5));

        await Assert.That(alarms.Select(a => $"{a.Title} {a.TargetKey}: {a.Message}")).IsEquivalentTo(
        [
            "SART vessels.urn:mrn:imo:mmsi:970000001: MMSI 970000001 0.60nm",
            "AIS-MOB vessels.urn:mrn:imo:mmsi:972000002: MMSI 972000002 6.00nm",
        ]);
    }

    [Test]
    public async Task WithTheOwnFixLost_TheDistanceIsLeftOut()
    {
        // The last fix is where the boat was. The beacon itself has a position.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(47.4, 8.5);
        clock.Advance(InstrumentFreshness.PositionStaleAfter);
        nav.RefreshFreshness();
        var beacon = MakeVessel("vessels.urn:mrn:imo:mmsi:970333444", "970333444", 47.41, 8.5);
        var ctx = new AlarmEvaluationContext(nav, [beacon], new FakeSettings(), TestClock.FixedUtcNow, _ => false);

        await Assert.That(new AisSartAlarmRule().Only(ctx)!.Message).IsEqualTo("MMSI 970333444");
    }

    /// <summary>Position often arrives before the MMSI, and after the
    /// context alone.</summary>
    [Test]
    [Arguments(null)]
    [Arguments(47.5)]
    public async Task ABeaconWithoutNameOrPosition_IsCalledABeacon(double? latitude)
    {
        var beacon = MakeVessel("vessels.urn:mrn:imo:mmsi:970333444", mmsi: null, lat: latitude);

        var alarm = new AisSartAlarmRule().Only(Ctx([beacon], ownLat: 47.4, ownLon: 8.5))!;

        await Assert.That(alarm.Message).IsEqualTo("beacon, no position yet");
        await Assert.That(alarm.TargetLabel).IsEqualTo("beacon");
    }

    [Test]
    public async Task MmsiMissing_FallsBackToContextParse()
    {
        // Even if the MMSI delta hasn't arrived yet, the context
        // already contains the MMSI. The rule should still fire.
        var rule = new AisSartAlarmRule();
        var v = MakeVessel("vessels.urn:mrn:imo:mmsi:970333444", mmsi: null, lat: 47.41, lon: 8.5);
        var alarm = rule.Only(Ctx([v], ownLat: 47.4, ownLon: 8.5));
        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Title).IsEqualTo("SART");
    }
}

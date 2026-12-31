using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

public class NotificationTextTests
{
    [Test]
    // The path form, as CpaAlarmRule.PublishPathFor writes it.
    [Arguments("collision urn_mrn_imo_mmsi_338546948", "collision MMSI 338546948")]
    [Arguments("Collision risk for urn:mrn:imo:mmsi:211234567 within 0.3 nm", "Collision risk for MMSI 211234567 within 0.3 nm")]
    [Arguments("collision urn_mrn_imo_mmsi_111 and urn_mrn_imo_mmsi_222", "collision MMSI 111 and MMSI 222")]
    [Arguments("urn:mrn:signalk:uuid:c0d79334 near URN:MRN:IMO:MMSI:211234567", "urn:mrn:signalk:uuid:c0d79334 near MMSI 211234567")]
    // No number to name it by.
    [Arguments("lost urn:mrn:imo:mmsi: at 12:00", "lost urn:mrn:imo:mmsi: at 12:00")]
    [Arguments("MMSI 211234567 is_close", "MMSI 211234567 is_close")]
    [Arguments("below transducer 1.8 m", "below transducer 1.8 m")]
    public async Task SanitiseUrnMmsi_NamesTheVesselByItsMmsi(string message, string shown)
    {
        await Assert.That(NotificationText.SanitiseUrnMmsi(message)).IsEqualTo(shown);
    }

    [Test]
    [Arguments("notifications.environment.depth.belowTransducer", "DEPTH", "below transducer")]
    [Arguments("notifications.navigation.anchor.position", "ANCHOR", "position")]
    [Arguments("notifications.navigation.anchor", "ANCHOR", "anchor")]
    [Arguments("notifications.environment.wind.shift", "WIND", "shift")]
    [Arguments("notifications.mob", "MOB", "Man overboard")]
    [Arguments("notifications.mob.beacon", "MOB", "Man overboard")]
    [Arguments("notifications.mob|70a8be31-0be7-4879-acbf-ad0c3e293b6d", "MOB", "Man overboard")]
    [Arguments("notifications.security.collision.proximity", "COLLISION", "collision proximity")]
    [Arguments("notifications.environment.fire.engineRoom", "FIRE", "engine room")]
    [Arguments("notifications.environment.weather.gale", "WEATHER", "gale")]
    [Arguments("notifications.buddy.nearby", "BUDDY", "nearby")]
    // The course provider names the arrival either way.
    [Arguments("notifications.navigation.course.arrivalCircleEntered", "APPROACH", "arrival circle entered")]
    [Arguments("notifications.navigation.arrivalCircleEntered", "APPROACH", "arrival circle entered")]
    [Arguments("notifications.navigation.course.nextPoint", "APPROACH", "next point")]
    [Arguments("notifications.navigation.perpendicularPassed", "APPROACH", "perpendicular passed")]
    [Arguments("notifications.navigation.routeComplete", "APPROACH", "route complete")]
    [Arguments("notifications.nmea.alarm.navigational.20.8196", "NAVIGATIONAL", "alarm navigational 20 8196")]
    [Arguments("notifications.nmea.warning.technical.20.8196", "TECHNICAL", "warning technical 20 8196")]
    // Without a category, or one that is not known.
    [Arguments("notifications.nmea.alarm..20.8196", "NMEA 2000", "alarm  20 8196")]
    [Arguments("notifications.nmea.alarm.7.20.8196", "NMEA 2000", "alarm 7 20 8196")]
    [Arguments("notifications.nmea.alarm", "NMEA 2000", "alarm")]
    // An unknown path: its last segment, and all of it in words.
    [Arguments("notifications.plugin.somePluginAlert.detail", "DETAIL", "plugin some plugin alert detail")]
    [Arguments("notifications.heartbeat", "HEARTBEAT", "heartbeat")]
    [Arguments("foo.bar", "BAR", "foo bar")]
    [Arguments("notifications..gale", "GALE", " gale")]
    [Arguments("notifications.environment.wind.Shift", "WIND", "Shift")]
    // An acronym in a camel case name keeps its capitals.
    [Arguments("notifications.environment.fire.engineMMSI", "FIRE", "engine MMSI")]
    [Arguments("notifications.environment.fire.zoneA", "FIRE", "zone a")]
    [Arguments("notifications.", "", "")]
    public async Task DeriveTitleAndDefault_NamesThePath(string path, string title, string message)
    {
        await Assert.That(NotificationText.DeriveTitleAndDefault(path)).IsEqualTo((title, message));
    }
}

using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>Pins the plugin's path format and the mapping between its target
/// ids and this plotter's target keys.</summary>
public class CollisionAlertPathsTests
{
    [Test]
    [Arguments("notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567", true)]
    [Arguments("notifications.navigation.closestApproach.radar:r1", true)]
    [Arguments("notifications.navigation.closestApproach", false)]
    [Arguments("notifications.security.collision.x", false)]
    public async Task Owns_OnlyThePluginsPerTargetPaths(string path, bool owns)
    {
        await Assert.That(CollisionAlertPaths.Owns(path)).IsEqualTo(owns);
    }

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:1", "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:1")]
    [Arguments("radar.nav1034A.17", "notifications.navigation.closestApproach.radar:nav1034A-17")]
    [Arguments("radar.nav-1.3", "notifications.navigation.closestApproach.radar:nav-1-3")]
    [Arguments("radar.192.168.1.42.17", null)]
    [Arguments("radar.r1.T001", null)]
    [Arguments("radar.r1", null)]
    [Arguments("radar.r1.", null)]
    [Arguments("atons.x", null)]
    public async Task PathFor_Maps(string context, string? expected)
    {
        await Assert.That(CollisionAlertPaths.PathFor(context)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("urn:mrn:imo:mmsi:211234567", "vessels.urn:mrn:imo:mmsi:211234567")]
    [Arguments("mmsi:211234567", "vessels.mmsi:211234567")]
    [Arguments("radar:nav1034A-17", "targets.radar:nav1034A-17")]
    [Arguments("camera:c1", "targets.camera:c1")]
    [Arguments("plainkey", "vessels.plainkey")]
    [Arguments("radar:nav:1", "targets.radar:nav:1")]
    public async Task TargetRefFromPath_OnlySensorTypesGoToTargets(string id, string expected)
    {
        await Assert.That(CollisionAlertPaths.TargetRefFromPath(CollisionAlertPaths.Prefix + id))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:1", "vessels.urn:mrn:imo:mmsi:1")]
    [Arguments("targets.radar:nav1034A-17", "radar.nav1034A.17")]
    [Arguments("targets.radar:r1", "targets.radar:r1")]
    [Arguments("targets.radar:r1-T7", "targets.radar:r1-T7")]
    [Arguments("targets.radar:192.168.1.42-3", "targets.radar:192.168.1.42-3")]
    [Arguments("targets.camera:c1", "targets.camera:c1")]
    [Arguments("targets.radar:-3", "targets.radar:-3")]
    [Arguments("targets.radar:.a-3", "targets.radar:.a-3")]
    public async Task LocalTargetKey_Maps(string targetRef, string expected)
    {
        await Assert.That(CollisionAlertPaths.LocalTargetKey(targetRef)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:211234567")]
    [Arguments("radar.nav1034A.17")]
    public async Task PathFor_LeadsBackToTheSameTargetKey(string context)
    {
        var path = CollisionAlertPaths.PathFor(context)!;

        var key = CollisionAlertPaths.LocalTargetKey(CollisionAlertPaths.TargetRefFromPath(path));

        await Assert.That(key).IsEqualTo(context);
    }

    [Test]
    public async Task A_Radar_Context_Without_A_Radar_Id_Names_No_Target()
    {
        await Assert.That(RadarTargetIds.FromRadarContext("radar..5")).IsNull();
    }
}

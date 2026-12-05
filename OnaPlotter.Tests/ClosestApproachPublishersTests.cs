using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="ClosestApproachPublishers"/>: which <c>$source</c> and
/// payload speak for the Collision Alerts plugin, and the store key other
/// publishers of its paths get.
/// </summary>
public class ClosestApproachPublishersTests
{
    private const string Path = "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567";

    [Test]
    [Arguments("collision-alerts", true)]
    [Arguments("derived-data", false)]
    [Arguments("Collision-Alerts", false)]
    [Arguments("collision-alerts ", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task IsCollisionAlerts_ExactPluginIdOnly(string? source, bool expected)
        => await Assert.That(ClosestApproachPublishers.IsCollisionAlerts(source)).IsEqualTo(expected);

    [Test]
    // The plugin's own $source (no notification management): always.
    [Arguments("collision-alerts", false, false, true)]
    [Arguments("collision-alerts", true, true, true)]
    // Through the Notifications API: only with the plugin's payload.
    [Arguments("notificationsApi", true, false, true)]
    [Arguments("notificationsApi", false, true, true)]
    [Arguments("notificationsApi", false, false, false)]
    // Anyone else, whatever the payload.
    [Arguments("derived-data", true, true, false)]
    [Arguments(null, true, true, false)]
    [Arguments("", true, true, false)]
    public async Task IsCollisionAlertsNotification(string? source, bool data, bool idMatches, bool expected)
        => await Assert.That(ClosestApproachPublishers.IsCollisionAlertsNotification(source, data, idMatches))
            .IsEqualTo(expected);

    [Test]
    [Arguments("derived-data", "notifications.navigation.closestApproach|derived-data|urn:mrn:imo:mmsi:211234567")]
    [Arguments(null, "notifications.navigation.closestApproach||urn:mrn:imo:mmsi:211234567")]
    [Arguments("can0.II", "notifications.navigation.closestApproach|can0.II|urn:mrn:imo:mmsi:211234567")]
    public async Task OtherPublisherKey_RoundTripsToThePath(string? source, string key)
    {
        await Assert.That(ClosestApproachPublishers.OtherPublisherKey(Path, source)).IsEqualTo(key);
        await Assert.That(ClosestApproachPublishers.IsOtherPublisherKey(key)).IsTrue();
        await Assert.That(ClosestApproachPublishers.PathOfOtherPublisherKey(key)).IsEqualTo(Path);
    }

    [Test]
    public async Task OtherPublisherKey_NeverOnThePluginsPrefix()
    {
        // Everything keyed on the plugin's prefix (coverage, its alarm
        // rule, the chart) must not see another publisher's entry.
        string key = ClosestApproachPublishers.OtherPublisherKey(Path, "derived-data");
        await Assert.That(key.StartsWith(CollisionAlertData.NotificationPathPrefix, StringComparison.Ordinal)).IsFalse();
        await Assert.That(ClosestApproachPublishers.IsOtherPublisherKey(Path)).IsFalse();
    }

    [Test]
    [Arguments("derived-data", "SK Derived Data")]
    [Arguments("my-plugin", "my-plugin")]
    [Arguments("", "Another server plugin")]
    [Arguments(null, "Another server plugin")]
    public async Task DisplayName(string? source, string expected)
        => await Assert.That(ClosestApproachPublishers.DisplayName(source)).IsEqualTo(expected);
}

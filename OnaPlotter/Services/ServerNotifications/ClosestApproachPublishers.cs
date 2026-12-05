namespace OnaPlotter.Services.ServerNotifications;

/// <summary>
/// Tells the Signal K Collision Alerts plugin's closest-approach data apart
/// from other publishers of the same paths. SK Derived Data's CPA
/// calculation publishes <c>navigation.closestApproach</c> on every vessel
/// and <c>notifications.navigation.closestApproach.&lt;vessel&gt;</c>
/// alarms too, with its own thresholds; only the plugin's data may stand in
/// for this plotter's CPA alarm. Fail-open: anything not positively the
/// plugin's is someone else's.
/// <para>Signal K stamps every update with <c>$source</c>; a plugin's
/// <c>app.handleMessage(pluginId, ...)</c> sets it to the plugin id. As
/// seen on signalk-server 2.31.0 and 2.38.0 with Collision Alerts 0.10.1
/// and Derived Data 1.48.0:</para>
/// <code>
/// navigation.closestApproach (target)       collision-alerts | derived-data
/// navigation.collisionAlerts.paused         collision-alerts
/// notifications...closestApproach.&lt;id&gt;
///   plugin, notification management on      notificationsApi (raise, update, ack, clear; data.targetRef always present)
///   plugin, notification management off     collision-alerts
///   Derived Data (either)                   derived-data (no data block)
/// </code>
/// </summary>
public static class ClosestApproachPublishers
{
    /// <summary><c>$source</c> of everything the plugin publishes itself
    /// (its plugin id).</summary>
    public const string CollisionAlertsSource = "collision-alerts";

    /// <summary><c>$source</c> signalk-server stamps on notifications raised
    /// through its Notifications API (any plugin may use it).</summary>
    public const string NotificationsApiSource = "notificationsApi";

    /// <summary>SK Derived Data's plugin id, for naming it to the helm.</summary>
    public const string DerivedDataSource = "derived-data";

    /// <summary>Store key prefix of closestApproach notifications from any
    /// publisher but the plugin. They share the plugin's path, so they get
    /// a key of their own: they must not overwrite the plugin's entry, and
    /// nothing keyed on <see cref="CollisionAlertData.NotificationPathPrefix"/>
    /// (coverage, the plugin's alarm rule, the chart) may see them.</summary>
    public const string OtherPublisherKeyPrefix = "notifications.navigation.closestApproach|";

    /// <summary>True when <paramref name="source"/> is the plugin's own
    /// <c>$source</c>. Missing or anything else is not.</summary>
    public static bool IsCollisionAlerts(string? source)
        => string.Equals(source, CollisionAlertsSource, StringComparison.Ordinal);

    /// <summary>
    /// Whether a notification on the plugin's path prefix is the plugin's.
    /// Its own <c>$source</c> always is (servers without notification
    /// management). Through the Notifications API the source names the
    /// server, not the plugin, so the payload has to: the plugin's carries
    /// a <c>data.targetRef</c> block (<paramref name="hasPluginData"/>), or
    /// keeps the server id of the entry already held as the plugin's
    /// (<paramref name="matchesPluginEntryId"/>). Anything else, a missing
    /// <c>$source</c> included, is another publisher's.
    /// </summary>
    public static bool IsCollisionAlertsNotification(string? source, bool hasPluginData, bool matchesPluginEntryId)
    {
        if (IsCollisionAlerts(source)) return true;
        return string.Equals(source, NotificationsApiSource, StringComparison.Ordinal)
               && (hasPluginData || matchesPluginEntryId);
    }

    /// <summary>
    /// Store key of another publisher's notification at
    /// <paramref name="path"/>, one per publisher and target:
    /// <code>
    /// ("notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567", "derived-data")
    ///   -> "notifications.navigation.closestApproach|derived-data|urn:mrn:imo:mmsi:211234567"
    /// (same path, null) -> "notifications.navigation.closestApproach||urn:mrn:imo:mmsi:211234567"
    /// </code>
    /// </summary>
    public static string OtherPublisherKey(string path, string? source)
        => string.Concat(OtherPublisherKeyPrefix, source ?? "", "|",
            path.AsSpan(CollisionAlertData.NotificationPathPrefix.Length));

    /// <summary>True for a key from <see cref="OtherPublisherKey"/>.</summary>
    public static bool IsOtherPublisherKey(string key)
        => key.StartsWith(OtherPublisherKeyPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The Signal K path behind an <see cref="OtherPublisherKey"/>: the
    /// target id follows the last <c>|</c> (target ids carry none).
    /// <code>
    /// "notifications.navigation.closestApproach|derived-data|urn:mrn:imo:mmsi:211234567"
    ///   -> "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567"
    /// </code>
    /// </summary>
    public static string PathOfOtherPublisherKey(string key)
        => string.Concat(CollisionAlertData.NotificationPathPrefix, key.AsSpan(key.LastIndexOf('|') + 1));

    /// <summary>How the helm knows a publisher: SK Derived Data by its App
    /// Store name, anything else by its <c>$source</c>.</summary>
    public static string DisplayName(string? source) => source switch
    {
        DerivedDataSource => "SK Derived Data",
        null or "" => "Another server plugin",
        _ => source,
    };
}

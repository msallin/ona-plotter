using OnaPlotter.Models;

namespace OnaPlotter.Services.ServerNotifications;

/// <summary>
/// One server-side SignalK notification. SignalK plugins (anchor watch,
/// depth, MOB, course-provider, etc.) publish these under
/// notifications.* paths. We store the parsed shape per path so the
/// alarm stack can mirror what the server has decided is currently
/// worth raising.
/// </summary>
/// <param name="Path">Full SignalK path including the "notifications." prefix
/// (e.g. "notifications.environment.depth.belowTransducer"). Used as the
/// dedup key in the store and as <see cref="AlarmInfo.TargetKey"/> when
/// surfaced as an alarm. A closestApproach notification from a publisher
/// other than the Collision Alerts plugin holds its store key here instead
/// (<see cref="ClosestApproachPublishers.OtherPublisherKey"/>), and so do
/// an NMEA 2000 alert (<see cref="NmeaAlerts.KeyFor"/>) and a MOB at a path
/// several devices share
/// (<see cref="OnaPlotter.Services.Mob.MobPath.ForRaiser"/>).</param>
/// <param name="State">SignalK state string as published by the plugin:
/// "emergency" | "alarm" | "warn" | "alert". Already mapped to
/// <see cref="Severity"/>; kept as the original string for diagnostics.</param>
/// <param name="Message">Optional human-readable message from the plugin.
/// Falls back to the path tail in the alarm banner when missing.</param>
/// <param name="Severity">Mapped from State: emergency/alarm = Danger,
/// warn/alert = Warn. Unrecognised states fail safe to Danger so a
/// genuine alarm with a typo'd state still surfaces.</param>
/// <param name="Id">SignalK v2 server-assigned UUID - stable for the
/// lifetime of this notification across re-emits. Null on
/// pre-2.21 servers; the alarm pipeline falls back to the path-based
/// dedup key in that case.</param>
/// <param name="Status">Server-side ack / silence flags. Null on
/// pre-2.21 servers. When present, drives the Acknowledge / Silence
/// banner buttons and lets <see cref="Alarms.ServerNotificationsAlarmRule"/>
/// suppress already-acknowledged notifications.</param>
/// <param name="Latitude">Optional latitude attached to the
/// notification value (SignalK v2 safety alarms - MOB / fire /
/// collision - carry a <c>position</c> block so the chart can
/// render a marker without the receiver having to look up the
/// helm's last fix). Null when the server didn't publish one.</param>
/// <param name="Longitude">Companion to <see cref="Latitude"/>;
/// always travels paired (both null or both non-null).</param>
/// <param name="CreatedAt">Server-stamped UTC time the notification
/// was raised. SignalK v2 notifications carry a <c>createdAt</c>
/// field on the value - using it for the MOB chart-marker
/// timestamp (instead of each plotter's local clock at render time)
/// keeps every connected plotter in lockstep on "when did this
/// happen". Null on pre-v2 servers / synthetic locally-raised
/// entries that haven't reconciled yet.</param>
/// <param name="MethodIncludesSound">Whether the value's <c>method</c>
/// array contains <c>"sound"</c>. Null when the value carries no
/// method array (older servers, plugins that omit it), which the alarm
/// pipeline treats as audible. The server drops <c>sound</c> once a
/// notification is silenced or acknowledged on any plotter, so this is
/// what keeps every plotter's speaker in step. Stored as a flag rather
/// than the raw array so record equality stays value-based and an
/// identical re-emit stays a no-op in the store.</param>
/// <param name="Collision">Parsed <c>data</c> block of a Signal K
/// Collision Alerts notification
/// (<c>notifications.navigation.closestApproach.*</c>). Null for every
/// other path and when the block is missing or malformed.</param>
/// <param name="TargetRef">Signal K path of the target a Collision Alerts
/// notification is about: <c>data.targetRef</c>, else the value's
/// <c>other</c> field (where servers without notification management
/// carry it). Null for every other path.</param>
/// <param name="AcknowledgedAtSeverity">Severity at which a
/// non-emergency notification was acknowledged, set by the store while
/// <c>status.acknowledged</c> is true. Kept so a later rise in severity
/// on a still-acknowledged notification shows again; see
/// <see cref="HiddenByAcknowledge"/>.</param>
/// <param name="Source">The update's <c>$source</c>: the publishing
/// plugin's id, or "notificationsApi" for one raised through the server's
/// Notifications API. Null when the server sent none and for entries
/// raised on this plotter.</param>
/// <param name="Location">Where aboard it comes from, for display ("Engine
/// Room"), not a geographic position. Trimmed; null when the server gives
/// none. Never part of what tells one notification from another.</param>
public sealed record ServerNotification(
    string Path,
    string State,
    string? Message,
    AlarmSeverity Severity,
    string? Id = null,
    NotificationStatus? Status = null,
    double? Latitude = null,
    double? Longitude = null,
    DateTime? CreatedAt = null,
    bool? MethodIncludesSound = null,
    CollisionAlertData? Collision = null,
    string? TargetRef = null,
    AlarmSeverity? AcknowledgedAtSeverity = null,
    string? Source = null,
    string? Location = null)
{
    public const string EmergencyState = "emergency";

    public static bool IsEmergencyState(string? state) =>
        string.Equals(state, EmergencyState, StringComparison.OrdinalIgnoreCase);

    /// <summary>A life may be at stake (MOB, fire, collision).</summary>
    public bool IsEmergency => IsEmergencyState(State);

    /// <summary>True while the notification is acknowledged at its
    /// current severity or above: consumers show nothing for it. An
    /// escalation past the acknowledged severity shows again even if the
    /// server kept the acknowledge. Emergencies are never hidden.</summary>
    public bool HiddenByAcknowledge =>
        Status is { Acknowledged: true }
        && AcknowledgedAtSeverity is { } at
        && Severity <= at;
}

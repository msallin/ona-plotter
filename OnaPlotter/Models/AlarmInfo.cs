namespace OnaPlotter.Models;

/// <summary>
/// A single active alarm shown in the top banner. <see cref="RuleId"/> is
/// the stable identity (persistence, toggles, dismiss keys, UI branching);
/// <see cref="Title"/> is display text only.
/// </summary>
/// <param name="RuleId">Which alarm source raised this. Server-sourced
/// alarms carry the id of the matching local rule when one exists (a
/// course-provider arrival notification carries
/// <see cref="AlarmRuleId.Approach"/>) so the same Settings toggle covers
/// both.</param>
/// <param name="TargetKey">Stable identifier (AIS context / MMSI) for
/// per-target snooze. Null for alarms that don't refer to a single vessel
/// (SHALLOW, WIND SHIFT, ...).</param>
/// <param name="TargetLabel">Human-readable name for the target ("MV Aurora",
/// "123456789"). Used for the snoozed-target chip. Falls back to TargetKey
/// when null.</param>
/// <param name="Snoozeable">False for life-safety alarms that must not be
/// silenced by a passing tap - SART / MOB / EPIRB beacons, primarily. The
/// UI hides the Snooze button for these and the manager refuses snooze
/// requests. Defaults to true for every other alarm type.</param>
/// <param name="TimeToEventMinutes">Optional estimated minutes until the
/// predicted event. 0 means "happening now" (SHALLOW, SART). CPA uses
/// its TCPA. ANCHOR TIDE uses hours-to-LW. Null means time-irrelevant
/// (latched wind-shift notification). Used by the manager to order
/// same-severity alarms so the most time-critical one surfaces first.</param>
/// <param name="Acknowledger">Transport-neutral handle for cross-plotter
/// ack on alarms that originate from a synchronisable source (today:
/// SignalK v2 server notifications via <see cref="OnaPlotter.Services.Alarms.SignalKNotificationAcknowledger"/>).
/// Null for purely-local rules and for every alarm when the server is
/// pre-2.21. <c>AlarmManager.DismissAsync</c> invokes
/// <c>Acknowledger.AcknowledgeAsync()</c> after the local clear when
/// present and <c>Acknowledger.CanAcknowledge</c> is true; the banner
/// hides the Acknowledge button otherwise.</param>
/// <param name="Audible">False when the alarm stays on the banner without
/// sounding: the helm muted it here, another plotter silenced it on the
/// server, or a server notification asked for visual delivery only. The
/// audio driver skips inaudible alarms and sounds the next audible one.</param>
/// <param name="Muteable">False for alarms whose klaxon must not be muted
/// from one station: SignalK emergency notifications (MOB, fire,
/// collision), which the server also refuses to silence. Whether a mute
/// syncs to other plotters is a separate question, answered by
/// <see cref="IAlarmAcknowledger.CanSilence"/>.</param>
/// <param name="Place">Where aboard the alarm comes from ("Engine Room"),
/// shown after <paramref name="Message"/> and never written into it: the
/// message tells some alarms apart. Null when it is not known or the message
/// names it already.</param>
public sealed record AlarmInfo(
    AlarmRuleId RuleId,
    string Title,
    string Message,
    AlarmSeverity Severity,
    string? TargetKey = null,
    string? TargetLabel = null,
    bool Snoozeable = true,
    double? TimeToEventMinutes = null,
    IAlarmAcknowledger? Acknowledger = null,
    bool Audible = true,
    bool Muteable = true,
    string? Place = null)
{
    /// <summary>True when the banner offers Mute: the alarm is sounding,
    /// and neither the life-safety gate shared with snooze (SART / MOB /
    /// EPIRB beacons) nor <see cref="Muteable"/> forbids it.</summary>
    public bool CanMute => Audible && Snoozeable && Muteable;
}

public enum AlarmSeverity
{
    Warn,
    Danger,
}

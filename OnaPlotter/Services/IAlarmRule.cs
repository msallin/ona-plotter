using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// A single alarm-detection rule. The <see cref="AlarmManager"/> owns a
/// list of these and evaluates every one of them on each Evaluate
/// tick. Adding a new alarm type is a matter of implementing this
/// interface and registering it in the DI container.
/// </summary>
public interface IAlarmRule
{
    /// <summary>Stable identity of the rule. Keys persistence of the
    /// per-rule disable toggle and must be stamped on every
    /// <see cref="AlarmInfo"/> the rule emits. Unique per rule, except
    /// that the server-notification bridge emits alarms carrying the id
    /// of the local rule they correspond to.</summary>
    AlarmRuleId Id { get; }

    /// <summary>
    /// Relative priority, used only as the last tie-break when ordering
    /// the active stack (<see cref="IAlarmManager.ActiveAlarms"/>).
    /// Every rule is evaluated on every tick regardless of priority.
    /// Conventions: 100 = shallow / grounding, 200 = collision,
    /// 300 = wind shift.
    /// </summary>
    int Priority { get; }

    /// <summary>
    /// When true, the banner auto-clears as soon as <see cref="Check"/>
    /// stops returning an alarm (SHALLOW, CPA). When false, the banner
    /// latches until the user dismisses it (WIND SHIFT - a transient
    /// notification, not a continuously-true condition).
    /// </summary>
    bool AutoClear { get; }

    /// <summary>
    /// Evaluates the rule against the current snapshot. Return null to say
    /// "no alarm"; return an AlarmInfo to raise / update. Must be cheap
    /// because it runs on every Evaluate tick. Single-output rules
    /// implement this; the manager wraps the result through
    /// <see cref="CheckMany"/>.
    /// </summary>
    AlarmInfo? Check(AlarmEvaluationContext ctx);

    /// <summary>
    /// Multi-output variant for rules that surface several simultaneous
    /// alarms (e.g. a server-notification feed where depth + anchor +
    /// collision can all be active at once). Default wraps
    /// <see cref="Check"/> as a one-or-zero sequence so existing
    /// single-output rules don't have to change. Override when the rule
    /// genuinely emits more than one alarm per tick.
    /// </summary>
    IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx)
    {
        var single = Check(ctx);
        if (single is not null) yield return single;
    }

    /// <summary>
    /// Called by <see cref="AlarmManager"/> immediately after the user
    /// dismisses an alarm this rule raised. Default
    /// is a no-op; override when the rule needs to remember the dismissal
    /// to implement a per-rule rearm policy (e.g. SHALLOW requires the
    /// depth to be above threshold for 5 minutes before it re-fires).
    /// </summary>
    void OnDismissed(AlarmInfo dismissed, DateTime at) { }

    /// <summary>
    /// True while the rule stays quiet after a dismiss until its danger has
    /// cleared for a while or grown (today only SHALLOW), so the settings can
    /// say why it is silent.
    /// <para>
    /// The manager's <see cref="AlarmManager.DismissCooldownSeconds"/> runs
    /// IN ADDITION, as a lower bound: a rule can stay quiet longer but not
    /// shorter.
    /// </para>
    /// </summary>
    bool IsWaitingToRearm => false;

    /// <summary>
    /// SignalK notification path this rule would publish under, given a
    /// concrete <see cref="AlarmInfo"/> the rule emitted. Returned to
    /// <c>AlarmPublisher</c> so it knows where to POST the cross-plotter
    /// notification. Returns null when the rule does not participate in
    /// cross-plotter publish (e.g. server-emitted bridge rule, or
    /// AIS-fed SART/MOB rule whose path is already published by the
    /// SK server itself).
    /// <para>
    /// Default returns null. Each rule that wants its alarms
    /// synchronised across plotters overrides this with its own
    /// <c>notifications.*</c> path. Putting the mapping ON THE RULE
    /// (rather than in a switch on the publisher) means a new rule
    /// can declare its own publish path without editing the publisher
    /// - the compiler enforces the contract via the override and a
    /// rule rename can't silently de-sync the publisher.
    /// </para>
    /// </summary>
    string? GetPublishPath(AlarmInfo alarm) => null;
}

/// <summary>
/// Read-only bag of everything a rule might need. Passed by value to keep
/// the rule implementations pure - no captured state, trivially testable.
/// </summary>
/// <param name="Data">Own-vessel navigation snapshot.</param>
/// <param name="Vessels">AIS snapshot at evaluation time
/// (<see cref="AisStore.GetAlarmTargets"/>): a distress beacon may have no
/// position yet, every other target has one.</param>
/// <param name="Settings">User-configurable thresholds.</param>
/// <param name="Now">UTC clock used for time-based logic (snooze, lookback).</param>
/// <param name="IsSnoozed">Predicate: given a target key (AIS context),
/// has the user snoozed alarms on it? Managed by AlarmManager.</param>
public readonly record struct AlarmEvaluationContext(
    NavigationData Data,
    IReadOnlyCollection<AisVessel> Vessels,
    IAppSettings Settings,
    DateTime Now,
    Func<string, bool> IsSnoozed)
{
    /// <summary>The helm's units, for the text of an alarm and nothing else:
    /// a rule judges in the units of <see cref="Data"/> and
    /// <see cref="Settings"/>.</summary>
    public UnitSystem Units { get; init; } = UnitSystem.NauticalMetric;

    /// <summary>The target at <paramref name="context"/>, null when it is not
    /// tracked.</summary>
    public AisVessel? VesselAt(string context)
    {
        foreach (var v in Vessels)
        {
            if (string.Equals(v.Context, context, StringComparison.Ordinal)) return v;
        }
        return null;
    }

    /// <summary>Whether the helm's snooze of <paramref name="targetKey"/>
    /// keeps a server notification down. Never an emergency: one that was
    /// snoozed at a lower state shows once it becomes one.</summary>
    public bool SnoozeHolds(ServerNotification notification, string targetKey) =>
        !notification.IsEmergency && IsSnoozed(targetKey);
}

using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// The alarms that stand, what the helm did about them (dismiss, mute,
/// snooze), and the history of those that ended. MainLayout shows them, and
/// <see cref="Alarms.AlarmSounder"/> follows <see cref="OnAlarmChanged"/>.
/// </summary>
public interface IAlarmManager : ISnoozeLedger, ICpaDismissals
{
    /// <summary>The alarms the banner shows, ordered by severity descending,
    /// then life-safety alarms first (<see cref="AlarmInfo.IsLifeSafety"/>),
    /// then by time to the event (those without one last), then by rule
    /// priority ascending. Capped, so that they can't bury the chart; silent
    /// CPA warnings have a cap of their own and take no slot from the
    /// others.</summary>
    IReadOnlyList<AlarmInfo> ActiveAlarms { get; }

    /// <summary>Every alarm that stands, in the order of
    /// <see cref="ActiveAlarms"/>, for whatever must not miss one the banner
    /// has no room for.</summary>
    IReadOnlyList<AlarmInfo> AllActiveAlarms { get; }

    /// <summary><see cref="AllActiveAlarms"/>, each with the rule that raised
    /// it, which says where the alarm is published
    /// (<see cref="IAlarmRule.GetPublishPath"/>).</summary>
    IReadOnlyList<(AlarmInfo Info, IAlarmRule Rule)> AllActiveEntries { get; }

    /// <summary>How many alarms are currently hidden by the cap on
    /// <see cref="ActiveAlarms"/>. UI uses this to show a "+N more"
    /// affordance so the user knows dismissing the top alarm will
    /// reveal another beneath. Zero when the stack is under cap.</summary>
    int HiddenAlarmsCount { get; }

    /// <summary>The snoozed targets, the one that ends first in front.</summary>
    IReadOnlyList<SnoozedTarget> SnoozedTargets { get; }

    /// <summary>True while the rule stays quiet after the helm dismissed
    /// its alarm (<see cref="IAlarmRule.IsWaitingToRearm"/>).</summary>
    bool IsWaitingToRearm(AlarmRuleId id);

    /// <summary>Ring buffer of the last N alarms that left the active
    /// stack (user dismiss / user snooze / auto-clear), newest first.
    /// For the "why did it beep?" post-mortem drawer.</summary>
    IReadOnlyList<DismissedAlarm> DismissedHistory { get; }

    /// <summary>
    /// Fires when the alarm that should be sounding transitions (set /
    /// cleared / replaced / severity change). That is the highest-ranked
    /// alarm with <see cref="AlarmInfo.Audible"/> set, so a muted top
    /// alarm hands the speaker to the next audible one, and null means
    /// "stop". Message-only updates do NOT fire this; they arrive via
    /// <see cref="OnAlarmsChanged"/>. The payload is captured at
    /// event-raise time so handlers don't race with a later
    /// Evaluate/Dismiss mutating state during their await. Use this for
    /// audio-cadence decisions.
    /// </summary>
    event Action<AlarmInfo?>? OnAlarmChanged;

    /// <summary>Fires when any part of the observable state changes:
    /// active stack, snoozed list, or dismissed history. UI-only; audio
    /// drivers should subscribe to <see cref="OnAlarmChanged"/> instead
    /// so they don't re-arm on purely cosmetic updates.</summary>
    event Action? OnAlarmsChanged;

    /// <summary>
    /// Asks every rule for its alarms and brings the stack up to date. Does
    /// nothing when the last evaluation was less than
    /// <see cref="AlarmManager.EvaluationIntervalMs"/> ago, so any change of
    /// data may call it; <paramref name="vessels"/> is asked only when one is
    /// due.
    /// </summary>
    void Evaluate(NavigationData data, Func<IReadOnlyCollection<AisVessel>> vessels);

    /// <summary>Takes away one alarm whose cause is over. Unlike a dismiss
    /// it does not keep the same alarm away should its cause come back, and
    /// it acknowledges nothing. Logs as
    /// <see cref="DismissReason.AutoCleared"/>.</summary>
    void Clear(AlarmInfo alarm);

    /// <summary>Clears one specific alarm from the active stack. Matches
    /// by (RuleId, TargetKey). Logs as <see cref="DismissReason.UserDismissed"/>.</summary>
    Task DismissAsync(AlarmInfo alarm);

    /// <summary>Stops one alarm sounding while it stays on the banner.
    /// No-op unless the live alarm has <see cref="AlarmInfo.CanMute"/>.
    /// The mute lasts until the alarm clears, is dismissed or snoozed, or
    /// escalates. When the alarm's acknowledger can silence, the mute is
    /// also sent to the server so other plotters go quiet.</summary>
    Task MuteAsync(AlarmInfo alarm);

    /// <summary>Snoozes one specific alarm's target. No-op when the alarm
    /// has no target key or is a life-safety alarm
    /// (<see cref="AlarmInfo.IsLifeSafety"/>).</summary>
    Task SnoozeAsync(AlarmInfo alarm);

    /// <summary>Removes a target from the snooze list. The next Evaluate
    /// tick can re-raise the alarm.</summary>
    Task UnsnoozeAsync(string targetKey);

    /// <summary>How long a snooze lasts, by the helm's setting.</summary>
    int SnoozeDurationMinutes { get; }

    /// <summary>Ids of every registered rule, in priority order.
    /// Settings -> Alarms uses this for the master "all off" switch;
    /// <see cref="AlarmRuleIds.PersistedKey"/> turns each into the
    /// membership key for <see cref="Settings.IAlarmThresholds.DisabledAlarmRules"/>.</summary>
    IReadOnlyList<AlarmRuleId> RegisteredRuleIds { get; }

    /// <summary>Loads persisted snooze state from
    /// <see cref="IKeyValueStore"/>. Called once at app startup; safe
    /// to call again (no-op after the first). Storage that cannot be read
    /// is logged, and no snooze is in force.</summary>
    Task InitializeAsync();
}

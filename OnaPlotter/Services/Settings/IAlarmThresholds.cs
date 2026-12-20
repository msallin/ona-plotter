using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Settings;

/// <summary>
/// Narrow surface for alarm-rule consumers. CPA / depth / wind-shift
/// / anchor / waypoint / deadman thresholds + the snooze duration.
/// Carved out of <see cref="IAppSettings"/> so an alarm rule under
/// test only needs a 12-property double instead of the 43-property
/// app-wide interface.
///
/// <para>Production <c>AppSettingsService</c> implements both this and
/// the full <see cref="IAppSettings"/>; new consumers should depend on the narrowest surface that fits
/// their need.</para>
/// </summary>
public interface IAlarmThresholds
{
    /// <summary>Shallow-water alarm trigger (metres). Alarm fires
    /// when measured depth drops below this value.</summary>
    double DepthAlarmThreshold { get; }

    /// <summary>The helm's sailing area for the CPA alarm. A preset
    /// (harbour / coastal / offshore) fixes all limits; editing any of the
    /// four numbers switches to <see cref="CpaSailingArea.Custom"/>.</summary>
    CpaSailingArea CpaSailingArea { get; }

    /// <summary>Alarm tier distance (nautical miles): a boat crossing ahead
    /// within it, inside <see cref="TcpaAlarmMin"/>, sounds the alarm. The
    /// preset's value while a preset is chosen.</summary>
    double CpaAlarmNm { get; }

    /// <summary>Alarm tier time (minutes).</summary>
    double TcpaAlarmMin { get; }

    /// <summary>Warning tier distance (nautical miles); never below
    /// <see cref="CpaAlarmNm"/>.</summary>
    double CpaWarnNm { get; }

    /// <summary>Warning tier time (minutes); never below
    /// <see cref="TcpaAlarmMin"/>.</summary>
    double TcpaWarnMin { get; }

    /// <summary>The zones the CPA evaluator judges with: the preset's, or
    /// the four numbers with a 50 m passing distance when custom.</summary>
    CpaZones.ZoneSet CpaZoneSet { get; }

    /// <summary>When true a local CPA warning beeps (the soft 3 s pulse);
    /// default false: it shows on the banner and the chart silently. The
    /// alarm tier always sounds.</summary>
    bool CpaWarnAudible { get; }

    /// <summary>True once after the CPA settings moved to sailing areas
    /// while the helm had custom limits: the app tells them once to review
    /// Settings &gt; Alarms. <see cref="AcknowledgeCpaModelNoticeAsync"/>
    /// clears it for good.</summary>
    bool CpaModelNoticePending { get; }

    /// <summary>Wind-shift alarm threshold (degrees). Triggers when
    /// the running mean wind direction has shifted by more than this
    /// amount over <see cref="WindShiftLookbackMinutes"/>.</summary>
    double WindShiftAlarmThreshold { get; }

    /// <summary>Lookback window for the wind-shift detector
    /// (minutes). Racing crews want 1-2 min; cruisers 10-15.</summary>
    double WindShiftLookbackMinutes { get; }

    /// <summary>Minimum true wind speed (knots) required for the
    /// WIND SHIFT alarm to arm. Below this TWS the rule skips
    /// evaluation and drops its anchor. Reason: TWD is derived from
    /// AWS + heading + SOG; in light air, heading and SOG noise
    /// dominate and small errors blow up to 30-60 deg "shifts" with
    /// no real wind change. Default 3 kn. 0 disables the gate. The
    /// gate is also bypassed when the server doesn't publish
    /// <c>environment.wind.speedTrue</c>, so a missing path can't
    /// suppress every shift.</summary>
    double WindShiftMinTrueWindSpeed { get; }

    /// <summary>Safety margin added to draft for the tide-aware
    /// anchor alarm (metres): alarm fires when predicted LW depth
    /// is less than <c>draft + margin</c>.</summary>
    double AnchorTideSafetyMargin { get; }

    /// <summary>How far ahead (hours) the tide-aware anchor alarm and
    /// the Auto radius look for the lowest low water. Default 24 so a
    /// night at anchor with two unequal lows plans for the lower one.
    /// Clamped to 1..168 (the tides resource holds 7 days).</summary>
    double AnchorTideHorizonHours { get; }

    /// <summary>Minutes an anchor may sit dropped without an alarm
    /// radius before the ANCHOR NOT ARMED alarm sounds (the plugin does
    /// no drag check until the radius is set). Default 5, whole minutes,
    /// clamped to 1..60; the rule's Settings switch turns it off.</summary>
    double AnchorIncompleteAlarmMinutes { get; }

    /// <summary>Pad added on top of swing + tide-drop in the
    /// "Auto" anchor-radius preview shown on the Drop / Set panel
    /// (metres). Default 5; raise for soft-mud anchorages where
    /// the boat's actual swing exceeds the chain-catenary
    /// projection, or for a wider buffer against single-step swing
    /// noise. Display string in the panel + Settings reads
    /// "swing N + tide drop M + X m margin" with this value as X.</summary>
    double AnchorAutoRadiusSafetyMargin { get; }

    /// <summary>Radius (metres) used when the user drops a manual
    /// anchor from the Map page.</summary>
    double ManualAnchorRadiusMeters { get; }

    /// <summary>Helm-entered deployed anchor rode / chain length
    /// (metres). Feeds the Auto radius: the chain's horizontal
    /// projection at the current depth floors the swing component, so
    /// the alarm accounts for how far the boat CAN swing on the rode
    /// that's out, not just how far it has swung so far. 0 (default)
    /// means "not entered" - the chain term drops out and Auto falls
    /// back to observed swing + tide + margin.</summary>
    double AnchorChainLengthMeters { get; }

    /// <summary>When true (default), OnaPlotter mutes its client-side
    /// APPROACH alarm and instead surfaces the SK course-provider
    /// plugin's <c>notifications.navigation.arrivalCircleEntered</c>
    /// + <c>perpendicularPassed</c> + <c>routeComplete</c>
    /// notifications via <c>ServerNotificationsAlarmRule</c>. One
    /// source of truth: whatever radius the autopilot is steering
    /// against, the helm sees the alarm against. When false the
    /// client <c>WaypointApproachAlarmRule</c> takes over, also
    /// using the server's <c>navigation.course.arrivalCircle</c> as
    /// the threshold so client and server agree on the boundary.
    /// </summary>
    bool ServerSideApproachAlarms { get; }

    /// <summary>When true (default), targets the server's Signal K
    /// Collision Alerts plugin is currently reporting are left to its
    /// alarms, and the local CPA rule covers only the rest: one alarm per
    /// boat, with the same thresholds on every plotter. When false the
    /// local CPA rule judges every target with this plotter's thresholds;
    /// the plugin's alarms still show. Either way a target the plugin
    /// stops reporting falls back to the local rule.</summary>
    bool UseServerCollisionAlerts { get; }

    /// <summary>Deadman / watch-timer interval in minutes.
    /// 0 disables the feature.</summary>
    double DeadmanTimeoutMinutes { get; }

    /// <summary>Deadman interval used when night mode is active.
    /// 0 disables the night override (day value applies always).</summary>
    double DeadmanNightMinutes { get; }

    /// <summary>How long a snooze silences a specific alarm target,
    /// in minutes. Manager clamps to 1+.</summary>
    int SnoozeDurationMinutes { get; }

    /// <summary>Set of alarm sources the helm has switched off.
    /// AlarmManager skips evaluation entirely for any rule in this
    /// set and drops any of its already-active alarms at the next
    /// tick. Membership is by <see cref="OnaPlotter.Models.AlarmRuleIds.PersistedKey"/>
    /// (uppercase, e.g. "SHALLOW", "CPA"). Empty set = every rule
    /// armed (the default). Persisted as a newline-separated list
    /// under "disabledAlarmRules.v1".</summary>
    IReadOnlySet<string> DisabledAlarmRules { get; }

    Task SetDepthAlarmThresholdAsync(double value);
    /// <summary>Picks a sailing area; a preset also writes its four
    /// numbers.</summary>
    Task SetCpaSailingAreaAsync(CpaSailingArea value);
    /// <summary>The four CPA numbers: each switches the area to custom and
    /// keeps warning &gt;= alarm on both axes.</summary>
    Task SetCpaAlarmNmAsync(double value);
    Task SetTcpaAlarmMinAsync(double value);
    Task SetCpaWarnNmAsync(double value);
    Task SetTcpaWarnMinAsync(double value);
    Task SetCpaWarnAudibleAsync(bool value);
    Task AcknowledgeCpaModelNoticeAsync();
    Task SetWindShiftAlarmThresholdAsync(double value);
    Task SetWindShiftLookbackMinutesAsync(double value);
    Task SetWindShiftMinTrueWindSpeedAsync(double value);
    Task SetAnchorTideSafetyMarginAsync(double value);
    Task SetAnchorTideHorizonHoursAsync(double value);
    Task SetAnchorIncompleteAlarmMinutesAsync(double value);
    Task SetAnchorAutoRadiusSafetyMarginAsync(double value);
    Task SetManualAnchorRadiusMetersAsync(double value);
    Task SetAnchorChainLengthMetersAsync(double value);
    Task SetServerSideApproachAlarmsAsync(bool value);
    Task SetUseServerCollisionAlertsAsync(bool value);
    Task SetDeadmanTimeoutMinutesAsync(double value);
    Task SetDeadmanNightMinutesAsync(double value);
    Task SetSnoozeDurationMinutesAsync(int value);

    /// <summary>Toggle a single rule. Trims and uppercases the title
    /// before lookup so a UI binding's whitespace can't desync the
    /// store from the rule's own Title constant. No-op when the
    /// title is empty.</summary>
    Task SetAlarmRuleDisabledAsync(string title, bool disabled);
}

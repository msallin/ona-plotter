namespace OnaPlotter.Models;

/// <summary>
/// Stable identity of an alarm source, independent of the banner text.
/// Used for persistence (<c>DisabledAlarmRules</c>), the per-rule
/// Settings toggles, the manager's dismiss / cooldown keys and any UI
/// branching on "which kind of alarm is this". Display text lives on
/// <see cref="AlarmInfo.Title"/> and may change freely; this enum may not
/// be renamed without migrating the persisted keys.
/// <para>
/// When adding a new value:
/// 1. Add it here.
/// 2. Map it in <see cref="AlarmRuleIds.PersistedKey"/> (the compiler
///    flags the missing switch arm).
/// 3. Return it from the new rule's <c>IAlarmRule.Id</c> and stamp it on
///    every <see cref="AlarmInfo"/> the rule emits.
/// 4. Add an <c>AlarmRuleEnableToggle</c> on the Settings page if the
///    helm should be able to switch it off.
/// </para>
/// </summary>
public enum AlarmRuleId
{
    Shallow,
    AnchorDrag,
    AnchorTide,
    Deadman,
    Cpa,
    Hazard,
    WindShift,
    Approach,
    Sart,
    PositionLost,
    /// <summary>Per-target collision alarm raised by the server's Signal K
    /// Collision Alerts plugin. The Settings CPA switch arms or hides both
    /// this and <see cref="Cpa"/>: to the helm both are "the CPA alarm",
    /// from two sources that cover different targets. Its own persisted
    /// key keeps the "All alarms from this plotter" master switch from hiding these
    /// server alarms.</summary>
    CollisionAlerts,
    /// <summary>Server-sourced notification with no local rule
    /// counterpart (MOB, fire, remote collision, custom plugin alerts).
    /// Not switchable from Settings: the server owns these.</summary>
    ServerNotification,
    /// <summary>Per-target CPA alarm another server plugin raises on the
    /// Collision Alerts plugin's paths
    /// (<c>notifications.navigation.closestApproach.*</c>), such as SK
    /// Derived Data's. Shown as CPA and keyed by the target, so the CPA
    /// snooze and dismiss cover it with <see cref="Cpa"/> and
    /// <see cref="CollisionAlerts"/>, but never stands in for this
    /// plotter's CPA rule and, like other server notifications, is not
    /// switchable here.</summary>
    OtherServerCpa,
    /// <summary>Weather warning from the server's Weather API provider
    /// (signalk-openweather-provider's alerts), evaluated on this plotter
    /// by <c>WeatherWarningAlarmRule</c>, so the helm can switch it off.</summary>
    Weather,
    /// <summary>Anchor dropped without an alarm radius for longer than the
    /// configured window: the anchor plugin does no drag check until the
    /// radius is set. Evaluated on this plotter by
    /// <c>AnchorIncompleteAlarmRule</c>, so the helm can switch it off.</summary>
    AnchorIncomplete,
    /// <summary>The sounder went silent while SHALLOW is armed:
    /// <c>DepthLostAlarmRule</c>, so a dead sounder doesn't leave the
    /// grounding alarm quietly blind.</summary>
    DepthLost,
}

/// <summary>Persistence mapping for <see cref="AlarmRuleId"/>.</summary>
public static class AlarmRuleIds
{
    /// <summary>
    /// Key stored in <c>disabledAlarmRules.v1</c>. The strings equal the
    /// historical rule titles so settings persisted before the id existed
    /// keep switching off the same rules. Null for ids that cannot be
    /// disabled by the helm. Unique per id.
    /// </summary>
    public static string? PersistedKey(this AlarmRuleId id) => id switch
    {
        AlarmRuleId.Shallow => "SHALLOW",
        AlarmRuleId.AnchorDrag => "ANCHOR DRAG",
        AlarmRuleId.AnchorTide => "ANCHOR TIDE",
        AlarmRuleId.Deadman => "DEADMAN",
        AlarmRuleId.Cpa => "CPA",
        AlarmRuleId.Hazard => "HAZARD",
        AlarmRuleId.WindShift => "WIND SHIFT",
        AlarmRuleId.Approach => "APPROACH",
        AlarmRuleId.Sart => "SART",
        AlarmRuleId.PositionLost => "POSITION LOST",
        AlarmRuleId.CollisionAlerts => "CPA SERVER",
        AlarmRuleId.ServerNotification => null,
        AlarmRuleId.OtherServerCpa => null,
        AlarmRuleId.Weather => "WEATHER",
        AlarmRuleId.AnchorIncomplete => "ANCHOR NOT ARMED",
        AlarmRuleId.DepthLost => "DEPTH LOST",
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unmapped AlarmRuleId"),
    };

    /// <summary>True for alarm sources the server decides (not a rule
    /// running on this plotter). The "All alarms from this plotter" master
    /// switch leaves them alone.</summary>
    public static bool IsServerSourced(this AlarmRuleId id)
        => id is AlarmRuleId.CollisionAlerts or AlarmRuleId.ServerNotification or AlarmRuleId.OtherServerCpa;

    /// <summary>Keys the "All alarms from this plotter" master switch
    /// writes when switched off for the registered rules: every switchable rule running on this
    /// plotter, never a server-sourced one (the Collision Alerts plugin's
    /// alarms stay on), each key once.</summary>
    public static IReadOnlyList<string> MasterSwitchOffKeys(IEnumerable<AlarmRuleId> registered)
    {
        var keys = new List<string>();
        foreach (var id in registered)
        {
            if (id.IsServerSourced()) continue;
            if (id.PersistedKey() is { } key && !keys.Contains(key)) keys.Add(key);
        }
        return keys;
    }

    /// <summary>The ids that form one dismiss-cooldown family with
    /// <paramref name="id"/>: the local CPA rule and the server plugins'
    /// CPA alarms judge the same boats, so dismissing one keeps all of them
    /// down for that boat. Every other id is its own family.</summary>
    public static ReadOnlySpan<AlarmRuleId> CooldownFamily(this AlarmRuleId id) => id.IsCpa() ? CpaFamily : default;

    /// <summary>True for the CPA alarm from any source: this plotter's
    /// rule, the Collision Alerts plugin or another server plugin.</summary>
    public static bool IsCpa(this AlarmRuleId id)
        => id is AlarmRuleId.Cpa or AlarmRuleId.CollisionAlerts or AlarmRuleId.OtherServerCpa;

    private static readonly AlarmRuleId[] CpaFamily =
        [AlarmRuleId.Cpa, AlarmRuleId.CollisionAlerts, AlarmRuleId.OtherServerCpa];

    /// <summary>True when the helm has switched this alarm source off.
    /// Ids without a persisted key are never disabled.</summary>
    public static bool IsDisabledIn(this AlarmRuleId id, IReadOnlySet<string> disabledKeys) =>
        id.PersistedKey() is { } key && disabledKeys.Contains(key);
}

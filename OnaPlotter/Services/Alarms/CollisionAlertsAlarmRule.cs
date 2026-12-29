using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Shows the server's Signal K Collision Alerts plugin alarms
/// (<c>notifications.navigation.closestApproach.&lt;targetId&gt;</c>) as CPA
/// alarms: one per target, in the same banner format as the local
/// <see cref="CpaAlarmRule"/>, keyed by the same target so a snooze or
/// dismiss covers the boat whichever source raised it. The plugin decides
/// when to alarm (warn -> Warn, alarm -> Danger); this rule decides only how
/// it looks.
/// <para>
/// Acknowledge, silence and the audible flag follow the server exactly as
/// for any other server notification (<see cref="ServerNotificationsAlarmRule"/>,
/// which skips these paths). No publish path: the server already holds the
/// alarm, every plotter sees it.
/// </para>
/// </summary>
public sealed class CollisionAlertsAlarmRule : IAlarmRule
{
    private readonly ServerNotificationStore _store;
    private readonly INotificationsApi _api;
    private readonly NotificationActionMonitor _monitor;
    private readonly ICpaThreatEvaluator _evaluator;

    public CollisionAlertsAlarmRule(ServerNotificationStore store, INotificationsApi api,
        NotificationActionMonitor monitor, ICpaThreatEvaluator evaluator)
    {
        _store = store;
        _api = api;
        _monitor = monitor;
        _evaluator = evaluator;
    }

    public AlarmRuleId Id => AlarmRuleId.CollisionAlerts;

    /// <summary>"CPA", like the local rule: to the helm it is the same
    /// alarm.</summary>
    private const string Title = "CPA";

    /// <summary>Collision band, like <see cref="CpaAlarmRule"/>.</summary>
    public int Priority => 200;

    /// <summary>The plugin clears its notification when the risk passes;
    /// the banner follows.</summary>
    public bool AutoClear => true;

    /// <summary>True for a path this rule surfaces.</summary>
    public static bool Owns(string path)
        => path.StartsWith(CollisionAlertData.NotificationPathPrefix, StringComparison.Ordinal);

    /// <summary>Most imminent alarm; the manager uses <see cref="CheckMany"/>.</summary>
    public AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        AlarmInfo? best = null;
        foreach (var a in CheckMany(ctx))
        {
            if (best is null || (a.TimeToEventMinutes ?? double.MaxValue) < (best.TimeToEventMinutes ?? double.MaxValue))
                best = a;
        }
        return best;
    }

    public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx)
    {
        if (_store.Count == 0) yield break;
        foreach (var n in _store.ActiveView)
        {
            if (!Owns(n.Path)) continue;
            // Acknowledged at this severity on some plotter: handled. A
            // rise past it shows again (ServerNotification.HiddenByAcknowledge).
            if (n.HiddenByAcknowledge) continue;
            string targetKey = TargetKeyOf(n);
            if (ServerNotificationsAlarmRule.IsSnoozed(n, targetKey, ctx)) continue;
            yield return Build(n, targetKey, ctx);
        }
    }

    private AlarmInfo Build(ServerNotification n, string targetKey, AlarmEvaluationContext ctx)
    {
        var vessel = FindVessel(ctx.Vessels, targetKey);
        string name = vessel?.Name ?? vessel?.Mmsi
            ?? (NameFromMessage(n.Message) is { } fromMessage
                ? ServerNotificationsAlarmRule.SanitiseUrnMmsi(fromMessage)
                : null)
            ?? (AisVessel.ExtractMmsi(targetKey) is { } mmsi ? $"MMSI {mmsi}" : null)
            ?? "vessel";

        string message;
        double? tcpaMin = null;
        if (n.Collision is { } c)
        {
            // The plugin stamps the time to CPA when it raises or refreshes
            // (every 10 s); count it down in between so the banner and the
            // stack order keep pace with the chart.
            double ageSeconds = _store.DataChangedAtUtc(n.Path) is { } changed
                ? Math.Max(0, (ctx.Now - changed).TotalSeconds)
                : 0;
            double tcpaSeconds = Math.Max(0, c.TcpaSeconds - ageSeconds);
            tcpaMin = tcpaSeconds / 60.0;
            string suffix = vessel is not null && AisDeadReckoning.PositionAt(vessel, ctx.Now) is { } tgt
                ? CpaAlarmFormat.ColregsSuffix(EncounterColregs.Of(
                    _evaluator, ctx.Data, ctx.Settings, vessel, tgt, ctx.Now))
                : "";
            message = CpaAlarmFormat.Message(name, c.CpaMetres, tcpaMin.Value, suffix, ctx.Units);
        }
        else
        {
            // No usable data block (older plugin, unmanaged server): the
            // plugin's own text, with any raw URN made readable.
            message = ServerNotificationsAlarmRule.SanitiseUrnMmsi(
                string.IsNullOrEmpty(n.Message) ? $"{name}: collision risk" : n.Message);
        }

        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: message,
            Severity: n.Severity,
            TargetKey: targetKey,
            TargetLabel: name,
            Snoozeable: !ServerNotificationsAlarmRule.IsEmergency(n),
            TimeToEventMinutes: tcpaMin,
            Acknowledger: ServerNotificationsAlarmRule.BuildAcknowledger(n, _api, _monitor),
            Audible: IsAudible(n),
            Muteable: !ServerNotificationsAlarmRule.IsEmergency(n));
    }

    /// <summary>
    /// Whether the alarm sounds: always, unless a helm silenced it (or it
    /// is hidden by an acknowledge, and then it doesn't show at all). The
    /// plugin raises every alarm with sound; an empty or visual-only
    /// <c>method</c> on a showing alarm comes from signalk-server 2.31 to
    /// 2.37 re-raising an escalation after an acknowledge without it,
    /// also when this plotter first sees it after a reload or reconnect.
    /// Emergencies always sound.
    /// </summary>
    internal static bool IsAudible(ServerNotification n)
    {
        if (ServerNotificationsAlarmRule.IsEmergency(n)) return true;
        return n.Status is not { Silenced: true };
    }

    /// <summary>This plotter's key for the target of one of this rule's
    /// notifications (<see cref="LocalTargetKey"/> of its target
    /// reference).</summary>
    internal static string TargetKeyOf(ServerNotification n)
        => LocalTargetKey(n.TargetRef ?? TargetRefFromPath(n.Path));

    /// <summary>
    /// The key this plotter uses for the plugin's target, so snooze,
    /// dismiss and the vessel lookup line up with the local CPA rule.
    /// Vessels keep their path; a Mayara ARPA target maps to this
    /// plotter's radar context:
    /// <code>
    /// vessels.urn:mrn:imo:mmsi:211234567 -> vessels.urn:mrn:imo:mmsi:211234567
    /// targets.radar:nav1034A-17          -> radar.nav1034A.17
    /// targets.camera:c1                  -> targets.camera:c1
    /// </code>
    /// </summary>
    internal static string LocalTargetKey(string targetRef)
    {
        const string targetsPrefix = "targets.";
        if (targetRef.StartsWith(targetsPrefix, StringComparison.Ordinal)
            && RadarTargetIds.FromPluginId(targetRef[targetsPrefix.Length..]) is { } ids)
            return RadarTargetIds.ToRadarContext(ids);
        return targetRef;
    }

    private static AisVessel? FindVessel(IReadOnlyCollection<AisVessel> vessels, string context)
    {
        foreach (var v in vessels)
        {
            if (string.Equals(v.Context, context, StringComparison.Ordinal)) return v;
        }
        return null;
    }

    /// <summary>
    /// Target reference for a notification that names its target nowhere
    /// else. The plugin keys vessels by their vessel key and sensor targets
    /// by <c>type:id</c>; only the sensor types below go to
    /// <c>targets.</c>, anything else is taken for a vessel key:
    /// <code>
    /// ...closestApproach.urn:mrn:imo:mmsi:211234567 -> vessels.urn:mrn:imo:mmsi:211234567
    /// ...closestApproach.mmsi:211234567            -> vessels.mmsi:211234567
    /// ...closestApproach.radar:nav1034A-17         -> targets.radar:nav1034A-17
    /// </code>
    /// When the plugin learns a new sensor type, add it to
    /// <see cref="SensorTargetTypes"/>.
    /// </summary>
    internal static string TargetRefFromPath(string path)
    {
        string id = path[CollisionAlertData.NotificationPathPrefix.Length..];
        int colon = id.IndexOf(':');
        bool sensor = colon > 0 && SensorTargetTypes.Contains(id[..colon]);
        return (sensor ? "targets." : "vessels.") + id;
    }

    /// <summary>Sensor types the plugin reads from <c>targets.&lt;type&gt;:&lt;id&gt;</c>.</summary>
    private static readonly HashSet<string> SensorTargetTypes = new(StringComparer.Ordinal) { "radar", "camera" };

    /// <summary>
    /// Target name from the plugin's message, for targets this plotter
    /// does not track (yet):
    /// <code>
    /// "Collision risk: ALPHA, CPA 0.42 NM in 6 min" -> "ALPHA"
    /// "Collision risk: MMSI 211234567, CPA ..."     -> "MMSI 211234567"
    /// "something else"                             -> null
    /// </code>
    /// </summary>
    internal static string? NameFromMessage(string? message)
    {
        const string lead = "Collision risk: ";
        const string tail = ", CPA ";
        if (message is null || !message.StartsWith(lead, StringComparison.Ordinal)) return null;
        int end = message.LastIndexOf(tail, StringComparison.Ordinal);
        if (end <= lead.Length) return null;
        return message[lead.Length..end];
    }
}

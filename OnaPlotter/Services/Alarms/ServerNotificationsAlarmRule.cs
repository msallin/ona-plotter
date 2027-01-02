using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Surfaces server-side SignalK notifications (signalk-anchoralarm-plugin,
/// signalk-mob-notifier, depth alarms, etc.) into the alarm banner
/// stack. Reads the active set from <see cref="ServerNotificationStore"/>
/// on every Evaluate tick and emits one <see cref="AlarmInfo"/> per
/// active notification.
/// <para>
/// Multi-output: several server alerts at once (e.g. depth + anchor) all
/// reach the banner stack, not only the most severe one.
/// </para>
/// <para>
/// Title derivation tries to map well-known path prefixes to short
/// uppercase labels (DEPTH, ANCHOR, MOB, COLLISION, ...). Unknown
/// paths fall back to the leaf segment uppercased; the helm sees
/// the message body either way.
/// </para>
/// </summary>
public sealed class ServerNotificationsAlarmRule : IAlarmRule
{
    private readonly ServerNotificationStore _store;
    private readonly INotificationsApi _api;
    private readonly IPublishedAlarmTracker _publishedTracker;
    private readonly NotificationActionMonitor _monitor;

    public ServerNotificationsAlarmRule(ServerNotificationStore store,
        INotificationsApi api,
        IPublishedAlarmTracker publishedTracker,
        NotificationActionMonitor monitor)
    {
        _store = store;
        _api = api;
        _publishedTracker = publishedTracker;
        _monitor = monitor;
    }

    /// <summary>Rule-level id. Individual alarms carry the id of the
    /// local rule they correspond to (see <see cref="NotificationText.DeriveRuleId"/>), so
    /// the manager filters disabled sources per alarm, not per rule.</summary>
    public AlarmRuleId Id => AlarmRuleId.ServerNotification;

    public int Priority => AlarmPriorities.ServerNotification;

    /// <summary>Server clears notifications by setting state=normal or
    /// publishing null; the store removes the entry. Letting AlarmManager
    /// auto-drop the stack entry mirrors that lifecycle without needing
    /// a side-channel ClearByKey.</summary>
    public bool AutoClear => true;

    public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx)
    {
        var active = _store.ActiveView;
        var shadowed = CollisionPathsShadowedByPlugin(active, ctx);
        // Other plugins' CPA alarms and the ones other plotters share for a
        // tracked boat, one per boat (the manager keys alarms by rule and
        // boat, so a second would overwrite the first).
        Dictionary<string, (AlarmInfo Alarm, string Key)>? otherCpa = null;
        foreach (var n in active)
        {
            // Another plugin's CPA alarm on the Collision Alerts plugin's
            // paths (SK Derived Data): shown as CPA, keyed by its boat.
            if (ClosestApproachPublishers.IsOtherPublisherKey(n.Path))
            {
                if (n.HiddenByAcknowledge) continue;
                string targetKey = OtherServerCpaTargetKey(n);
                if (ctx.SnoozeHolds(n, targetKey)) continue;
                var vessel = ctx.VesselAt(targetKey);
                if (ctx.BuddyHolds(n, vessel)) continue;
                KeepWorst(ref otherCpa, BuildOtherServerCpa(n, targetKey, vessel, _api, _monitor), n.Path);
                continue;
            }
            // Honour the helm's snooze. The TargetKey is the path
            // (see BuildAlarmInfo), so snoozing
            // notifications.environment.depth.belowSurface silences
            // that one path while leaving sibling depth notifications
            // visible. Without this skip the rule re-asserts the
            // alarm on every Evaluate tick and the snooze is a no-op
            // for server-emitted alarms.
            // Another plotter's CPA alarm for a tracked boat is that boat's:
            // one snooze covers it with the other CPA sources.
            var boat = SharedCpaBoat(n.Path, ctx);
            if (ctx.SnoozeHolds(n, boat?.Context ?? n.Path)) continue;
            // Acknowledged on some plotter at this severity: handled.
            if (n.HiddenByAcknowledge) continue;
            // Skip our own publication echoes. AlarmPublisher POSTs
            // locally-emitted alarms to the SK server so other
            // plotters see them; the same delta loops back to us via
            // the WS feed and lands here. Surfacing it would render
            // the same alarm twice in the banner stack - once from
            // the originating client rule, once from the bridge.
            if (_publishedTracker.IsOwnedPath(n.Path)) continue;
            // The Collision Alerts plugin's per-target alarms have their
            // own rule, which shows them in the CPA format.
            if (CollisionAlertPaths.Owns(n.Path)) continue;
            // Another plotter's own CPA alarm for a boat the plugin is
            // alarming on right here: the same boat twice.
            // An emergency is shadowed by an emergency only: the banner that
            // stays must be as hard to silence.
            if (shadowed is not null && shadowed.TryGetValue(n.Path, out var plugin)
                && plugin.Severity >= n.Severity && (plugin.Emergency || !n.IsEmergency)) continue;
            // The other plotter doesn't know the buddies of this one.
            if (ctx.BuddyHolds(n, boat)) continue;
            var alarm = BuildAlarmInfo(n, _api, _monitor);
            if (boat is null)
            {
                yield return alarm;
                continue;
            }
            // A tracked boat's is a CPA alarm like any other: one banner,
            // mute and dismiss for the boat whichever source raised it.
            KeepWorst(ref otherCpa, alarm with
            {
                RuleId = AlarmRuleId.OtherServerCpa,
                Title = "CPA",
                TargetKey = boat.Context,
                TargetLabel = AisVesselPresentation.NameOf(boat) ?? "vessel",
            }, n.Path);
        }
        if (otherCpa is null) yield break;
        foreach (var (alarm, _) in otherCpa.Values) yield return alarm;
    }

    private static void KeepWorst(ref Dictionary<string, (AlarmInfo Alarm, string Key)>? byBoat,
        AlarmInfo alarm, string storeKey)
    {
        byBoat ??= new Dictionary<string, (AlarmInfo, string)>(StringComparer.Ordinal);
        if (!byBoat.TryGetValue(alarm.TargetKey!, out var held) || Outranks(alarm, storeKey, held.Alarm, held.Key))
            byBoat[alarm.TargetKey!] = (alarm, storeKey);
    }

    /// <summary>The tracked boat whose CPA alarm another plotter shares at
    /// <paramref name="path"/> (<see cref="CpaAlarmRule.PublishPathFor"/>);
    /// null for any other path.</summary>
    private static AisVessel? SharedCpaBoat(string path, AlarmEvaluationContext ctx)
    {
        if (!path.StartsWith(CpaAlarmRule.PublishPrefix, StringComparison.Ordinal)) return null;
        var published = path.AsSpan(CpaAlarmRule.PublishPrefix.Length);
        foreach (var v in ctx.Vessels)
        {
            if (CpaAlarmRule.IsPublishSuffixOf(published, v.Context)) return v;
        }
        return null;
    }

    /// <summary>Which of two publishers' CPA alarms on one boat shows: the
    /// more severe, then an emergency, on a tie the lower store key (a
    /// plugin's before a shared one), so the choice does not depend on the
    /// order the store lists them in.</summary>
    private static bool Outranks(AlarmInfo a, string aKey, AlarmInfo b, string bKey)
        => a.Severity != b.Severity ? a.Severity > b.Severity
            : a.IsLifeSafety != b.IsLifeSafety ? a.IsLifeSafety
            : string.CompareOrdinal(aKey, bKey) < 0;

    /// <summary>
    /// The <c>notifications.security.collision.&lt;target&gt;</c> paths
    /// an OnaPlotter build that predates the Collision Alerts plugin
    /// support (on another device aboard) would publish for the targets
    /// the plugin is alarming on and this plotter is showing: not hidden
    /// by an acknowledge, not snoozed, not a buddy's, and the plugin's
    /// alarms not switched off here; each with the plugin's severity and whether it
    /// is an emergency, since a bridged alarm more severe than the plugin's
    /// still shows. Null when there are none. Fail-open: anything less than a
    /// showing plugin alarm at least as severe leaves the bridged alarm
    /// alone.
    /// <code>
    /// showing ...closestApproach.urn:mrn:imo:mmsi:211234567
    ///   -> notifications.security.collision.urn_mrn_imo_mmsi_211234567
    /// </code>
    /// </summary>
    internal static Dictionary<string, (AlarmSeverity Severity, bool Emergency)>? CollisionPathsShadowedByPlugin(
        ServerNotificationStore.ActiveEntries active, AlarmEvaluationContext ctx)
    {
        Dictionary<string, (AlarmSeverity Severity, bool Emergency)>? shadowed = null;
        foreach (var n in active)
        {
            if (!CollisionAlertPaths.Owns(n.Path) || n.HiddenByAcknowledge) continue;
            string key = CollisionAlertPaths.TargetKeyOf(n);
            if (ctx.SnoozeHolds(n, key) || ctx.BuddyHolds(n, ctx.VesselAt(key))) continue;
            shadowed ??= new Dictionary<string, (AlarmSeverity, bool)>(StringComparer.Ordinal);
            string path = CpaAlarmRule.PublishPathFor(key);
            shadowed.TryGetValue(path, out var prior);
            shadowed[path] = (n.Severity > prior.Severity ? n.Severity : prior.Severity,
                prior.Emergency || n.IsEmergency);
        }
        if (shadowed is not null && AlarmRuleId.CollisionAlerts.IsDisabledIn(ctx.Settings.DisabledAlarmRules))
            return null;
        return shadowed;
    }

    /// <summary>
    /// A CPA alarm another server plugin raised on the Collision Alerts
    /// plugin's paths (SK Derived Data:
    /// <c>{state, message: "Crossing vessel ALPHA 2.51 m away in 1.56  minutes",
    /// other: "vessels.urn:mrn:imo:mmsi:211234567"}</c>). Titled CPA and
    /// keyed by its boat like <see cref="CpaAlarmRule"/>, so the per-vessel
    /// snooze and the CPA dismiss cooldown cover it with the other CPA
    /// sources; its own text, with any raw URN made readable. It never
    /// covers a target: the local rule keeps judging the boat, and
    /// <c>AlarmManager</c> shows one CPA banner per boat.
    /// </summary>
    internal static AlarmInfo BuildOtherServerCpa(ServerNotification n, string targetKey,
        AisVessel? vessel, INotificationsApi api, NotificationActionMonitor monitor)
    {
        string name = AisVesselPresentation.NameOf(vessel)
            ?? (Mmsi.Of(targetKey) is { } mmsi ? $"MMSI {mmsi}" : null)
            ?? "vessel";
        // Led by the publisher: the numbers are its own, not this
        // plotter's or the Collision Alerts plugin's.
        string text = string.IsNullOrEmpty(n.Message)
            ? $"{name}: collision risk"
            : NotificationText.SanitiseUrnMmsi(n.Message);
        string message = $"{ClosestApproachPublishers.DisplayName(n.Source)}: {text}";
        return new AlarmInfo(
            RuleId: AlarmRuleId.OtherServerCpa,
            Title: "CPA",
            Message: message,
            Severity: n.Severity,
            TargetKey: targetKey,
            TargetLabel: name,
            Snoozeable: !n.IsEmergency,
            Acknowledger: SignalKNotificationAcknowledger.For(n, api, monitor),
            Audible: IsAudible(n),
            Muteable: !n.IsEmergency);
    }

    /// <summary>This plotter's key for the boat of another plugin's CPA
    /// alarm: its <c>other</c> field, else the target id in its path, as for
    /// the Collision Alerts plugin's (<see cref="CollisionAlertPaths.LocalTargetKey"/>).</summary>
    internal static string OtherServerCpaTargetKey(ServerNotification n)
        => CollisionAlertPaths.LocalTargetKey(
            n.TargetRef ?? CollisionAlertPaths.TargetRefFromPath(ClosestApproachPublishers.PathOfOtherPublisherKey(n.Path)));

    /// <summary>Builds the banner-facing AlarmInfo. The path becomes
    /// the <see cref="AlarmInfo.TargetKey"/> (<see cref="CheckMany"/> keys a
    /// tracked boat's shared CPA alarm by the boat instead) so two notifications under
    /// the same Title (DEPTH at belowTransducer + DEPTH at belowSurface)
    /// dedup as separate entries rather than overwriting each other.
    /// V2 server-side ack flows through here too: when the server
    /// supplied an id and <c>status.canAcknowledge</c> is true, an
    /// <see cref="SignalKNotificationAcknowledger"/> is attached so
    /// <c>AlarmManager.DismissAsync</c> can trigger the cross-plotter
    /// ack POST. On pre-v2.21 servers (no id) the
    /// <see cref="AlarmInfo.Acknowledger"/> field stays null and dismiss
    /// falls back to local-only. The same applies once the server has
    /// answered 501 (management off): dismiss and mute stay local
    /// instead of failing on every tap.</summary>
    internal static AlarmInfo BuildAlarmInfo(ServerNotification n, INotificationsApi api,
        NotificationActionMonitor monitor)
    {
        // Skip building the default message when the upstream
        // notification already carried a message (the typical case for
        // OnaPlotter-published alarms and for plugins that populate
        // value.message). Only fall back to the humanised path tail
        // when there's no server-supplied text.
        string title;
        string message;
        if (!string.IsNullOrEmpty(n.Message))
        {
            title = NotificationText.DeriveTitle(n.Path);
            message = n.Message;
        }
        else
        {
            (title, message) = NotificationText.DeriveTitleAndDefault(n.Path);
        }
        // SignalK vessel contexts come through the path as
        // urn_mrn_imo_mmsi_<digits> (the v2 publisher's
        // NotificationPaths.ForTarget scrubs colons to underscores so the
        // suffix can't extend the path namespace). The humanised
        // default-message fallback or a server-published message
        // that re-uses the same id leaves that URN fragment in the
        // banner; rewrite to "MMSI <digits>" so the helm reads a
        // recognisable identifier instead of a 30-char garbage id.
        message = NotificationText.SanitiseUrnMmsi(message);
        var ack = SignalKNotificationAcknowledger.For(n, api, monitor);
        string? place = AlarmPlace.For(message, n.Location);
        return new AlarmInfo(
            RuleId: NotificationText.DeriveRuleId(n.Path),
            Title: title,
            Message: message,
            Severity: n.Severity,
            TargetKey: n.Path,
            // Only the place tells two like devices apart; without one their
            // labels are the same.
            TargetLabel: place is null ? title : $"{title} · {place}",
            // The snooze of a noisy plugin's path stays on this plotter:
            // nothing goes back to the server.
            Snoozeable: !n.IsEmergency,
            Acknowledger: ack,
            Audible: IsAudible(n),
            Muteable: !n.IsEmergency,
            Place: place);
    }

    /// <summary>Whether this plotter should sound the notification.
    /// signalk-server drops <c>sound</c> from <c>method</c> once any
    /// plotter silences or acknowledges it, and plugins can raise
    /// visual-only alerts; both are honoured so every plotter's speaker
    /// follows the server. A missing method array counts as audible.
    /// Emergency notifications always sound: the server never silences
    /// them, and a stray flag from a misbehaving plugin must not quiet
    /// an MOB.</summary>
    internal static bool IsAudible(ServerNotification n)
    {
        if (n.IsEmergency) return true;
        if (n.Status is { Silenced: true }) return false;
        return n.MethodIncludesSound ?? true;
    }
}

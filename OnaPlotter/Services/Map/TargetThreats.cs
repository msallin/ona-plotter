using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>One target as the chart and the vessel list rate it.</summary>
/// <param name="Band">The band to show.</param>
/// <param name="Passage">The encounter behind the CPA figures; null when there
/// is none, or it can't be told.</param>
/// <param name="From">Where the target is now (dead-reckoned), which is where
/// <paramref name="Passage"/> starts; null without one.</param>
/// <param name="SnoozedUntil">When the helm's snooze of the target ends; null
/// when it is not snoozed.</param>
/// <param name="Snoozable">Whether the helm has something to snooze.</param>
/// <param name="Colregs">The encounter's name and own duty, for a target in a
/// band only: the rules are about boats that meet.</param>
public readonly record struct TargetThreat(
    Cpa.Threat Band, Cpa.Passage? Passage, AisDeadReckoning.Position? From,
    DateTime? SnoozedUntil, bool Snoozable, Colregs.Result? Colregs);

/// <summary>
/// Rates the targets for the chart and the vessel list, so both show for a
/// target what the banner says of it. The band follows whichever source raises
/// the target's CPA alarm:
/// <list type="bullet">
/// <item><description>The local judgement (<see cref="ICpaThreatEvaluator"/>),
/// while <see cref="CpaAlarmRule"/> raises its alarms from it. For a target the
/// Collision Alerts plugin covers
/// (<see cref="ICollisionAlertSource.CoversTarget"/>) the rule raises none, and
/// the local judgement stops at a warning.</description></item>
/// <item><description>A showing CPA alarm of the server, whatever the local
/// judgement: of Collision Alerts, of another publisher on its paths (SK Derived
/// Data), or one another plotter shares
/// (<see cref="CpaAlarmRule.PublishPathFor"/>).</description></item>
/// </list>
/// A buddy's server alarms count only in an emergency, as in the banner
/// (<see cref="AlarmEvaluationContext.BuddyHolds"/>).
/// A target the helm snoozed raises no banner. It stays visible as a warning,
/// since the geometry has not changed, but shows no red. The same goes while
/// a dismiss holds its alarm down (<see cref="ICpaDismissals"/>). Only an
/// emergency of the server comes through either.
/// </summary>
public sealed class TargetThreats
{
    private readonly ICpaThreatEvaluator _evaluator;
    private readonly ICollisionAlertSource _collisionSource;
    private readonly ServerNotificationStore _notifications;
    private readonly ISnoozeLedger _snoozes;
    private readonly ICpaDismissals _dismissals;
    private readonly IPublishedAlarmTracker _published;

    /// <summary>What the server's showing CPA alarms say of one target.</summary>
    private readonly record struct ServerAlarm(Cpa.Threat Band, bool Emergency);

    private readonly Dictionary<string, ServerAlarm> _serverAlarms = new(StringComparer.Ordinal);
    // Shared alarms name their boat by the path only, so they are matched
    // per target rather than looked up.
    private readonly List<(string Path, ServerAlarm Alarm)> _sharedAlarms = [];
    private readonly Func<AisVessel, bool> _hasServerAlarm;

    public TargetThreats(ICpaThreatEvaluator evaluator, ICollisionAlertSource collisionSource,
        ServerNotificationStore notifications, ISnoozeLedger snoozes, IPublishedAlarmTracker published,
        ICpaDismissals dismissals)
    {
        _evaluator = evaluator;
        _collisionSource = collisionSource;
        _notifications = notifications;
        _snoozes = snoozes;
        _published = published;
        _dismissals = dismissals;
        _hasServerAlarm = v => ServerAlarmOf(v).Band != Cpa.Threat.None;
    }

    /// <summary>What the ratings depend on besides the targets, the time and
    /// own position and motion. A view that keeps its output compares them:
    /// equal ones rate the same.</summary>
    public readonly record struct Inputs(
        CpaZones.ZoneSet Zones, Colregs.VesselType OwnVesselType,
        bool HarborMode, bool CpaOff, bool OwnLost,
        bool CollisionAlertsOff, bool UseCollisionAlerts, CollisionAlertsQuiet Quiet,
        int NotificationsVersion, int SnoozeVersion, int DismissVersion,
        bool OwnCogApproximate, bool AnchorActive, double? AnchorMaxRadius);

    /// <summary>The <see cref="Inputs"/> as they are now.</summary>
    public Inputs InputsOf(NavigationData own, IAppSettings settings) => new(
        settings.CpaZoneSet, settings.OwnVesselType,
        settings.HarborMode, IsOff(AlarmRuleId.Cpa, settings), own.IsFixOrMotionLost,
        IsOff(AlarmRuleId.CollisionAlerts, settings), _collisionSource.Enabled, _collisionSource.Quiet,
        _notifications.Version, _snoozes.SnoozeVersion, _dismissals.DismissVersion,
        own.CourseOverGroundIsApproximate, own.AnchorActive, own.AnchorMaxRadius);

    /// <summary>Takes what is the same for every target, and the server's
    /// alarms as they are now. Judge the targets before the next call: it
    /// replaces the alarms.</summary>
    public Tick Begin(NavigationData own, IAppSettings settings, DateTime now)
    {
        FillServerAlarms(settings);
        return new Tick(this, own, settings, now);
    }

    /// <summary>Forgets what was held for targets no longer in
    /// <paramref name="vessels"/>.</summary>
    public void Cleanup(IReadOnlyCollection<AisVessel> vessels) => _evaluator.Cleanup(vessels);

    private static bool IsOff(AlarmRuleId rule, IAppSettings settings) =>
        rule.IsDisabledIn(settings.DisabledAlarmRules);

    /// <summary>The Collision Alerts plugin's alarms are left out while they
    /// are switched off here, since the banner then shows none of them either.
    /// Another plugin's always show.</summary>
    private void FillServerAlarms(IAppSettings settings)
    {
        _serverAlarms.Clear();
        _sharedAlarms.Clear();
        if (_notifications.Count == 0) return;
        bool collisionAlertsOff = IsOff(AlarmRuleId.CollisionAlerts, settings);
        foreach (var n in _notifications.ActiveView)
        {
            // The banner shows nothing for it.
            if (n.HiddenByAcknowledge) continue;
            var alarm = new ServerAlarm(
                n.Severity == AlarmSeverity.Danger ? Cpa.Threat.Alarm : Cpa.Threat.Warn, n.IsEmergency);
            if (n.Path.StartsWith(CpaAlarmRule.PublishPrefix, StringComparison.Ordinal))
            {
                // Our own publication is the local judgement's echo.
                if (_published.IsOwnedPath(n.Path)) continue;
                // A snooze of the path holds this alarm's banner, not the
                // boat's others: it counts as a warning. A snooze of the boat
                // is taken below, as for every source.
                if (!n.IsEmergency && _snoozes.IsSnoozed(n.Path)) alarm = alarm with { Band = Cpa.Threat.Warn };
                _sharedAlarms.Add((n.Path, alarm));
                continue;
            }
            string key;
            if (CollisionAlertPaths.Owns(n.Path))
            {
                if (collisionAlertsOff) continue;
                key = CollisionAlertPaths.TargetKeyOf(n);
            }
            else if (ClosestApproachPublishers.IsOtherPublisherKey(n.Path))
            {
                key = ServerNotificationsAlarmRule.OtherServerCpaTargetKey(n);
            }
            else
            {
                continue;
            }
            _serverAlarms.TryGetValue(key, out var other);
            _serverAlarms[key] = Merge(other, alarm);
        }
    }

    private static ServerAlarm Merge(ServerAlarm a, ServerAlarm b) =>
        new(Higher(a.Band, b.Band), a.Emergency || b.Emergency);

    /// <summary>The server's alarms on <paramref name="v"/> as the banner
    /// shows them: a buddy's only in an emergency.</summary>
    private ServerAlarm ServerAlarmOf(AisVessel v)
    {
        _serverAlarms.TryGetValue(v.Context, out var alarm);
        foreach (var (path, shared) in _sharedAlarms)
        {
            if (CpaAlarmRule.IsPublishSuffixOf(path.AsSpan(CpaAlarmRule.PublishPrefix.Length), v.Context))
                alarm = Merge(alarm, shared);
        }
        return !v.IsBuddy || alarm.Emergency ? alarm : default;
    }

    private static Cpa.Threat Higher(Cpa.Threat a, Cpa.Threat b) => a > b ? a : b;

    /// <summary>The ratings of one instant (<see cref="Begin"/>).</summary>
    public readonly struct Tick
    {
        private readonly TargetThreats _threats;
        private readonly NavigationData _ownship;
        private readonly IAppSettings _settings;
        private readonly DateTime _now;
        private readonly bool _localOff;

        internal Tick(TargetThreats threats, NavigationData ownship, IAppSettings settings, DateTime now)
        {
            _threats = threats;
            _ownship = ownship;
            _settings = settings;
            _now = now;
            _localOff = settings.HarborMode || IsOff(AlarmRuleId.Cpa, settings);
            Own = ownship.IsFixOrMotionLost ? null : CpaOwnState.From(ownship, settings.CpaZoneSet);
        }

        /// <summary>Own state as the alarm rule judges with it; null when
        /// there is none to judge with, or it is lost: live targets would be
        /// compared with where the boat was.</summary>
        public CpaOwnState? Own { get; }

        /// <summary>Whether a server alarm shows for a target; null when none
        /// shows for any.</summary>
        public Func<AisVessel, bool>? HasServerAlarm =>
            _threats._serverAlarms.Count == 0 && _threats._sharedAlarms.Count == 0
                ? null : _threats._hasServerAlarm;

        /// <summary>Rates one target.</summary>
        public TargetThreat Judge(AisVessel v)
        {
            var local = Local(v);
            // A buddy never raises a local alarm, so there is nothing of it
            // to snooze.
            DateTime? snoozedUntil = v.IsBuddy ? null : _threats._snoozes.SnoozedUntil(v.Context);
            var server = _threats.ServerAlarmOf(v);
            var band = Higher(local.Threat, server.Band);
            if (band == Cpa.Threat.Alarm && !Alarms(v, server, snoozedUntil is not null))
                band = Cpa.Threat.Warn;
            Colregs.Result? colregs = band != Cpa.Threat.None
                && (local.From ?? AisDeadReckoning.PositionAt(v, _now)) is { } at
                    ? EncounterColregs.Of(_threats._evaluator, _ownship, _settings, v, at, _now)
                    : null;
            return new TargetThreat(band, local.Passage, local.From, snoozedUntil,
                Snoozable: band != Cpa.Threat.None && !v.IsBuddy && snoozedUntil is null && !server.Emergency,
                colregs);
        }

        /// <summary>Whether a source raises the alarm a target in the alarm
        /// band has: the server, or else the local judgement, which gave that
        /// band then and leaves the plugin's targets to it.</summary>
        private bool Alarms(AisVessel v, ServerAlarm server, bool snoozed) =>
            server.Emergency
            || !snoozed && !_threats._dismissals.IsCpaDismissed(v.Context)
                && (server.Band == Cpa.Threat.Alarm || !_threats._collisionSource.CoversTarget(v, _now));

        /// <summary>The local judgement: without a band in Harbour mode or with
        /// the CPA switch off, where the figures stay, and none at all without
        /// <see cref="Own"/>.</summary>
        private CpaAssessment Local(AisVessel v) =>
            Own is not { } own ? default
            : _localOff ? CpaThreatEvaluator.Project(v, own, _now)
            : _threats._evaluator.Assess(v, own, _now);
    }
}

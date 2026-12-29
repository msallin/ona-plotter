using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Alarms;

/// <summary>How the server's Collision Alerts plugin looks from here.
/// Display only: alarm coverage is decided per target by
/// <see cref="ICollisionAlertSource.CoversTarget"/>, never by this.</summary>
public enum CollisionAlertsPresence
{
    /// <summary>Nothing from the plugin was seen on this connection, or there
    /// is none.</summary>
    Absent,
    /// <summary>The plugin is installed but reported nothing recently: no
    /// traffic in range, or stopped.</summary>
    Stale,
    /// <summary>The plugin is reporting targets (or its status heartbeat
    /// is fresh).</summary>
    Active,
    /// <summary>The plugin says it raises no alarms right now
    /// (<see cref="ICollisionAlertSource.Quiet"/>); this plotter's CPA
    /// alarm covers every target meanwhile.</summary>
    Quiet,
}

/// <summary>
/// Decides which targets the server's Signal K Collision Alerts plugin is
/// judging, so the local CPA rule leaves exactly those to the plugin's
/// alarms. Per target and fail-open: the local rule keeps a target unless
/// this is sure the plugin is watching it and would alarm if needed.
/// </summary>
public interface ICollisionAlertSource
{
    /// <summary>The helm's "Use the server's Collision Alerts plugin"
    /// setting.</summary>
    bool Enabled { get; }

    /// <summary>True when the plugin's alarms stand in for the local CPA
    /// rule on <paramref name="vessel"/> at <paramref name="now"/>.</summary>
    bool CoversTarget(AisVessel vessel, DateTime now);

    /// <summary>Whether the plugin looks installed and at work, for the
    /// Settings status line.</summary>
    CollisionAlertsPresence Presence { get; }

    /// <summary>Why the plugin raises no alarms right now, as far as this
    /// plotter can tell; <see cref="CollisionAlertsQuiet.None"/> otherwise.</summary>
    CollisionAlertsQuiet Quiet { get; }

    /// <summary>True when <see cref="Quiet"/> comes from a status heartbeat
    /// that is no longer fresh: the reason is the last one reported, not
    /// necessarily the current one. False for a pause read from
    /// <c>navigation.collisionAlerts.paused</c>.</summary>
    bool QuietIsStale { get; }

    /// <summary>The name of another server plugin raising CPA alarms on
    /// the plugin's paths (<see cref="ClosestApproachPublishers.DisplayName"/>:
    /// "SK Derived Data") within the last
    /// <see cref="CollisionAlertSource.OtherPublisherMemory"/>, for the
    /// Settings line; null when none did. Those alarms show, but never
    /// stand in for the local CPA rule.</summary>
    string? OtherCpaPublisher { get; }
}

/// <summary>
/// Default <see cref="ICollisionAlertSource"/>. With the setting on, the
/// plugin's CPA alarms not switched off here and the connection up, a
/// target is covered when:
/// <list type="bullet">
/// <item>the plugin holds a notification on it: a showing one, or one
/// acknowledged less than <see cref="AcknowledgedCoverage"/> ago (the
/// plugin re-raises if it gets worse; after that the local rule takes the
/// boat back, since an acknowledge from any app would otherwise leave it
/// unwatched until the plugin clears it); or</item>
/// <item>it reported the target's closest approach recently and has held
/// no notification on any target for <see cref="PluginQuietBeforeBareCoverage"/>.
/// The plugin alarms on at most a few boats at once and holds back a
/// warning that had to make room for a more urgent one for up to 2 min,
/// so while it raises anything, and for a while after, the boats it
/// reports without alarming go back to the local rule: more local alarms
/// in busy waters, never fewer.</item>
/// </list>
/// <para>No target is covered while the plugin is paused or otherwise
/// quiet, or while its status heartbeat (when it sends one) is stale or
/// says it is not evaluating.</para>
/// <para>Only the plugin's own data counts, and only once it has shown
/// itself on this connection (<see cref="NavigationData.CollisionAlertsSeen"/>,
/// its pause flag from its own <c>$source</c>): SK Derived Data publishes
/// the same <c>navigation.closestApproach</c> and notification paths for
/// every vessel, and taking it for the plugin would silence the local
/// rule with nothing standing in. The delta handlers keep other
/// publishers' data out of <see cref="AisVessel.ServerCpaUpdatedUtc"/>
/// and off the plugin's notification paths
/// (<see cref="ClosestApproachPublishers"/>).</para>
/// </summary>
public sealed class CollisionAlertSource : ICollisionAlertSource
{
    /// <summary>Shortest time one closest-approach report covers a target:
    /// four of the plugin's default 10 s refreshes, so a dropped delta or
    /// two does not flap the target between the two sources.</summary>
    public static readonly TimeSpan CoverageWindow = TimeSpan.FromSeconds(45);

    /// <summary>Shortest age past which a status heartbeat (sent at least
    /// every 30 s) means the plugin stopped.</summary>
    public static readonly TimeSpan StatusFreshWindow = TimeSpan.FromSeconds(90);

    /// <summary>Longest refresh gap the windows stretch to: three of them
    /// (3 min) is as long as a target may stay with a plugin that has gone
    /// quiet. Covers a plugin set to evaluate once a minute.</summary>
    public static readonly TimeSpan MaxObservedGap = TimeSpan.FromSeconds(60);

    /// <summary>How long an acknowledged plugin alarm still covers its
    /// target: the CPA dismiss cooldown, during which a dismiss on this
    /// plotter keeps the local rule down for the boat anyway.</summary>
    public static readonly TimeSpan AcknowledgedCoverage = TimeSpan.FromSeconds(AlarmManager.CpaDismissCooldownSeconds);

    /// <summary>How long the plugin must have held no notification at all
    /// before a bare closest-approach report covers a target: longer than
    /// the 2 min it holds back a displaced warning.</summary>
    public static readonly TimeSpan PluginQuietBeforeBareCoverage = TimeSpan.FromSeconds(150);

    /// <summary>How long another plugin's CPA alarm keeps
    /// <see cref="OtherCpaPublisher"/> set after it was last raised, changed
    /// or cleared. SK Derived Data re-sends an active alarm every few
    /// seconds.</summary>
    public static readonly TimeSpan OtherPublisherMemory = TimeSpan.FromMinutes(10);

    private readonly IAlarmThresholds _settings;
    private readonly NavigationData _data;
    private readonly AisStore _ais;
    private readonly ServerNotificationStore _notifications;
    private readonly ISignalkClient _client;
    private readonly TimeProvider _time;

    /// <summary>Last instant the store held a plugin notification (armed,
    /// changed or cleared, or seen at a check).</summary>
    private DateTime? _lastPluginNotificationUtc;

    /// <summary>Last other publisher of a CPA alarm on the plugin's paths,
    /// and when it last raised, changed or cleared one.</summary>
    private string? _otherPublisher;
    private DateTime _otherPublisherSeenUtc;

    public CollisionAlertSource(IAppSettings settings, NavigationData data, AisStore ais,
        ServerNotificationStore notifications, ISignalkClient client, TimeProvider time)
    {
        _settings = settings;
        _data = data;
        _ais = ais;
        _notifications = notifications;
        _client = client;
        _time = time;
        // Singleton for the app's lifetime, like the store: no unsubscribe.
        _notifications.OnPathChanged += OnNotificationChanged;
        _client.OnConnectionChanged += OnConnectionChanged;
    }

    /// <summary>The store is emptied without events on disconnect; what
    /// another publisher raised before says nothing about the next
    /// connection's server.</summary>
    private void OnConnectionChanged()
    {
        if (_client.IsConnected) return;
        _otherPublisher = null;
        _otherPublisherSeenUtc = default;
    }

    private void OnNotificationChanged(string path)
    {
        if (CollisionAlertsAlarmRule.Owns(path))
        {
            _lastPluginNotificationUtc = _time.GetUtcNow().UtcDateTime;
        }
        else if (ClosestApproachPublishers.IsOtherPublisherKey(path))
        {
            if (_notifications.TryGet(path, out var other)) _otherPublisher = other.Source;
            _otherPublisherSeenUtc = _time.GetUtcNow().UtcDateTime;
        }
    }

    public string? OtherCpaPublisher
    {
        get
        {
            if (_otherPublisherSeenUtc == default) return null;
            var age = _time.GetUtcNow().UtcDateTime - _otherPublisherSeenUtc;
            return age >= TimeSpan.Zero && age <= OtherPublisherMemory
                ? ClosestApproachPublishers.DisplayName(_otherPublisher)
                : null;
        }
    }

    public bool Enabled => _settings.UseServerCollisionAlerts;

    public bool CoversTarget(AisVessel vessel, DateTime now)
    {
        if (!Enabled || !_client.IsConnected) return false;
        // No proof the plugin itself is on this server: whatever looks like
        // its data comes from someone else.
        if (!_data.CollisionAlertsSeen) return false;
        // The plugin's alarms are switched off on this plotter: nothing
        // would show for a covered boat.
        if (AlarmRuleId.CollisionAlerts.IsDisabledIn(_settings.DisabledAlarmRules)) return false;
        if (Quiet != CollisionAlertsQuiet.None) return false;
        if (_data.CollisionAlertsStatus is { } status && !IsEvaluating(status, now)) return false;
        if (PluginPathFor(vessel.Context) is { } path && _notifications.TryGet(path, out var own))
        {
            if (!own.HiddenByAcknowledge) return true;
            if (IsWithin(_notifications.HiddenSinceUtc(path), now, AcknowledgedCoverage)) return true;
        }
        if (_notifications.AnyWithPrefix(CollisionAlertData.NotificationPathPrefix))
        {
            _lastPluginNotificationUtc = now;
            return false;
        }
        if (_lastPluginNotificationUtc is { } last && now - last < PluginQuietBeforeBareCoverage) return false;
        return IsWithin(vessel.ServerCpaUpdatedUtc, now, Window(CoverageWindow, vessel.ServerCpaRefreshGap));
    }

    public CollisionAlertsQuiet Quiet
    {
        get
        {
            if (_data.CollisionAlertsPaused == 1) return CollisionAlertsQuiet.Paused;
            return _data.CollisionAlertsStatus?.Quiet ?? CollisionAlertsQuiet.None;
        }
    }

    public bool QuietIsStale
    {
        get
        {
            if (_data.CollisionAlertsPaused == 1) return false;
            if (_data.CollisionAlertsStatus is not { Quiet: not CollisionAlertsQuiet.None } status) return false;
            var now = _time.GetUtcNow().UtcDateTime;
            return !IsWithin(status.ReceivedUtc, now, Window(StatusFreshWindow, _data.CollisionAlertsStatusGap));
        }
    }

    public CollisionAlertsPresence Presence
    {
        get
        {
            var now = _time.GetUtcNow().UtcDateTime;
            if (Quiet != CollisionAlertsQuiet.None) return CollisionAlertsPresence.Quiet;
            if (_data.CollisionAlertsStatus is { } status)
                return IsEvaluating(status, now) ? CollisionAlertsPresence.Active : CollisionAlertsPresence.Stale;
            if (_notifications.AnyWithPrefix(CollisionAlertData.NotificationPathPrefix) || HasRecentApproach(now))
                return CollisionAlertsPresence.Active;
            return _data.CollisionAlertsPaused is not null
                ? CollisionAlertsPresence.Stale
                : CollisionAlertsPresence.Absent;
        }
    }

    private bool IsEvaluating(CollisionAlertsStatus status, DateTime now)
        => status.Evaluating
           && IsWithin(status.ReceivedUtc, now, Window(StatusFreshWindow, _data.CollisionAlertsStatusGap));

    /// <summary>The longer of <paramref name="floor"/> and three observed
    /// refresh gaps (each capped at <see cref="MaxObservedGap"/>), so a
    /// plugin set to evaluate less often than the default doesn't flap.</summary>
    private static TimeSpan Window(TimeSpan floor, TimeSpan? observedGap)
    {
        if (observedGap is not { } gap) return floor;
        var stretched = 3 * (gap < MaxObservedGap ? gap : MaxObservedGap);
        return stretched > floor ? stretched : floor;
    }

    /// <summary>True for an instant no older than <paramref name="window"/>
    /// and not in the future: a clock that stepped back makes nothing
    /// fresh.</summary>
    private static bool IsWithin(DateTime? at, DateTime now, TimeSpan window)
    {
        if (at is not { } t) return false;
        var age = now - t;
        return age >= TimeSpan.Zero && age <= window;
    }

    private bool HasRecentApproach(DateTime now)
    {
        foreach (var v in _ais.GetVessels())
        {
            if (IsWithin(v.ServerCpaUpdatedUtc, now, Window(CoverageWindow, v.ServerCpaRefreshGap))) return true;
        }
        return false;
    }

    /// <summary>
    /// The plugin's notification path for one of this plotter's targets,
    /// or null when there is no reliable one. Vessels are keyed by their
    /// vessel key, colons kept; a Mayara ARPA target
    /// (<c>radars.&lt;rid&gt;.targets.&lt;n&gt;</c>, here
    /// <c>radar.&lt;rid&gt;.&lt;n&gt;</c>) is <c>targets.radar:&lt;rid&gt;-&lt;n&gt;</c>
    /// to the plugin, as the Mayara plugin publishes it:
    /// <code>
    /// vessels.urn:mrn:imo:mmsi:211234567 -> ...closestApproach.urn:mrn:imo:mmsi:211234567
    /// radar.nav1034A.17                  -> ...closestApproach.radar:nav1034A-17
    /// radar.192.168.1.42.17              -> null (Mayara's ids have no dots)
    /// </code>
    /// </summary>
    internal static string? PluginPathFor(string context)
    {
        const string vesselsPrefix = "vessels.";
        if (context.StartsWith(vesselsPrefix, StringComparison.Ordinal))
            return string.Concat(CollisionAlertData.NotificationPathPrefix, context.AsSpan(vesselsPrefix.Length));
        if (RadarTargetIds.FromRadarContext(context) is { } ids)
            return $"{CollisionAlertData.NotificationPathPrefix}radar:{ids.RadarId}-{ids.TargetNumber}";
        return null;
    }
}

/// <summary>
/// Mapping between this plotter's radar contexts and the Signal K
/// <c>targets.*</c> ids the Mayara plugin publishes for the same ARPA
/// target. Mayara numbers its targets, so the last <c>-</c> of a plugin id
/// separates the radar id from the target number, and its radar ids
/// contain no dots.
/// <code>
/// "radar.nav1034A.17"         &lt;-> "radar:nav1034A-17"
/// "radar.nav-1.3"             &lt;-> "radar:nav-1-3"
/// "radar.192.168.1.42.17"      -> null (dotted radar id)
/// "radar.r1.T001"              -> null (target id not a number)
/// </code>
/// </summary>
internal static class RadarTargetIds
{
    public readonly record struct Ids(string RadarId, string TargetNumber);

    /// <summary>From OnaPlotter's <c>radar.&lt;rid&gt;.&lt;n&gt;</c> context.</summary>
    public static Ids? FromRadarContext(string context)
    {
        if (!context.StartsWith(AisStore.RadarContextPrefix, StringComparison.Ordinal)) return null;
        var rest = context.AsSpan(AisStore.RadarContextPrefix.Length);
        int dot = rest.IndexOf('.');
        if (dot <= 0 || rest[(dot + 1)..].IndexOf('.') >= 0) return null;
        var radar = rest[..dot];
        var number = rest[(dot + 1)..];
        if (!IsNumber(number)) return null;
        return new Ids(radar.ToString(), number.ToString());
    }

    /// <summary>From the plugin's target id (<c>radar:&lt;rid&gt;-&lt;n&gt;</c>,
    /// the part after <c>targets.</c> or after the notification prefix).</summary>
    public static Ids? FromPluginId(string id)
    {
        const string prefix = "radar:";
        if (!id.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = id.AsSpan(prefix.Length);
        int dash = rest.LastIndexOf('-');
        if (dash <= 0 || rest[..dash].IndexOf('.') >= 0) return null;
        var number = rest[(dash + 1)..];
        if (!IsNumber(number)) return null;
        return new Ids(rest[..dash].ToString(), number.ToString());
    }

    /// <summary>OnaPlotter's context for the ids.</summary>
    public static string ToRadarContext(Ids ids) => $"{AisStore.RadarContextPrefix}{ids.RadarId}.{ids.TargetNumber}";

    private static bool IsNumber(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return false;
        foreach (char c in s)
            if (!char.IsAsciiDigit(c)) return false;
        return true;
    }
}

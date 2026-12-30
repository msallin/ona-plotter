using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// ANCHOR NOT ARMED: the anchor has been dropped without an alarm radius
/// for longer than <see cref="Settings.IAlarmThresholds.AnchorIncompleteAlarmMinutes"/>.
/// The anchor plugin does no drag check until the radius is set, so a
/// helm who forgot step 2 believes the watch is on when it isn't.
///
/// <para>Warn once the window has passed, Danger at twice the window
/// (the DEADMAN escalation, which also bypasses a dismiss cooldown).
/// Keeps coming back until the radius is set or the anchor raised; the
/// rule's Settings switch turns it off. Independent of the plugin's own
/// one-shot Incomplete Anchor Alarm (which can be configured off); the
/// drop time comes from <see cref="AnchorIncompleteTracker"/>.</para>
///
/// <para>One banner for one problem: while the plugin's own Incomplete
/// Anchor Alarm is in the store, at least as severe as this one, or
/// silenced / acknowledged on the server, this rule stays quiet and the
/// plugin's banner (with its server acknowledge / silence actions and
/// audio state) is the one the helm sees. The plugin raises it as an
/// alarm (Danger), so in practice this rule only speaks when the plugin's
/// alarm isn't there: its window is longer, it is configured off, or a
/// server restart lost its one-shot timer.</para>
/// </summary>
public sealed class AnchorIncompleteAlarmRule : SingleAlarmRule
{
    private readonly AnchorIncompleteTracker _tracker;
    private readonly ServerNotificationStore _serverNotifications;

    /// <summary>Where the anchor plugin raises its alarms, including its
    /// one-shot Incomplete Anchor Alarm.</summary>
    internal const string PluginAnchorAlarmPath = "notifications.navigation.anchor";

    /// <summary>The plugin's Incomplete Anchor Alarm message
    /// (signalk-anchoralarm-plugin v2). Matched exactly: its other alarms
    /// on the same path ("No position received" runs during the gap too)
    /// say something else. If the text ever changes, both banners show,
    /// which is the safe failure.</summary>
    internal const string PluginIncompleteAnchorMessage = "The anchoring process has not been completed";

    public AnchorIncompleteAlarmRule(AnchorIncompleteTracker tracker, ServerNotificationStore serverNotifications)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _serverNotifications = serverNotifications ?? throw new ArgumentNullException(nameof(serverNotifications));
    }

    public override AlarmRuleId Id => AlarmRuleId.AnchorIncomplete;
    private const string Title = "ANCHOR NOT ARMED";
    public override int Priority => AlarmPriorities.AnchorIncomplete;
    public override bool AutoClear => true;

    /// <summary>Not published: the plugin owns the
    /// <c>notifications.navigation.anchor</c> family and raises its own
    /// incomplete alarm there; a second plotter runs this rule itself.</summary>
    public override string? GetPublishPath(AlarmInfo alarm) => null;

    public override AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        if (!IsDue(ctx, out var elapsed, out double minutes)) return null;
        var severity = elapsed.TotalMinutes >= 2 * minutes ? AlarmSeverity.Danger : AlarmSeverity.Warn;
        if (PluginSaysIt(severity)) return null;
        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: $"Anchor down {(int)elapsed.TotalMinutes} min, alarm radius not set - set it or raise",
            Severity: severity,
            // TTI=0: the risk is now (no drag check is running).
            TimeToEventMinutes: 0);
    }

    /// <summary>True when the plugin's Incomplete Anchor Alarm already
    /// covers this one: at the same or a higher severity, or handled on the
    /// server (silenced, or acknowledged at its severity), which a local
    /// audible alarm must not undo.</summary>
    private bool PluginSaysIt(AlarmSeverity localSeverity) =>
        _serverNotifications.TryGet(PluginAnchorAlarmPath, out var n)
        && n.Message == PluginIncompleteAnchorMessage
        && (n.Severity >= localSeverity || n.Status is { Silenced: true } || n.HiddenByAcknowledge);

    private bool IsDue(AlarmEvaluationContext ctx, out TimeSpan elapsed, out double minutes)
    {
        elapsed = TimeSpan.Zero;
        minutes = ctx.Settings.AnchorIncompleteAlarmMinutes;
        if (!ctx.Data.AnchorIncomplete) return false;
        _tracker.Observe();
        if (_tracker.IncompleteSinceUtc is not DateTime since) return false;
        elapsed = ctx.Now - since;
        return elapsed.TotalMinutes >= minutes;
    }
}

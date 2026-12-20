using OnaPlotter.Models;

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
/// </summary>
public sealed class AnchorIncompleteAlarmRule : IAlarmRule
{
    private readonly AnchorIncompleteTracker _tracker;

    public AnchorIncompleteAlarmRule(AnchorIncompleteTracker tracker)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public AlarmRuleId Id => AlarmRuleId.AnchorIncomplete;
    public string Title => "ANCHOR NOT ARMED";
    // Between ANCHOR DRAG (140) and ANCHOR TIDE (150).
    public int Priority => 145;
    public bool AutoClear => true;

    /// <summary>Not published: the plugin owns the
    /// <c>notifications.navigation.anchor</c> family and raises its own
    /// incomplete alarm there; a second plotter runs this rule itself.</summary>
    public string? GetPublishPath(AlarmInfo alarm) => null;

    public AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        if (!IsFiring(ctx, out var elapsed, out double minutes)) return null;
        var severity = elapsed.TotalMinutes >= 2 * minutes ? AlarmSeverity.Danger : AlarmSeverity.Warn;
        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: $"Anchor down {(int)elapsed.TotalMinutes} min, alarm radius not set - set it or raise",
            Severity: severity,
            // TTI=0: the risk is now (no drag check is running).
            TimeToEventMinutes: 0);
    }

    /// <summary>True while this rule's alarm is due: anchor dropped without
    /// a radius for at least the configured window. Ignores whether the
    /// rule is switched off; callers check that. Shared with
    /// <see cref="ServerNotificationsAlarmRule"/>, which hides the plugin's
    /// own incomplete alarm only while this one is showing.</summary>
    public bool IsFiring(AlarmEvaluationContext ctx) => IsFiring(ctx, out _, out _);

    private bool IsFiring(AlarmEvaluationContext ctx, out TimeSpan elapsed, out double minutes)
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

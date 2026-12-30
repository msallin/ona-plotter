using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>SHALLOW: depth below the user's configured alarm threshold,
/// read from <see cref="NavigationData.FreshGroundingDepth"/> (keel, then
/// transducer, then surface depth; dead feeds ignored).
///
/// Auto-clears when the depth rises back above the threshold. Once the
/// helm has dismissed the alarm it takes a sustained
/// <see cref="RearmClearDuration"/> of clear depth before it can fire
/// again. Without that, a boat sitting on a shoal with swell bobbing it
/// above and below the threshold would retrigger it every few seconds. 5
/// min is long enough to mean "we've genuinely moved" but short enough to
/// still catch the next real grounding risk.
///
/// The dismiss covers the depth the helm saw, not a worse one: at less than
/// half of it the alarm fires again. Each further dismiss halves the bar, so
/// swell can't make it ring for long; dismissed with no water left it has
/// nothing worse to tell.
/// </summary>
public sealed class ShallowAlarmRule : SingleAlarmRule
{
    /// <summary>Duration the depth must remain above threshold after a
    /// user dismissal before the rule is allowed to re-fire (class
    /// summary).</summary>
    public static readonly TimeSpan RearmClearDuration = TimeSpan.FromMinutes(5);

    public override AlarmRuleId Id => AlarmRuleId.Shallow;

    private const string Title = "SHALLOW";
    public override int Priority => AlarmPriorities.Shallow;
    public override bool AutoClear => true;

    /// <summary>Cross-plotter publish path. The bridge rule on every
    /// other plotter derives Title="DEPTH" from the
    /// <c>environment.depth.*</c> prefix mapping, which is the standard
    /// SK convention for depth-attention notifications.</summary>
    public override string? GetPublishPath(AlarmInfo alarm) =>
        "notifications.environment.depth.belowSurface";

    private double _alarmDepth;
    /// <summary>The depth of the alarm the helm dismissed; null while the
    /// alarm is armed.</summary>
    private double? _dismissedDepth;
    /// <summary>Since when the depth is clear after a dismiss.</summary>
    private DateTime? _clearSince;

    public override AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        var threshold = ctx.Settings.DepthAlarmThreshold;
        // Off. Below the keel a depth can be negative, and so below 0.
        if (threshold <= 0) return null;
        // Keel depth first (what actually touches bottom, and what the
        // HUD shows), then transducer, then surface. Dead (> 30 s old)
        // sources are skipped: a frozen sounder neither raises nor holds
        // a SHALLOW banner, the same policy AnchorDragAlarmRule applies
        // to a frozen radius. Depth loss itself is surfaced by the HUD
        // staleness badge rather than a separate alarm.
        var d = ctx.Data.FreshGroundingDepth;

        if (_dismissedDepth is { } dismissed)
        {
            // No depth is neither clear nor shallow: a sounder that drops
            // out now and then must not keep the alarm from arming again.
            if (d is null) return null;
            bool isMuchShallower = dismissed > 0 && d < dismissed / 2;
            if (!isMuchShallower && !HasStayedClear(d >= threshold, ctx.Now)) return null;
            _dismissedDepth = null;
            _clearSince = null;
        }

        if (d is null || d >= threshold) return null;
        _alarmDepth = d.Value;
        // SHALLOW is happening now - TTI=0 pins it above any pending
        // danger alarm (a CPA still 5min out).
        var unit = ctx.Units.Depth;
        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: $"Depth {unit.Text(d)}{unit.Symbol} < {unit.Text(threshold)}{unit.Symbol}",
            Severity: AlarmSeverity.Danger,
            TimeToEventMinutes: 0);
    }

    private bool HasStayedClear(bool isClear, DateTime now)
    {
        if (!isClear)
        {
            _clearSince = null;
            return false;
        }
        // A clock that was set back would prolong the wait by the step.
        if (_clearSince is not { } since || since > now) _clearSince = since = now;
        return now - since >= RearmClearDuration;
    }

    public override void OnDismissed(AlarmInfo dismissed, DateTime at)
    {
        _dismissedDepth = _alarmDepth;
        _clearSince = null;
    }

    /// <inheritdoc/>
    public override bool IsWaitingToRearm => _dismissedDepth is not null;
}

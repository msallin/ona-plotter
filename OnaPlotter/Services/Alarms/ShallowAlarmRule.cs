using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>SHALLOW: depth below the user's configured alarm threshold,
/// read from <see cref="NavigationData.FreshGroundingDepth"/> (keel, then
/// transducer, then surface depth; dead feeds ignored).
///
/// Auto-clears when the depth rises back above the threshold. Once the
/// helm has dismissed the alarm it takes a sustained
/// <see cref="RearmClearDuration"/> of clear depth before the threshold
/// counts again. Without that, a boat sitting on a shoal with swell bobbing
/// it above and below the threshold would retrigger it every few seconds. 5
/// min is long enough to mean "we've genuinely moved" but short enough to
/// still catch the next real grounding risk.
///
/// The dismiss covers the depth the alarm had, not a worse one: at less than
/// half of it the alarm fires at once. That depth is the least since the last
/// such stretch of clear water, not the one of the moment: a helm who
/// dismisses on the crest of a swell has heard the trough. So each further
/// dismiss at least halves the bar, and swell can't make it ring for long;
/// dismissed with no water left it has nothing worse to tell.
/// </summary>
public sealed class ShallowAlarmRule : SingleAlarmRule
{
    /// <summary>How long the depth must stay clear before the rule forgets
    /// how shallow it was and what was dismissed (class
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

    /// <summary>The least depth below the threshold since the last long
    /// stretch of clear water.</summary>
    private double _leastDepth = double.PositiveInfinity;
    /// <summary>What <see cref="_leastDepth"/> was at the last dismiss; null
    /// when there was none since that clear water.</summary>
    private double? _dismissedDepth;
    /// <summary>Whether the alarm stood at the last look.</summary>
    private bool _isStanding;
    /// <summary>Since when the depth is clear.</summary>
    private DateTime? _clearSince;

    /// <inheritdoc/>
    public override bool HoldsBackDismissed => true;

    public override AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        bool wasStanding = _isStanding;
        _isStanding = false;
        var threshold = ctx.Settings.DepthAlarmThreshold;
        // Off. Below the keel a depth can be negative, and so below 0.
        if (threshold <= 0) return null;
        // Keel depth first (what actually touches bottom, and what the
        // HUD shows), then transducer, then surface. Dead (> 30 s old)
        // sources are skipped: a frozen sounder neither raises nor holds
        // a SHALLOW banner, the same policy AnchorDragAlarmRule applies
        // to a frozen radius. DEPTH LOST tells the helm (DepthLostAlarmRule).
        // No depth is neither clear nor shallow: a sounder that drops out now
        // and then must not keep the alarm from arming again.
        if (ctx.Data.FreshGroundingDepth is not { } d) return null;
        if (d >= threshold)
        {
            ForgetAfterClearWater(ctx.Now);
            return null;
        }

        _clearSince = null;
        _leastDepth = Math.Min(_leastDepth, d);
        // One that nobody has dismissed yet stands until the depth is clear.
        if (!wasStanding && IsCoveredByDismiss(d)) return null;
        _isStanding = true;
        // It is happening now: a time of 0 ranks it before a CPA that is
        // still minutes away.
        var unit = ctx.Units.Depth;
        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: $"Depth {Format.WithUnit(d, unit)} < {Format.WithUnit(threshold, unit)}",
            Severity: AlarmSeverity.Danger,
            TimeToEventMinutes: 0);
    }

    private bool IsCoveredByDismiss(double depth) =>
        _dismissedDepth is { } dismissed && (dismissed <= 0 || depth >= dismissed / 2);

    private void ForgetAfterClearWater(DateTime now)
    {
        // A clock that was set back would prolong the wait by the step.
        if (_clearSince is not { } since || since > now) _clearSince = since = now;
        if (now - since < RearmClearDuration) return;
        _leastDepth = double.PositiveInfinity;
        _dismissedDepth = null;
    }

    public override void OnDismissed(AlarmInfo dismissed, DateTime at)
    {
        _dismissedDepth = _leastDepth;
        _isStanding = false;
    }

    /// <inheritdoc/>
    public override bool IsWaitingToRearm => _dismissedDepth is not null && !_isStanding;
}

using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// DEPTH LOST: SHALLOW is armed (a depth threshold set, the rule on), the
/// boat publishes depth, and no depth reading is younger than
/// <see cref="InstrumentFreshness.LostAfter"/>
/// (<see cref="NavigationData.IsDepthLost"/>). SHALLOW then has nothing to
/// judge; without this banner the grounding alarm would go quiet exactly
/// when the sounder died.
/// </summary>
/// <remarks>
/// Silent while disconnected (the connection-lost signal covers every
/// sensor), with SHALLOW off or without a threshold, and on a boat that
/// never published depth. Its own rule, not a SHALLOW variant, so
/// dismissing it never puts SHALLOW into its post-dismiss cooldown.
/// Auto-clears on the next depth reading. Priority just behind SHALLOW and
/// ahead of POSITION LOST: both disable a safety alarm, grounding first.
/// </remarks>
public sealed class DepthLostAlarmRule : IAlarmRule
{
    private readonly ISignalkClient _client;

    public DepthLostAlarmRule(ISignalkClient client)
    {
        _client = client;
    }

    public AlarmRuleId Id => AlarmRuleId.DepthLost;
    private const string Title = "DEPTH LOST";
    public int Priority => 110;
    public bool AutoClear => true;

    public AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        if (!_client.IsConnected) return null;
        if (ctx.Settings.DepthAlarmThreshold <= 0) return null;
        if (AlarmRuleId.Shallow.IsDisabledIn(ctx.Settings.DisabledAlarmRules)) return null;
        if (!ctx.Data.IsDepthLost) return null;
        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: $"No depth for {InstrumentFreshness.LostAfter.TotalSeconds:0} s or more - SHALLOW alarm paused",
            Severity: AlarmSeverity.Warn,
            TimeToEventMinutes: 0);
    }
}

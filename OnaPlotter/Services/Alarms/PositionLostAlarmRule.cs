using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// POSITION LOST: the own-ship fix has not been refreshed for 30 s while
/// the SignalK connection is up (GPS off the bus, antenna fault). Position,
/// SOG and COG then freeze at their last values; CPA and hazard-region
/// alarms stop evaluating on them (<see cref="NavigationData.IsPositionFixLost"/>),
/// and this banner is what tells the helm they are flying blind.
/// </summary>
/// <remarks>
/// Silent while disconnected: every field is stale then, and the
/// connection-lost signal already covers it. Silent when no fix was ever
/// received (a boat without GPS on the network). Auto-clears on the next
/// fix.
/// </remarks>
public sealed class PositionLostAlarmRule : SingleAlarmRule
{
    private readonly ISignalkClient _client;

    public PositionLostAlarmRule(ISignalkClient client)
    {
        _client = client;
    }

    public override AlarmRuleId Id => AlarmRuleId.PositionLost;
    private const string Title = "POSITION LOST";
    public override int Priority => AlarmPriorities.PositionLost;
    public override bool AutoClear => true;

    public override AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        if (!_client.IsConnected) return null;
        var data = ctx.Data;
        string message;
        if (data.IsPositionFixLost && !data.IsConfirmed(InstrumentChannel.Position))
        {
            // Only a cached fix arrived (a dead GPS's replay after a fresh
            // load): its age is unknown.
            message = "No live GPS fix (last fix age unknown) - CPA and hazard alarms paused";
        }
        else if (data.IsPositionFixLost && data.PositionUpdatedUtc is { } lastFix)
        {
            int seconds = (int)(ctx.Now - lastFix).TotalSeconds;
            message = $"No GPS fix for {seconds} s - CPA and hazard alarms paused";
        }
        else if (data.IsMotionLost)
        {
            // The fix still comes, but SOG / COG went silent: CPA has no own
            // motion to project and would otherwise stop without a word.
            message = $"No SOG / COG for {InstrumentFreshness.LostAfter.TotalSeconds:0} s or more - CPA alarm paused";
        }
        else
        {
            return null;
        }
        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: message,
            Severity: AlarmSeverity.Warn,
            // TTI=0: the condition is current, not pending.
            TimeToEventMinutes: 0);
    }
}

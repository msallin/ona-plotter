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
/// fix. Priority just below grounding, above DEADMAN and collision,
/// because it disables the collision alarm.
/// </remarks>
public sealed class PositionLostAlarmRule : IAlarmRule
{
    private readonly ISignalkClient _client;

    public PositionLostAlarmRule(ISignalkClient client)
    {
        _client = client;
    }

    public AlarmRuleId Id => AlarmRuleId.PositionLost;
    public string Title => "POSITION LOST";
    public int Priority => 120;
    public bool AutoClear => true;

    public AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        if (!_client.IsConnected) return null;
        var data = ctx.Data;
        if (!data.IsPositionFixLost || data.PositionUpdatedUtc is not { } lastFix) return null;

        int seconds = (int)(ctx.Now - lastFix).TotalSeconds;
        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: $"No GPS fix for {seconds} s - CPA and hazard alarms paused",
            Severity: AlarmSeverity.Warn,
            // TTI=0: the condition is current, not pending.
            TimeToEventMinutes: 0);
    }
}

using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// A rule that has at most one alarm at a time: it says so in
/// <see cref="Check"/>.
/// </summary>
/// <remarks>The members with a default in <see cref="IAlarmRule"/> are virtual
/// here: a derived rule's method of the same name would otherwise not be the
/// interface's.</remarks>
public abstract class SingleAlarmRule : IAlarmRule
{
    public abstract AlarmRuleId Id { get; }

    public abstract int Priority { get; }

    public abstract bool AutoClear { get; }

    public virtual bool HoldsBackDismissed => false;

    public virtual bool IsWaitingToRearm => false;

    /// <summary>Null when there is nothing to tell, else the alarm to raise or
    /// update. Runs on every Evaluate tick, so it must be cheap.</summary>
    public abstract AlarmInfo? Check(AlarmEvaluationContext ctx);

    public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx) =>
        Check(ctx) is { } alarm ? [alarm] : [];

    public virtual void OnDismissed(AlarmInfo dismissed, DateTime at) { }

    public virtual string? GetPublishPath(AlarmInfo alarm) => null;
}

using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Keeps an alarm the helm dismissed away for a while
/// (<see cref="AlarmManager.DismissCooldownSeconds"/>,
/// <see cref="AlarmManager.CpaDismissCooldownSeconds"/>), unless it gets
/// worse: the helm has not seen that yet.
/// </summary>
public sealed class DismissCooldowns
{
    private readonly record struct Cooldown(DateTime Until, AlarmSeverity Severity, bool IsLifeSafety);

    private readonly Dictionary<AlarmKey, Cooldown> _cooldowns = [];

    /// <summary>Changes whenever a CPA cooldown starts, ends or moves: only
    /// those show on the chart, which rebuilds on a change.</summary>
    public int CpaVersion { get; private set; }

    /// <summary>Starts the cooldown of a dismissed alarm. For a CPA alarm it
    /// covers every CPA source: they judge the same boat, which would come
    /// straight back from another one.</summary>
    public void Record(AlarmInfo dismissed, DateTime now)
    {
        var id = dismissed.RuleId;
        int seconds = id.IsCpa() ? AlarmManager.CpaDismissCooldownSeconds : AlarmManager.DismissCooldownSeconds;
        var cooldown = new Cooldown(now.AddSeconds(seconds), dismissed.Severity, dismissed.IsLifeSafety);
        _cooldowns[dismissed.Key] = cooldown;
        Changed(id);
        foreach (var sibling in id.CooldownFamily())
            _cooldowns[new AlarmKey(sibling, dismissed.TargetKey)] = cooldown;
    }

    /// <summary>True while the alarm has to stay away. An emergency counts as
    /// worse than what was dismissed even at the same severity.</summary>
    public bool Covers(AlarmInfo alarm, DateTime now) =>
        Covers(alarm.Key, alarm.Severity, alarm.IsLifeSafety, now);

    /// <inheritdoc cref="Covers(AlarmInfo, DateTime)"/>
    public bool Covers(AlarmKey key, AlarmSeverity severity, bool isLifeSafety, DateTime now)
    {
        if (!_cooldowns.TryGetValue(key, out var dismissed) || now >= dismissed.Until) return false;
        bool isWorse = severity > dismissed.Severity || (isLifeSafety && !dismissed.IsLifeSafety);
        return !isWorse;
    }

    /// <summary>Forgets the cooldowns of a target.</summary>
    public void RemoveTarget(string targetKey)
    {
        foreach (var key in _cooldowns.Keys)
        {
            if (key.TargetKey == targetKey && _cooldowns.Remove(key)) Changed(key.RuleId);
        }
    }

    /// <summary>Forgets what has expired.</summary>
    public void Sweep(DateTime now)
    {
        foreach (var (key, cooldown) in _cooldowns)
        {
            if (now >= cooldown.Until && _cooldowns.Remove(key)) Changed(key.RuleId);
        }
    }

    /// <summary>Moves the ends with a wall clock that was set, by the
    /// <paramref name="step"/> it made; a cooldown would last longer by a step
    /// back otherwise.</summary>
    public void MoveBy(TimeSpan step)
    {
        foreach (var (key, cooldown) in _cooldowns.ToArray())
        {
            _cooldowns[key] = cooldown with { Until = cooldown.Until + step };
            Changed(key.RuleId);
        }
    }

    private void Changed(AlarmRuleId id)
    {
        if (id.IsCpa()) CpaVersion++;
    }
}

using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>Hands every call to a real manager; a test overrides the one it
/// watches or lets fail.</summary>
internal abstract class ForwardingAlarmManager(IAlarmManager inner) : IAlarmManager
{
    public virtual void Evaluate(NavigationData data, Func<IReadOnlyCollection<AisVessel>> vessels) => inner.Evaluate(data, vessels);
    public IReadOnlyList<AlarmInfo> ActiveAlarms => inner.ActiveAlarms;
    public IReadOnlyList<AlarmInfo> AllActiveAlarms => inner.AllActiveAlarms;
    public IReadOnlyList<(AlarmInfo Info, IAlarmRule Rule)> AllActiveEntries => inner.AllActiveEntries;
    public int HiddenAlarmsCount => inner.HiddenAlarmsCount;
    public IReadOnlyList<SnoozedTarget> SnoozedTargets => inner.SnoozedTargets;
    public int SnoozeVersion => inner.SnoozeVersion;
    public int DismissVersion => inner.DismissVersion;
    public bool IsCpaDismissed(string targetKey) => inner.IsCpaDismissed(targetKey);
    public DateTime? SnoozedUntil(string targetKey) => inner.SnoozedUntil(targetKey);
    public bool IsSnoozed(string targetKey) => inner.IsSnoozed(targetKey);
    public bool IsWaitingToRearm(AlarmRuleId id) => inner.IsWaitingToRearm(id);
    public IReadOnlyList<DismissedAlarm> DismissedHistory => inner.DismissedHistory;
    public event Action<AlarmInfo?>? OnAlarmChanged { add => inner.OnAlarmChanged += value; remove => inner.OnAlarmChanged -= value; }
    public event Action? OnAlarmsChanged { add => inner.OnAlarmsChanged += value; remove => inner.OnAlarmsChanged -= value; }
    public Task DismissAsync(AlarmInfo alarm) => inner.DismissAsync(alarm);
    public virtual void Clear(AlarmInfo alarm) => inner.Clear(alarm);
    public Task SnoozeAsync(AlarmInfo alarm) => inner.SnoozeAsync(alarm);
    public Task MuteAsync(AlarmInfo alarm) => inner.MuteAsync(alarm);
    public Task UnsnoozeAsync(string targetKey) => inner.UnsnoozeAsync(targetKey);
    public int SnoozeDurationMinutes => inner.SnoozeDurationMinutes;
    public IReadOnlyList<AlarmRuleId> RegisteredRuleIds => inner.RegisteredRuleIds;
    public Task InitializeAsync() => inner.InitializeAsync();
}

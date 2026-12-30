using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>One row of the alarm log.</summary>
/// <param name="Latest">The newest of the run.</param>
/// <param name="Count">How many the run has.</param>
public readonly record struct AlarmLogGroup(DismissedAlarm Latest, int Count);

/// <summary>
/// Puts the past alarms into the rows of the log. A run of the same alarm that
/// ended in the same way is one row, so that a depth that flaps with the tide
/// does not drown the rest. Only neighbours: a CPA between two depth alarms
/// leaves both, in their order.
/// </summary>
public static class AlarmLogGroups
{
    /// <summary>The rows, in the order of <paramref name="history"/>, which has
    /// the newest first (<see cref="IAlarmManager.DismissedHistory"/>).</summary>
    public static IEnumerable<AlarmLogGroup> Of(IReadOnlyList<DismissedAlarm> history)
    {
        for (int start = 0, end; start < history.Count; start = end)
        {
            var latest = history[start];
            end = start + 1;
            while (end < history.Count && IsSame(latest, history[end])) end++;
            yield return new(latest, end - start);
        }
    }

    // An alarm from another place aboard is another alarm to the helm.
    private static bool IsSame(DismissedAlarm a, DismissedAlarm b) =>
        a.Alarm.Key == b.Alarm.Key
        && a.Reason == b.Reason
        && string.Equals(a.Alarm.Place, b.Alarm.Place, StringComparison.Ordinal);
}

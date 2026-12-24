using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>Short forms the alarm tests are written in.</summary>
internal static class AlarmManagerTestExtensions
{
    extension(IAlarmManager manager)
    {
        /// <summary>The alarm on top of the banner, or null.</summary>
        public AlarmInfo? ActiveAlarm => manager.ActiveAlarms.Count > 0 ? manager.ActiveAlarms[0] : null;

        /// <summary>Evaluates over a vessel list that is already there.</summary>
        public void Evaluate(NavigationData data, IReadOnlyCollection<AisVessel> vessels) =>
            manager.Evaluate(data, () => vessels);
    }
}

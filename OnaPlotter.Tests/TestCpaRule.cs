using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>Builds a <see cref="CpaAlarmRule"/> wired like production: one
/// moored-vessel tracker shared by the rule and its own
/// <see cref="CpaThreatEvaluator"/>.</summary>
internal static class TestCpaRule
{
    public static CpaAlarmRule Create(ICollisionAlertSource? source = null, IMooredVesselTracker? tracker = null,
        ICpaThreatEvaluator? evaluator = null)
    {
        tracker ??= new MooredVesselTracker();
        return new CpaAlarmRule(tracker, evaluator ?? new CpaThreatEvaluator(tracker),
            source ?? FakeCollisionAlertSource.None);
    }
}

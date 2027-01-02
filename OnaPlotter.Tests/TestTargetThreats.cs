using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>Builds a <see cref="TargetThreats"/>; what a test does not give
/// is there and has nothing to say.</summary>
internal static class TestTargetThreats
{
    public static TargetThreats Create(ICpaThreatEvaluator? evaluator = null, ICollisionAlertSource? source = null,
        ServerNotificationStore? notifications = null, ISnoozeLedger? snoozes = null,
        IPublishedAlarmTracker? published = null, ICpaDismissals? dismissals = null) =>
        new(evaluator ?? new CpaThreatEvaluator(new MooredVesselTracker()), source ?? FakeCollisionAlertSource.None,
            notifications ?? new ServerNotificationStore(TestClock.New()), snoozes ?? FakeSnoozeLedger.None,
            published ?? NoopPublishedAlarmTracker.Instance,
            dismissals ?? FakeSnoozeLedger.None);
}

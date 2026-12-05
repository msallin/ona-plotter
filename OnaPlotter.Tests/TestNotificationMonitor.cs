using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// Builds a <see cref="NotificationActionMonitor"/> over the shared
/// fakes for tests that need the bridge rule but don't assert on helm
/// feedback.
/// </summary>
internal static class TestNotificationMonitor
{
    public static NotificationActionMonitor Create() =>
        new(new FakeToastService(), TimeProvider.System, new FakeSignalkClient(),
            new RecordingLogger<NotificationActionMonitor>());
}

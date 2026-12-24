using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>A tracker for tests without the publishing side: no notification is
/// one of this client's own, so
/// <see cref="ServerNotificationsAlarmRule.CheckMany"/> skips none on that
/// ground.</summary>
internal sealed class NoopPublishedAlarmTracker : IPublishedAlarmTracker
{
    public static readonly NoopPublishedAlarmTracker Instance = new();

    private NoopPublishedAlarmTracker() { }

    public bool IsOwnedPath(string path) => false;
}

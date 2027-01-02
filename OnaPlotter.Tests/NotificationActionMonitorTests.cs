using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins how acknowledge / silence responses become helm feedback: which
/// server answers are quiet, which raise a toast, how often, and when
/// server actions get switched off for the connection.
/// </summary>
public class NotificationActionMonitorTests
{
    private static (NotificationActionMonitor Monitor, FakeToastService Toasts, FakeTimeProvider Time, FakeSignalkClient Client) Create(
        RecordingLogger<NotificationActionMonitor>? logger = null)
    {
        var toasts = new FakeToastService();
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var client = new FakeSignalkClient();
        client.Connect();
        return (new NotificationActionMonitor(toasts, time, client, logger ?? new RecordingLogger<NotificationActionMonitor>()),
            toasts, time, client);
    }

    // --- Classify ------------------------------------------------------

    [Test]
    public async Task Classify_Success_IsOk()
    {
        await Assert.That(NotificationActionMonitor.Classify(NotificationAction.Acknowledge, ApiResult.Ok))
            .IsEqualTo(NotificationActionOutcome.Ok);
    }

    [Test]
    [Arguments(401)]
    [Arguments(403)]
    public async Task Classify_AuthStatus_IsPermissionDenied(int status)
    {
        foreach (var action in Enum.GetValues<NotificationAction>())
        {
            await Assert.That(NotificationActionMonitor.Classify(action, ApiResult.Fail("Unauthorized", status)))
                .IsEqualTo(NotificationActionOutcome.PermissionDenied);
        }
    }

    [Test]
    public async Task Classify_501_IsNotManaged()
    {
        await Assert.That(NotificationActionMonitor.Classify(NotificationAction.Silence, ApiResult.Fail(null, 501)))
            .IsEqualTo(NotificationActionOutcome.NotManaged);
    }

    // The verbatim 400 messages signalk-server throws from alarm.ts and
    // notificationManager.ts. Each means the server already holds what
    // the helm asked for, or the notification is gone.
    [Test]
    [Arguments(NotificationAction.Acknowledge, "Alarm already acknowledged!")]
    [Arguments(NotificationAction.Acknowledge, "Alarm cannot be acknowledged!")]
    [Arguments(NotificationAction.Acknowledge, "Alarm not found!")]
    [Arguments(NotificationAction.Silence, "Alarm already silenced or acknowledged!")]
    [Arguments(NotificationAction.Silence, "Alarm cannot be silenced!")]
    [Arguments(NotificationAction.Silence, "Cannot silence Emergency Alarm!")]
    [Arguments(NotificationAction.Silence, "Alarm not found!")]
    [Arguments(NotificationAction.Acknowledge, "alarm ALREADY acknowledged!")]
    public async Task Classify_KnownServer400_IsBenign(NotificationAction action, string message)
    {
        await Assert.That(NotificationActionMonitor.Classify(action, ApiResult.Fail(message, 400)))
            .IsEqualTo(NotificationActionOutcome.Benign);
    }

    [Test]
    public async Task Classify_MessageForTheOtherAction_IsFailed()
    {
        // A silence message on an ack response means something unexpected
        // happened; it must stay loud.
        await Assert.That(NotificationActionMonitor.Classify(NotificationAction.Acknowledge,
                ApiResult.Fail("Alarm cannot be silenced!", 400)))
            .IsEqualTo(NotificationActionOutcome.Failed);
    }

    [Test]
    [Arguments(400, "Notification id is malformed")]
    [Arguments(400, null)]
    [Arguments(500, "Alarm already acknowledged!")]
    [Arguments(404, "Not Found")]
    [Arguments(504, "server timed out")]
    public async Task Classify_OtherFailures_AreFailed(int status, string? message)
    {
        await Assert.That(NotificationActionMonitor.Classify(NotificationAction.Acknowledge, ApiResult.Fail(message, status)))
            .IsEqualTo(NotificationActionOutcome.Failed);
    }

    [Test]
    public async Task Classify_AnUnknown400ForASilence_IsFailed()
    {
        await Assert.That(NotificationActionMonitor.Classify(NotificationAction.Silence,
                ApiResult.Fail("Notification id is malformed", 400)))
            .IsEqualTo(NotificationActionOutcome.Failed);
    }

    [Test]
    public async Task Classify_NoResponse_IsFailed()
    {
        // Per-call timeout from NotificationsApi: no status code at all.
        await Assert.That(NotificationActionMonitor.Classify(NotificationAction.Silence,
                ApiResult.Fail("request timed out after 5s")))
            .IsEqualTo(NotificationActionOutcome.Failed);
    }

    // --- Report --------------------------------------------------------

    [Test]
    public async Task Report_OkAndBenign_ShowNothing()
    {
        var (monitor, toasts, _, _) = Create();
        monitor.Report(NotificationAction.Acknowledge, "id-1", ApiResult.Ok);
        monitor.Report(NotificationAction.Acknowledge, "id-1", ApiResult.Fail("Alarm already acknowledged!", 400));
        await Assert.That(toasts.Shown).IsEmpty();
        await Assert.That(monitor.ServerManagesNotifications).IsTrue();
    }

    [Test]
    public async Task Report_Failed_ShowsNoToast()
    {
        // Transport failures go to the server log, not the helm.
        var (monitor, toasts, _, _) = Create();
        monitor.Report(NotificationAction.Silence, "id-1", ApiResult.Fail("boom", 500));
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    [Arguments(500, "boom", "id-1 failed (500): boom")]
    [Arguments(500, null, "id-1 failed (500): (no body)")]
    [Arguments(null, "timed out", "id-1 failed (no response): timed out")]
    public async Task Report_Failed_LogsAHandledError(int? status, string? error, string logged)
    {
        // At Error level (console.error, relayed to the SK server log),
        // never Critical, which would raise Blazor's error bar.
        var logger = new RecordingLogger<NotificationActionMonitor>();
        var (monitor, _, _, _) = Create(logger);
        monitor.Report(NotificationAction.Silence, "id-1", ApiResult.Fail(error, status));
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(logger.Entries[0].Message).Contains(logged);
    }

    [Test]
    public async Task ReportException_LogsAHandledError()
    {
        var logger = new RecordingLogger<NotificationActionMonitor>();
        var (monitor, _, _, _) = Create(logger);
        monitor.ReportException(NotificationAction.Acknowledge, "id-2", new HttpRequestException("socket reset"));
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(logger.Entries[0].Message).Contains("id-2 threw");
    }

    [Test]
    public async Task Report_PermissionDenied_ToastsOncePerInterval()
    {
        // Read-only login on a busy evening: the helm dismisses several
        // alarms in a row. One toast explains it; the next shows only
        // after the interval has passed.
        var (monitor, toasts, time, _) = Create();
        monitor.Report(NotificationAction.Acknowledge, "id-1", ApiResult.Fail("Unauthorized", 403));
        monitor.Report(NotificationAction.Silence, "id-2", ApiResult.Fail("Unauthorized", 403));
        await Assert.That(toasts.Warnings.Count).IsEqualTo(1);
        await Assert.That(toasts.Warnings[0]).IsEqualTo(
            "Signal K refused to acknowledge the alarm: this login can't change notifications. It changed on this display only.");

        time.Advance(NotificationActionMonitor.PermissionToastInterval - TimeSpan.FromSeconds(1));
        monitor.Report(NotificationAction.Silence, "id-3", ApiResult.Fail(null, 401));
        await Assert.That(toasts.Warnings.Count).IsEqualTo(1);

        time.Advance(TimeSpan.FromSeconds(1));
        monitor.Report(NotificationAction.Silence, "id-4", ApiResult.Fail(null, 401));
        await Assert.That(toasts.Warnings.Count).IsEqualTo(2);
        await Assert.That(toasts.Warnings[1]).Contains("silence");
        // Permission problems don't switch server actions off.
        await Assert.That(monitor.ServerManagesNotifications).IsTrue();
    }

    [Test]
    public async Task Report_NotManaged_FlipsFlagAndToastsOnce()
    {
        var (monitor, toasts, _, _) = Create();
        monitor.Report(NotificationAction.Acknowledge, "id-1", ApiResult.Fail(null, 501));
        monitor.Report(NotificationAction.Silence, "id-2", ApiResult.Fail(null, 501));
        await Assert.That(monitor.ServerManagesNotifications).IsFalse();
        await Assert.That(toasts.Warnings.Single()).IsEqualTo(
            "Signal K notification management is turned off on the server. Dismiss and mute apply to this display only.");
    }

    [Test]
    public async Task Reconnect_RestoresServerActions()
    {
        // The server setting can change while the plotter is offline, so
        // each connection starts by trusting the server again.
        var (monitor, toasts, _, client) = Create();
        monitor.Report(NotificationAction.Acknowledge, "id-1", ApiResult.Fail(null, 501));

        client.Disconnect();
        await Assert.That(monitor.ServerManagesNotifications).IsFalse();

        client.Connect();
        await Assert.That(monitor.ServerManagesNotifications).IsTrue();

        // A second 501 on the new connection informs the helm again.
        monitor.Report(NotificationAction.Acknowledge, "id-1", ApiResult.Fail(null, 501));
        await Assert.That(toasts.Warnings.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Dispose_UnsubscribesFromConnection()
    {
        var (monitor, _, _, client) = Create();
        monitor.Report(NotificationAction.Acknowledge, "id-1", ApiResult.Fail(null, 501));
        monitor.Dispose();
        client.Disconnect();
        client.Connect();
        await Assert.That(monitor.ServerManagesNotifications).IsFalse();
    }
}

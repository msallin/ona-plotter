using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// The SK v2 acknowledger: each verb hits the matching endpoint for its
/// id, results reach the <see cref="NotificationActionMonitor"/>, a
/// throwing transport never faults the discarded task, and value
/// equality keeps per-tick rebuilds from churning the alarm stack.
/// Classification of the responses lives in
/// <see cref="NotificationActionMonitorTests"/>.
/// </summary>
public class SignalKNotificationAcknowledgerTests
{
    [Test]
    public async Task AcknowledgeAsync_PostsAcknowledgeForId()
    {
        var api = new ScriptedApi();
        var ack = New(api);
        await ack.AcknowledgeAsync();
        await Assert.That(api.Calls).IsEquivalentTo(new[] { "ack:id-1" });
    }

    [Test]
    public async Task SilenceAsync_PostsSilenceForId()
    {
        var api = new ScriptedApi();
        var ack = New(api);
        await ack.SilenceAsync();
        await Assert.That(api.Calls).IsEquivalentTo(new[] { "silence:id-1" });
    }

    [Test]
    public async Task Result_ReachesMonitor()
    {
        // A 403 on silence must surface as the read-only toast.
        var api = new ScriptedApi { Result = ApiResult.Fail("Unauthorized", 403) };
        var toasts = new FakeToastService();
        var monitor = new NotificationActionMonitor(toasts, TestClock.New(), new FakeSignalkClient(),
            new RecordingLogger<NotificationActionMonitor>());
        var ack = new SignalKNotificationAcknowledger(api, monitor, "id-1", canAcknowledge: true, canSilence: true);
        await ack.SilenceAsync();
        await Assert.That(toasts.Warnings.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ThrowingTransport_DoesNotFaultTask()
    {
        var api = new ScriptedApi { Throw = new HttpRequestException("socket reset") };
        var log = new RecordingLogger<NotificationActionMonitor>();
        var monitor = new NotificationActionMonitor(new FakeToastService(), TestClock.New(), new FakeSignalkClient(), log);
        var ack = new SignalKNotificationAcknowledger(api, monitor, "id-1", canAcknowledge: true, canSilence: true);

        await ack.AcknowledgeAsync();
        await ack.SilenceAsync();

        await Assert.That(api.Calls.Count).IsEqualTo(2);
        // Nobody awaits the task, so the log is the only place it shows.
        await Assert.That(log.Entries.Select(e => e.Exception!)).IsEquivalentTo(new[] { api.Throw, api.Throw });
    }

    [Test]
    public async Task Flags_AreExposed()
    {
        var ack = new SignalKNotificationAcknowledger(new ScriptedApi(), TestNotificationMonitor.Create(),
            "id-1", canAcknowledge: false, canSilence: true);
        await Assert.That(ack.CanAcknowledge).IsFalse();
        await Assert.That(ack.CanSilence).IsTrue();
        await Assert.That(ack.Id).IsEqualTo("id-1");
    }

    [Test]
    public async Task Equality_CoversApiMonitorIdAndFlags()
    {
        var api = new ScriptedApi();
        var monitor = TestNotificationMonitor.Create();
        var a = new SignalKNotificationAcknowledger(api, monitor, "id-1", true, true);
        var same = new SignalKNotificationAcknowledger(api, monitor, "id-1", true, true);
        await Assert.That(a.Equals(same)).IsTrue();
        await Assert.That(a.GetHashCode()).IsEqualTo(same.GetHashCode());

        await Assert.That(a.Equals(new SignalKNotificationAcknowledger(api, monitor, "id-2", true, true))).IsFalse();
        await Assert.That(a.Equals(new SignalKNotificationAcknowledger(api, monitor, "id-1", false, true))).IsFalse();
        await Assert.That(a.Equals(new SignalKNotificationAcknowledger(api, monitor, "id-1", true, false))).IsFalse();
        await Assert.That(a.Equals(new SignalKNotificationAcknowledger(new ScriptedApi(), monitor, "id-1", true, true))).IsFalse();
        await Assert.That(a.Equals(new SignalKNotificationAcknowledger(api, TestNotificationMonitor.Create(), "id-1", true, true))).IsFalse();
        await Assert.That(a.Equals(null)).IsFalse();
    }

    private static SignalKNotificationAcknowledger New(INotificationsApi api) =>
        new(api, TestNotificationMonitor.Create(), "id-1", canAcknowledge: true, canSilence: true);

    /// <summary>Records acknowledge / silence calls; returns
    /// <see cref="Result"/> or throws <see cref="Throw"/>.</summary>
    private sealed class ScriptedApi : INotificationsApi
    {
        public List<string> Calls { get; } = [];
        public ApiResult Result { get; init; } = ApiResult.Ok;
        public Exception? Throw { get; init; }

        public Task<ApiResult> AcknowledgeAsync(string notificationId, CancellationToken ct = default) =>
            Respond($"ack:{notificationId}");

        public Task<ApiResult> SilenceAsync(string notificationId, CancellationToken ct = default) =>
            Respond($"silence:{notificationId}");

        private Task<ApiResult> Respond(string call)
        {
            Calls.Add(call);
            return Throw is null ? Task.FromResult(Result) : Task.FromException<ApiResult>(Throw);
        }

        public Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiResult> ClearAsync(string notificationId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiResult<string>> ReadStateAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ApiResult<string>.Fail("not found", 404));

        public Task<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>> ListActiveAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}

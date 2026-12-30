using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Settings;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests.Components;

/// <summary>The two self-tests among the support tools.</summary>
public sealed class DiagnosticsCardTests
{
    private static (IRenderedComponent<DiagnosticsCard> Card, FakeToastService Toasts) Render(BunitContext ctx,
        INotificationsApi api)
    {
        var toasts = new FakeToastService();
        ctx.Services.AddSingleton<IToastService>(toasts);
        ctx.Services.AddSingleton<ClientErrorRelay>();
        ctx.Services.AddSingleton(api);
        return (ctx.Render<DiagnosticsCard>(), toasts);
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<DiagnosticsCard> card, int index) =>
        card.FindAll("button")[index];

    [Test]
    public async Task WhileTheLogIsSent_ASecondTapSendsNothing()
    {
        await using var ctx = new BunitContext();
        var relay = ctx.JSInterop.SetupVoid("__onaErrorRelay.report", _ => true);
        var (card, _) = Render(ctx, NoopNotificationsApi.Instance);

        var first = Button(card, 0).ClickAsync(new());
        await Assert.That(Button(card, 0).TextContent.Trim()).IsEqualTo("Sending...");
        await Button(card, 0).ClickAsync(new());

        await Assert.That(relay.Invocations.Count).IsEqualTo(1);
        relay.SetVoidResult();
        await first;
        await Assert.That(Button(card, 0).TextContent.Trim()).IsEqualTo("Send test log");
    }

    [Test]
    [Arguments("no login", "no login")]
    [Arguments(null, "unknown error")]
    public async Task ATestNotification_IsSentOnce_AndAFailureSaysWhy(string? error, string said)
    {
        await using var ctx = new BunitContext();
        var api = new HeldNotifications();
        var (card, toasts) = Render(ctx, api);

        var first = Button(card, 1).ClickAsync(new());
        await Assert.That(Button(card, 1).TextContent.Trim()).IsEqualTo("Sending...");
        await Button(card, 1).ClickAsync(new());
        await Assert.That(api.Raised).IsEqualTo(1);

        api.Answer.SetResult(ApiResult<string>.Fail(error));
        await first;

        await Assert.That(toasts.Shown).IsEquivalentTo([(ToastLevel.Error, $"Test notification failed: {said}")]);
    }

    /// <summary>Answers a raised notification when the test says.</summary>
    private sealed class HeldNotifications : INotificationsApi
    {
        public TaskCompletionSource<ApiResult<string>> Answer { get; } = new();
        public int Raised { get; private set; }

        public Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default)
        {
            Raised++;
            return Answer.Task;
        }

        public Task<ApiResult> AcknowledgeAsync(string notificationId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiResult> SilenceAsync(string notificationId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiResult> ClearAsync(string notificationId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiResult<string>> ReadStateAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>> ListActiveAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}

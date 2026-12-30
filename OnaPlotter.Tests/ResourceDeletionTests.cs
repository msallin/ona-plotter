using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests;

/// <summary>What the helm is told of a delete that did not end well.</summary>
public class ResourceDeletionTests
{
    private readonly FakeToastService _toasts = new();

    [Test]
    public async Task ADeleteThatThrows_IsTold_AndCountsAsNotGone()
    {
        bool isGone = await _toasts.DeleteAsync("note", "Fuel", () => throw new InvalidOperationException("no address"));

        await Assert.That(isGone).IsFalse();
        await Assert.That(_toasts.Shown.Single().Level).IsEqualTo(ToastLevel.Error);
        await Assert.That(_toasts.Shown.Single().Message).Contains("Delete note 'Fuel'");
    }

    [Test]
    public async Task ARefusalWithoutAReason_SaysThatTheServerRefused()
    {
        bool isGone = await _toasts.DeleteAsync("note", "Fuel", () => Task.FromResult(ApiResult.Fail(statusCode: 403)));

        await Assert.That(isGone).IsFalse();
        await Assert.That(_toasts.Shown.Single().Message).IsEqualTo("Delete note 'Fuel' failed: server rejected");
    }
}

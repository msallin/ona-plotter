using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>What the helm is told of a server command that went through or
/// did not (<see cref="ToastCommands"/>).</summary>
public class ToastCommandsTests
{
    private static async Task<(bool Done, List<(ToastLevel, string)> Told)> RunAsync(ApiResult answer, string? success)
    {
        var toasts = new FakeToastService();
        bool done = await toasts.CommandAsync("Navigate", () => Task.FromResult(answer), success);
        return (done, toasts.Shown);
    }

    [Test]
    [Arguments("no route", "Navigate failed: no route")]
    [Arguments(null, "Navigate failed: server rejected")]
    public async Task A_Refused_Command_Is_One_Error(string? reason, string told)
    {
        var r = await RunAsync(ApiResult.Fail(reason), success: "Navigating");

        await Assert.That(r.Done).IsFalse();
        await Assert.That(r.Told).IsEquivalentTo([(ToastLevel.Error, told)]);
    }

    [Test]
    public async Task A_Refused_Write_Tells_The_Servers_Reason()
    {
        var toasts = new FakeToastService();

        bool done = await toasts.CommandAsync("Save note",
            () => Task.FromResult(ResourceWriteResult<SignalkNote>.Refused("read only")), success: "Saved");

        await Assert.That(done).IsFalse();
        await Assert.That(toasts.Shown).IsEquivalentTo([(ToastLevel.Error, "Save note failed: read only")]);
    }

    [Test]
    public async Task A_Command_That_Throws_Is_One_Error()
    {
        var toasts = new FakeToastService();

        bool done = await toasts.CommandAsync("Navigate",
            () => Task.FromException<ApiResult>(new InvalidOperationException("broken")), success: "Navigating");

        await Assert.That(done).IsFalse();
        await Assert.That(toasts.Shown).IsEquivalentTo([(ToastLevel.Error, "Navigate failed")]);
    }

    [Test]
    public async Task A_Command_That_Went_Through_Tells_Its_Success_When_It_Has_One()
    {
        var told = await RunAsync(ApiResult.Ok, success: "Navigating");
        var quiet = await RunAsync(ApiResult.Ok, success: null);

        await Assert.That((told.Done, quiet.Done)).IsEqualTo((true, true));
        await Assert.That(told.Told).IsEquivalentTo([(ToastLevel.Success, "Navigating")]);
        await Assert.That(quiet.Told).IsEmpty();
    }
}

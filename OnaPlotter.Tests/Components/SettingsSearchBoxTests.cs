using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Components.Settings;

namespace OnaPlotter.Tests.Components;

/// <summary>"Find a setting" hands what is typed to the page's filter.</summary>
public sealed class SettingsSearchBoxTests
{
    [Test]
    public async Task TypingAndClearing_GoToTheFilter()
    {
        await using var ctx = new BunitContext();
        var filter = ctx.JSInterop.SetupVoid("onaSettingsFilter", _ => true).SetVoidResult();
        var input = ctx.Render<SettingsSearchBox>().Find("input");

        await input.InputAsync(new() { Value = "depth" });
        await input.InputAsync(new() { Value = "" });

        await Assert.That(string.Join("|", filter.Invocations.Select(i => i.Arguments[0]))).IsEqualTo("depth|");
    }

    // The page's script is not there yet, or the tab is closing.
    [Test]
    [MethodDataSource(nameof(Failures))]
    public async Task AFilterThatCannotRun_LeavesTheBoxAsTyped(Exception failure)
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.SetupVoid("onaSettingsFilter", _ => true).SetException(failure);
        var box = ctx.Render<SettingsSearchBox>();

        await box.Find("input").InputAsync(new() { Value = "depth" });

        await Assert.That(box.Find("input").GetAttribute("value")).IsEqualTo("depth");
    }

    public static IEnumerable<Func<Exception>> Failures()
    {
        yield return () => new JSException("onaSettingsFilter is not defined");
        yield return () => new JSDisconnectedException("tab closing");
    }
}

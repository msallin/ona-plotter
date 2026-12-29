using Bunit;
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
}

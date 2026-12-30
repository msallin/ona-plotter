using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>A section that reads its own settings (<see cref="SettingsSection"/>)
/// shows a change made elsewhere, until it is gone.</summary>
public class SettingsSectionTests
{
    [Test]
    public async Task A_Change_Made_Elsewhere_Is_Shown_While_The_Section_Is_There()
    {
        await using var ctx = new BunitContext();
        var settings = new FakeSettings();
        ctx.Services.AddSingleton<IAppSettings>(settings);
        var cut = ctx.Render<HudsSection>();
        cut.Find(".section-toggle").Click();
        bool BigScreen() => cut.FindAll(".chart-item")
            .Single(r => r.TextContent.Contains("Big screen mode")).QuerySelector("input")!.HasAttribute("checked");
        await Assert.That(BigScreen()).IsFalse();

        await cut.InvokeAsync(() => settings.SetBigTypeAsync(true));
        await Assert.That(BigScreen()).IsTrue();

        await ctx.DisposeComponentsAsync();
        await Assert.That(settings.HasSettingsSubscribers).IsFalse();
    }
}

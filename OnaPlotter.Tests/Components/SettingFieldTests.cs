using Bunit;
using OnaPlotter.Components.Settings;

namespace OnaPlotter.Tests.Components;

public class SettingFieldTests
{
    [Test]
    public async Task More_OpensAndClosesInPlace_AndStaysFindableWhileClosed()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<SettingField>(p => p.Add(f => f.Name, "Heading source")
            .Add(f => f.More, "navigation.headingTrue"));
        await Assert.That(cut.Find(".setting-details").HasAttribute("hidden")).IsTrue();
        await Assert.That(cut.Find(".setting-details").TextContent).Contains("navigation.headingTrue");

        cut.Find(".setting-more").Click();
        await Assert.That(cut.Find(".setting-details").HasAttribute("hidden")).IsFalse();
        await Assert.That(cut.Find(".setting-more").GetAttribute("aria-expanded")).IsEqualTo("true");

        cut.Find(".setting-more").Click();
        await Assert.That(cut.Find(".setting-details").HasAttribute("hidden")).IsTrue();
    }

    [Test]
    public async Task WithoutMore_ThereIsNoButton()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<SettingField>(p => p.Add(f => f.Name, "Theme"));
        await Assert.That(cut.FindAll(".setting-more").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".setting-name").TextContent.Trim()).IsEqualTo("Theme");
    }
}

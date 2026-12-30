using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Layout;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the sidebar: the pages it leads to, the one it marks as
/// open, and the button that folds it to a rail.
/// </summary>
public class NavMenuTests
{
    private static (IRenderedComponent<NavMenu> cut, FakeSettings settings) Render(BunitContext ctx)
    {
        var settings = new FakeSettings();
        ctx.Services.AddSingleton<IAppSettings>(settings);
        return (ctx.Render<NavMenu>(), settings);
    }

    [Test]
    public async Task EveryEntry_HasItsAddressTitleAndIcon()
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx);

        var links = cut.FindAll("nav a.nav-link");

        await Assert.That(links.Select(a => (a.GetAttribute("href"), a.GetAttribute("title"), a.TextContent.Trim())))
            .IsEquivalentTo(new (string?, string?, string)[]
            {
                ("", "Dashboard", "Dashboard"),
                ("map", "Chart", "Chart"),
                ("sailsteer", "SailSteer", "SailSteer"),
                ("wind", "Wind", "Wind"),
                ("history", "History", "History"),
                ("stats", "Stats", "Stats"),
                ("resources", "Resources", "Resources"),
                ("settings", "Settings", "Settings"),
            }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(links.Select(a => a.QuerySelector(".nav-icon svg")!.InnerHtml).Distinct().Count())
            .IsEqualTo(links.Count);
    }

    [Test]
    [Arguments("", "Dashboard")]
    [Arguments("map", "Chart")]
    public async Task OnlyTheOpenPage_IsMarked(string address, string title)
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx);

        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(address);

        await cut.WaitForAssertionAsync(async () => await Assert.That(
            cut.FindAll("a.nav-link.active").Select(a => a.GetAttribute("title")!)).IsEquivalentTo([title]));
    }

    [Test]
    public async Task CollapseButton_FoldsTheSidebarAndOffersToExpandIt()
    {
        using var ctx = new BunitContext();
        var (cut, settings) = Render(ctx);
        var button = () => cut.Find(".nav-collapse-btn");
        var openIcon = button().QuerySelector("svg")!.InnerHtml;

        await button().ClickAsync(new());
        settings.InvokeOnSettingsChanged();

        await Assert.That(settings.SidebarCollapsed).IsTrue();
        await Assert.That(button().GetAttribute("title")).IsEqualTo("Expand menu");
        await Assert.That(button().GetAttribute("aria-pressed")).IsEqualTo("true");
        await Assert.That(button().QuerySelector("svg")!.InnerHtml).IsNotEqualTo(openIcon);
    }
}

using Bunit;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>What the Map page adds to its HUD: the last heading, and the choice
/// of a card that goes to a setting. The cards themselves are in the
/// Hud*CardTests.</summary>
public class MapPageHudTests
{
    [Test]
    public async Task The_Needle_Stays_Where_It_Was_While_The_Heading_Is_Away()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await Assert.That(page.Cut.FindAll(".compass-rose")).IsEmpty();
        await page.ReceiveAsync("vessels.self", ("navigation.headingTrue", "1.5"));
        await page.Until(() => page.Cut.FindAll(".compass-rose").Count == 1);
        string needle = await page.Cut.InvokeAsync(Needle);

        await page.ReceiveAsync("vessels.self", ("navigation.headingTrue", "null"), ("navigation.speedOverGround", "3"));
        await page.Until(() => page.Signalk.Data.HeadingReading is null);
        page.PassDataTick();

        await Assert.That(await page.Cut.InvokeAsync(Needle)).IsEqualTo(needle);

        string Needle() => page.Cut.Find(".compass-rose").GetAttribute("style")!;
    }

    [Test]
    public async Task The_Position_Can_Be_Shown_In_Another_Format_From_Its_Card()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        page.Settings.ExpandAllHud = true;
        await page.Cut.InvokeAsync(page.Settings.InvokeOnSettingsChanged);
        var before = page.Settings.PositionFormat;

        await page.ClickElementAsync(".hud-position-format");

        await Assert.That(page.Settings.PositionFormat).IsEqualTo(before.Next());
    }
}

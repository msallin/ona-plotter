using Bunit;
using Microsoft.AspNetCore.Components;
using OnaPlotter.Components.Shared;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>A stored item's actions stand in one order wherever it is listed or
/// shown; what does not apply is left out.</summary>
public class ItemActionsTests
{
    private static readonly string[] All = ["Lead", "Navigate", "Extra", "Show", "Points", "Edit", "Share", "Export", "Delete"];

    private static IRenderedComponent<ItemActions> Render(Bunit.BunitContext ctx, List<string> fired, Func<string, bool> has) =>
        ctx.Render<ItemActions>(p =>
        {
            EventCallback Handler(string name) => EventCallback.Factory.Create(ctx, () => fired.Add(name));
            p.Add(x => x.Of, "Waypoint");
            if (has("Lead")) p.Add(x => x.Lead, "<button>Lead</button>");
            if (has("Navigate")) p.Add(x => x.OnNavigate, Handler("Navigate"));
            if (has("Extra")) p.AddChildContent("<button>Extra</button>");
            if (has("Show")) p.Add(x => x.OnShow, Handler("Show"));
            if (has("Points")) p.Add(x => x.OnPoints, Handler("Points"));
            if (has("Edit")) p.Add(x => x.OnEdit, Handler("Edit"));
            if (has("Share")) p.Add(x => x.OnShare, Handler("Share"));
            if (has("Export")) p.Add(x => x.OnExport, Handler("Export"));
            if (has("Delete")) p.Add(x => x.OnDelete, Handler("Delete"));
        });

    private static string[] Read(IRenderedComponent<ItemActions> cut) =>
        [.. cut.FindAll("button").Select(b => b.TextContent.Trim())];

    [Test]
    public async Task Every_Action_Stands_In_Its_Place_And_Reaches_Its_Handler()
    {
        using var ctx = new Bunit.BunitContext();
        var fired = new List<string>();

        var cut = Render(ctx, fired, _ => true);

        await Assert.That(Read(cut)).IsEquivalentTo(All, CollectionOrdering.Matching);
        var group = cut.Find(".item-actions");
        await Assert.That((group.GetAttribute("role"), group.GetAttribute("aria-label"))).IsEqualTo(("group", "Waypoint actions"));
        string[] handled = [.. All.Except(["Lead", "Extra"])];
        foreach (string action in handled) cut.FindAll("button").Single(b => b.TextContent.Trim() == action).Click();
        await Assert.That(fired).IsEquivalentTo(handled, CollectionOrdering.Matching);
        await Assert.That(cut.FindAll("button.map-btn-danger").Select(b => b.TextContent.Trim())).IsEquivalentTo(["Delete"]);
    }

    [Test]
    [Arguments("Navigate")]
    [Arguments("Show")]
    [Arguments("Edit")]
    [Arguments("Delete")]
    public async Task An_Action_Without_A_Handler_Is_Left_Out(string missing)
    {
        using var ctx = new Bunit.BunitContext();

        var cut = Render(ctx, [], name => name != missing);

        await Assert.That(Read(cut)).IsEquivalentTo(All.Where(name => name != missing), CollectionOrdering.Matching);
    }
}

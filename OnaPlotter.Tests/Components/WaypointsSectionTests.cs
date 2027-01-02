using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for WaypointsSection. Like RoutesSection, the row
/// has Navigate / Show / Edit / Share / Delete actions; tests pin the wiring. The page asks
/// before it edits or deletes.
/// </summary>
public class WaypointsSectionTests
{
    private static SignalkWaypoint Wp(string id, string? name = null) =>
        new() { Id = id, Name = name };

    [Test]
    public async Task Hidden_When_No_Waypoints()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<WaypointsSection>();
        await Assert.That(cut.Markup.Trim()).IsEqualTo("");
    }

    // Some hundred waypoints are no rarity, and the panel renders every few
    // seconds while it is open.
    [Test]
    public async Task TheRows_AreRenderedAsTheyComeIntoView()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<WaypointsSection>(p => p.Add(x => x.Waypoints, new[] { Wp("w1", "Alpha"), Wp("w2", "Bravo") }));
        cut.Find(".section-toggle").Click();

        var list = cut.FindComponent<Virtualize<SignalkWaypoint>>().Instance;
        // The estimate is the least height of a row in the stylesheet.
        await Assert.That(AppCss.Declarations(".chart-item.chart-item-virtual")["min-height"])
            .IsEqualTo(FormattableString.Invariant($"{list.ItemSize}px"));
        await Assert.That(string.Join(",", cut.FindAll(".chart-item-virtual .chart-name").Select(n => n.TextContent)))
            .IsEqualTo("Alpha,Bravo");
    }

    // The rows are virtualized over a collection; the page may hand in any list.
    [Test]
    public async Task AListThatIsNoCollection_IsListedToo()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<WaypointsSection>(p => p.Add(x => x.Waypoints, new ReadOnlyList<SignalkWaypoint>([Wp("w1", "Alpha")])));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Find(".chart-name").TextContent).IsEqualTo("Alpha");
    }

    private sealed class ReadOnlyList<T>(T[] items) : IReadOnlyList<T>
    {
        public T this[int index] => items[index];
        public int Count => items.Length;
        public IEnumerator<T> GetEnumerator() => items.AsEnumerable().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("  ")]
    public async Task AWaypointWithoutAName_IsCalledByItsShortId(string? name)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<WaypointsSection>(p => p.Add(x => x.Waypoints, new[] { Wp("abcdef123456", name) }));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Find(".chart-name").TextContent).IsEqualTo("abcdef12");
    }

    [Test]
    [Arguments("Navigate", "navigate w1 Harbor")]
    [Arguments("Edit", "edit w1 Harbor")] // the page opens its dialog: no JS prompt
    [Arguments("Show", "focus w1 Harbor")]
    [Arguments("Share", "share w1 Harbor")]
    public async Task ActionButtons_FireWithTheSameWaypoint(string title, string expected)
    {
        using var ctx = new Bunit.BunitContext();
        var fired = new List<string>();
        var cut = ctx.Render<WaypointsSection>(p => p
            .Add(x => x.Waypoints, new[] { Wp("w1", "Harbor") })
            .Add(x => x.OnNavigate, w => fired.Add($"navigate {w.Id} {w.Name}"))
            .Add(x => x.OnEdit, w => fired.Add($"edit {w.Id} {w.Name}"))
            .Add(x => x.OnFocus, w => fired.Add($"focus {w.Id} {w.Name}"))
            .Add(x => x.OnShare, w => fired.Add($"share {w.Id} {w.Name}")));

        cut.Find(".section-toggle").Click();
        cut.FindAll(".item-actions button").Single(b => b.TextContent.Trim() == title).Click();

        await Assert.That(fired).IsEquivalentTo(new[] { expected });
    }

    // A MOB's pin is history: it is steered to, looked at and handed on.
    [Test]
    public async Task A_Mobs_Row_Has_No_Edit_And_No_Delete()
    {
        using var ctx = new Bunit.BunitContext();
        var mob = Wp("m1", "MOB");
        mob.IsMob = true;
        var cut = ctx.Render<WaypointsSection>(p => p.Add(x => x.Waypoints, new[] { mob }));
        cut.Find(".section-toggle").Click();

        await Assert.That(string.Join("|", cut.FindAll(".item-actions button").Select(b => b.TextContent.Trim())))
            .IsEqualTo("Navigate|Show|Share");
    }

    // The page asks, for its popups as well.
    [Test]
    public async Task TheDeleteButton_HandsTheRowToThePage_Unasked()
    {
        using var ctx = new Bunit.BunitContext();
        var handed = new List<string>();
        var cut = ctx.Render<WaypointsSection>(p => p
            .Add(x => x.Waypoints, new[] { Wp("w1", "Harbor") })
            .Add(x => x.OnDelete, EventCallback.Factory.Create<SignalkWaypoint>(this, i => handed.Add(i.Id))));
        cut.Find(".section-toggle").Click();

        await cut.FindAll(".item-actions button").Single(b => b.TextContent.Trim() == "Delete").ClickAsync(new());

        await Assert.That(string.Join(",", handed)).IsEqualTo("w1");
    }
}

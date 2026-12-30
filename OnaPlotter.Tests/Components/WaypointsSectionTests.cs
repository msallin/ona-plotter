using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for WaypointsSection. Like RoutesSection, the row
/// has Go / Edit / Delete actions; tests pin the wiring plus the
/// JS prompt()-driven rename flow. Delete routes through
/// IConfirmationService (FakeConfirmationService for the test).
/// </summary>
public class WaypointsSectionTests
{
    private static SignalkWaypoint Wp(string id, string? name = null) =>
        new() { Id = id, Name = name };

    private static (Bunit.BunitContext ctx, FakeConfirmationService confirm) Context()
    {
        var ctx = new Bunit.BunitContext();
        var confirm = new FakeConfirmationService();
        ctx.Services.AddSingleton<IConfirmationService>(confirm);
        return (ctx, confirm);
    }

    [Test]
    public async Task Hidden_When_No_Waypoints()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<WaypointsSection>();
        await Assert.That(cut.Markup.Trim()).IsEqualTo("");
    }

    // Some hundred waypoints are no rarity, and the panel renders every few
    // seconds while it is open.
    [Test]
    public async Task TheRows_AreRenderedAsTheyComeIntoView()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<WaypointsSection>(p => p.Add(x => x.Waypoints, new[] { Wp("w1", "Alpha"), Wp("w2", "Bravo") }));
        cut.Find(".section-toggle").Click();

        var list = cut.FindComponent<Virtualize<SignalkWaypoint>>().Instance;
        await Assert.That(list.ItemSize).IsEqualTo(56);
        await Assert.That(string.Join(",", cut.FindAll(".chart-item-virtual .chart-name").Select(n => n.TextContent)))
            .IsEqualTo("Alpha,Bravo");
    }

    // The rows are virtualized over a collection; the page may hand in any list.
    [Test]
    public async Task AListThatIsNoCollection_IsListedToo()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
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
        var (ctx, confirm) = Context();
        confirm.AutoConfirm = false;
        using var _ctx = ctx;
        var cut = ctx.Render<WaypointsSection>(p => p.Add(x => x.Waypoints, new[] { Wp("abcdef123456", name) }));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Find(".chart-name").TextContent).IsEqualTo("abcdef12");
        cut.Find(".route-action-danger").Click();
        await Assert.That(confirm.LastMessage).IsEqualTo("Delete waypoint 'abcdef12'?");
    }

    [Test]
    [Arguments("Navigate to this waypoint", "navigate w1 Harbor")]
    [Arguments("Edit name, position and description", "edit w1 Harbor")] // the page opens its dialog: no JS prompt
    [Arguments("Center the map on this waypoint", "focus w1 Harbor")]
    public async Task ActionButtons_FireWithTheSameWaypoint(string title, string expected)
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var fired = new List<string>();
        var cut = ctx.Render<WaypointsSection>(p => p
            .Add(x => x.Waypoints, new[] { Wp("w1", "Harbor") })
            .Add(x => x.OnNavigate, w => fired.Add($"navigate {w.Id} {w.Name}"))
            .Add(x => x.OnEdit, w => fired.Add($"edit {w.Id} {w.Name}"))
            .Add(x => x.OnFocus, w => fired.Add($"focus {w.Id} {w.Name}")));

        cut.Find(".section-toggle").Click();
        cut.Find($"button[title='{title}']").Click();

        await Assert.That(fired).IsEquivalentTo(new[] { expected });
    }

    [Test]
    public async Task DeleteButton_ConfirmAccepted_Fires_OnDelete()
    {
        var (ctx, confirm) = Context();
        using var _ctx = ctx;
        confirm.AutoConfirm = true;
        SignalkWaypoint? captured = null;
        var cut = ctx.Render<WaypointsSection>(p => p
            .Add(x => x.Waypoints, new[] { Wp("w1", "Harbor") })
            .Add(x => x.OnDelete, EventCallback.Factory.Create<SignalkWaypoint>(
                this, w => captured = w)));
        cut.Find(".section-toggle").Click();

        cut.Find("button[title='Delete waypoint']").Click();
        await Assert.That(captured).IsNotNull();
        await Assert.That(captured!.Id).IsEqualTo("w1");
    }

    [Test]
    public async Task DeleteButton_ConfirmDeclined_DoesNotFire()
    {
        var (ctx, confirm) = Context();
        using var _ctx = ctx;
        confirm.AutoConfirm = false;
        bool fired = false;
        var cut = ctx.Render<WaypointsSection>(p => p
            .Add(x => x.Waypoints, new[] { Wp("w1", "Harbor") })
            .Add(x => x.OnDelete, EventCallback.Factory.Create<SignalkWaypoint>(
                this, _ => fired = true)));
        cut.Find(".section-toggle").Click();

        cut.Find("button[title='Delete waypoint']").Click();
        await Assert.That(fired).IsFalse();
    }
}

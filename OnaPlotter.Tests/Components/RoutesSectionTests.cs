using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for RoutesSection. The section has four action
/// buttons (Go, Points, Edit, Delete) so the wiring between the row-local
/// callbacks and the parent's OnToggle / OnEdit / OnNavigate /
/// OnDelete is worth pinning - misrouting any of them silently
/// activates the wrong flow.
///
/// Delete goes through <see cref="IConfirmationService"/>. We
/// register <see cref="FakeConfirmationService"/> and flip its
/// <c>AutoConfirm</c> per test to exercise the accept / decline
/// paths.
/// </summary>
public class RoutesSectionTests
{
    private static SignalkRoute Route(string id, string? name = null, double? distanceMeters = null) =>
        new() { Id = id, Name = name, Distance = distanceMeters };

    /// <summary>Builds a bUnit TestContext with a FakeConfirmationService
    /// registered. Returns the context + fake so tests can flip
    /// AutoConfirm.</summary>
    private static (Bunit.BunitContext ctx, FakeConfirmationService confirm) Context()
    {
        var ctx = new Bunit.BunitContext();
        var confirm = new FakeConfirmationService();
        ctx.Services.AddSingleton<IConfirmationService>(confirm);
        return (ctx, confirm);
    }

    [Test]
    public async Task Hidden_When_No_Routes()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<RoutesSection>();
        await Assert.That(cut.Markup.Trim()).IsEqualTo("");
    }

    [Test]
    public async Task ShowsRouteName_OrFallsBackToShortId()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("abcd1234-rest", "My Passage"), Route("aabbccdd-x"), Route("11223344-x", " ") }));
        cut.Find(".section-toggle").Click();

        await Assert.That(string.Join(",", cut.FindAll(".chart-name").Select(n => n.TextContent)))
            .IsEqualTo("My Passage,aabbccdd,11223344");
    }

    [Test]
    public async Task ATemporaryRoute_IsCalledSo()
    {
        var body = JsonNode.Parse("""
            {"name":"Day sail","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]}}}
            """)!.AsObject();
        TemporaryRoute.Set(body, "Day sail", "r1");
        var copy = body.Deserialize(SignalkJsonContext.Default.SignalkRoute)!;
        copy.Id = "copy";
        copy.Stored = JsonSerializer.SerializeToElement(body, SignalkJsonContext.Default.JsonObject);
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<RoutesSection>(p => p.Add(x => x.Routes, new[] { copy }));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Find(".chart-name").TextContent).IsEqualTo("Day sail (temporary)");
    }

    [Test]
    public async Task DistanceRendered_WhenProvided_ConvertedToNm()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("r", "R", distanceMeters: 1852 * 12.5) }));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Markup).Contains("12.5 nm");
    }

    [Test]
    public async Task Toggle_Click_Fires_OnToggle_WithEnabledTrue()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        (SignalkRoute route, bool enabled)? captured = null;
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("r1", "R1") })
            .Add(x => x.OnToggle, EventCallback.Factory.Create<(SignalkRoute, bool)>(
                this, t => captured = t)));
        cut.Find(".section-toggle").Click();

        cut.Find("input[type='checkbox']").Change(true);
        await Assert.That(captured).IsNotNull();
        await Assert.That(captured!.Value.route.Id).IsEqualTo("r1");
        await Assert.That(captured.Value.enabled).IsTrue();
    }

    [Test]
    [Arguments(0, "navigate r1")]
    [Arguments(1, "points r1")]
    [Arguments(2, "edit r1")]
    public async Task ActionButtons_FireWithTheSameRoute(int button, string expected)
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var fired = new List<string>();
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("r1", "R1") })
            .Add(x => x.OnNavigate, r => fired.Add($"navigate {r.Id}"))
            .Add(x => x.OnPoints, r => fired.Add($"points {r.Id}"))
            .Add(x => x.OnEdit, r => fired.Add($"edit {r.Id}")));

        cut.Find(".section-toggle").Click();
        cut.FindAll(".route-action-btn")[button].Click();

        await Assert.That(fired).IsEquivalentTo(new[] { expected });
    }

    [Test]
    public async Task DeleteButton_ConfirmAccepted_Fires_OnDelete()
    {
        var (ctx, confirm) = Context();
        using var _ctx = ctx;
        confirm.AutoConfirm = true;
        SignalkRoute? captured = null;
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("r1", "R1") })
            .Add(x => x.OnDelete, EventCallback.Factory.Create<SignalkRoute>(
                this, r => captured = r)));
        cut.Find(".section-toggle").Click();

        cut.FindAll(".route-action-btn")[3].Click();

        await Assert.That(captured).IsNotNull();
        await Assert.That(captured!.Id).IsEqualTo("r1");
        await Assert.That(confirm.CallCount).IsEqualTo(1);
    }

    [Test]
    public async Task DeleteButton_ConfirmDeclined_DoesNotFire_OnDelete()
    {
        var (ctx, confirm) = Context();
        using var _ctx = ctx;
        confirm.AutoConfirm = false;
        bool fired = false;
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("r1", "R1") })
            .Add(x => x.OnDelete, EventCallback.Factory.Create<SignalkRoute>(
                this, _ => fired = true)));
        cut.Find(".section-toggle").Click();

        cut.FindAll(".route-action-btn")[3].Click();
        await Assert.That(fired).IsFalse();
    }

    [Test]
    public async Task ARoutesLength_IsInTheHelmsDistances()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var units = ctx.ShowIn(UnitSystem.NauticalMetric);
        var cut = ctx.Render<RoutesSection>(p => p.Add(x => x.Routes, new[] { Route("r1", "Home", 18_520) }));
        cut.Find(".section-toggle").Click();
        await Assert.That(cut.Find(".chart-desc").TextContent).IsEqualTo("10.0 nm");
        units.Set(UnitSystem.Metric);
        await Assert.That(cut.Find(".chart-desc").TextContent).IsEqualTo("18.5 km");
    }
}

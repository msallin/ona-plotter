using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.Components;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for RoutesSection. The section has four action
/// buttons (Navigate, Points, Edit, Delete) so the wiring between the row-local
/// callbacks and the parent's OnToggle / OnEdit / OnNavigate /
/// OnDelete is worth pinning - misrouting any of them silently
/// activates the wrong flow.
/// </summary>
public class RoutesSectionTests
{
    private static SignalkRoute Route(string id, string? name = null, double? distanceMeters = null) =>
        new() { Id = id, Name = name, Distance = distanceMeters };

    [Test]
    public async Task Hidden_When_No_Routes()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<RoutesSection>();
        await Assert.That(cut.Markup.Trim()).IsEqualTo("");
    }

    [Test]
    public async Task ShowsRouteName_OrFallsBackToShortId()
    {
        using var ctx = new Bunit.BunitContext();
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
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<RoutesSection>(p => p.Add(x => x.Routes, new[] { copy }));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Find(".chart-name").TextContent).IsEqualTo("Day sail (temporary)");
    }

    [Test]
    public async Task DistanceRendered_WhenProvided_ConvertedToNm()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("r", "R", distanceMeters: 1852 * 12.5) }));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Markup).Contains("12.5 nm");
    }

    [Test]
    public async Task Toggle_Click_Fires_OnToggle_WithEnabledTrue()
    {
        using var ctx = new Bunit.BunitContext();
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
    [Arguments("Navigate", "navigate r1")]
    [Arguments("Show", "show r1")]
    [Arguments("Points", "points r1")]
    [Arguments("Edit", "edit r1")]
    public async Task ActionButtons_FireWithTheSameRoute(string button, string expected)
    {
        using var ctx = new Bunit.BunitContext();
        var fired = new List<string>();
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("r1", "R1") })
            .Add(x => x.OnNavigate, r => fired.Add($"navigate {r.Id}"))
            .Add(x => x.OnFocus, r => fired.Add($"show {r.Id}"))
            .Add(x => x.OnPoints, r => fired.Add($"points {r.Id}"))
            .Add(x => x.OnEdit, r => fired.Add($"edit {r.Id}")));

        cut.Find(".section-toggle").Click();
        cut.FindAll(".item-actions button").Single(b => b.TextContent.Trim() == button).Click();

        await Assert.That(fired).IsEquivalentTo(new[] { expected });
    }

    // The page asks, for its popups as well.
    [Test]
    public async Task TheDeleteButton_HandsTheRowToThePage_Unasked()
    {
        using var ctx = new Bunit.BunitContext();
        var handed = new List<string>();
        var cut = ctx.Render<RoutesSection>(p => p
            .Add(x => x.Routes, new[] { Route("r1", "R1") })
            .Add(x => x.OnDelete, EventCallback.Factory.Create<SignalkRoute>(this, i => handed.Add(i.Id))));
        cut.Find(".section-toggle").Click();

        await cut.FindAll(".item-actions button").Single(b => b.TextContent.Trim() == "Delete").ClickAsync(new());

        await Assert.That(string.Join(",", handed)).IsEqualTo("r1");
    }

    [Test]
    public async Task ARoutesLength_IsInTheHelmsDistances()
    {
        using var ctx = new Bunit.BunitContext();
        var units = ctx.ShowIn(UnitSystem.NauticalMetric);
        var cut = ctx.Render<RoutesSection>(p => p.Add(x => x.Routes, new[] { Route("r1", "Home", 18_520) }));
        cut.Find(".section-toggle").Click();
        await Assert.That(cut.Find(".chart-desc").TextContent).IsEqualTo("10.0 nm");
        units.Set(UnitSystem.Metric);
        await Assert.That(cut.Find(".chart-desc").TextContent).IsEqualTo("18.5 km");
    }
}

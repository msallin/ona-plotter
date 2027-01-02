using OnaPlotter.Tests.Services.Routes;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Resources;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Resources page's active-route pin: what it shows and does, and that
/// it renders exactly when something it shows changes.
/// </summary>
public sealed class ActiveRoutePinTests
{
    [Test]
    public async Task FollowsTheRoute_AndGoesWithIt()
    {
        using var rig = new Rig();
        await Assert.That(rig.Cut.FindAll(".active-route-pin")).IsEmpty();

        rig.Client.Data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/abc");
        rig.Client.Data.ApplyString(SkPaths.Navigation.Course.ActiveRouteName, "Solent");
        rig.Client.Data.Apply(SkPaths.Navigation.Course.ActiveRoutePointIndex, 2);
        rig.Client.Data.Apply(SkPaths.Navigation.Course.ActiveRoutePointTotal, 8);
        rig.Client.Data.ApplyCourseNextPointPosition(50.7, -1.3);
        rig.Client.RaiseDataChanged();
        await Assert.That(rig.Cut.Find(".active-route-pin-name").TextContent).IsEqualTo("Solent");
        await Assert.That(rig.Cut.Find(".active-route-pin-progress").TextContent).IsEqualTo("WP 3 of 8");

        rig.Button("Show on chart").Click();
        await Assert.That(rig.Uri).EndsWith("/map?focus=route%3Aabc");

        rig.Client.Data.ClearCourse();
        rig.Client.RaiseDataChanged();
        await Assert.That(rig.Cut.FindAll(".active-route-pin")).IsEmpty();
    }

    [Test]
    public async Task Stop_ClearsTheCourse_AndTheButtonShowsThatItIsPending()
    {
        using var rig = new Rig();
        rig.Client.Connect();
        rig.Client.Data.ApplyCourseNextPointPosition(50.7, -1.3);
        rig.Client.RaiseDataChanged();
        await Assert.That(rig.Cut.Find(".active-route-pin-name").TextContent).IsEqualTo("Active route");

        rig.Button("Stop navigation").Click();

        await Assert.That(rig.Course.Calls).IsEquivalentTo(["clear"]);
        await Assert.That(rig.Button("Stopping...").HasAttribute("disabled")).IsTrue();
    }

    [Test]
    [Arguments("course is locked", "Stop navigation failed: course is locked")]
    [Arguments(null, "Stop navigation failed: server rejected")]
    public async Task ARefusedStop_SaysWhy(string? error, string told)
    {
        using var rig = new Rig();
        rig.Client.Connect();
        rig.Course.Command = _ => Task.FromResult(ApiResult.Fail(error, 500));
        rig.Client.Data.ApplyCourseNextPointPosition(50.7, -1.3);
        rig.Client.RaiseDataChanged();

        rig.Button("Stop navigation").Click();

        await Assert.That(rig.Toasts.Shown).IsEquivalentTo([(ToastLevel.Error, told)]);
        await Assert.That(rig.Button("Stop navigation").HasAttribute("disabled")).IsFalse();
    }

    // A second tap can land before the button is repainted as pending.
    [Test]
    public async Task ASecondTapOfStop_SaysThatOneIsUnderWay()
    {
        using var rig = new Rig();
        rig.Client.Connect();
        rig.Client.Data.ApplyCourseNextPointPosition(50.7, -1.3);
        rig.Client.RaiseDataChanged();

        rig.Button("Stop navigation").Click();
        rig.Button("Stopping...").Click();

        await Assert.That(rig.Course.Calls).IsEquivalentTo(["clear"]);
        await Assert.That(rig.Toasts.Shown).IsEquivalentTo([(ToastLevel.Info, StopNavigationFlow.StopAlreadyInProgress)]);
    }

    [Test]
    public async Task ARouteLinkWithoutAnId_OffersNoViewOnTheMap()
    {
        using var rig = new Rig();
        rig.Client.Data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/");
        rig.Client.Data.ApplyCourseNextPointPosition(50.7, -1.3);
        rig.Client.RaiseDataChanged();

        await Assert.That(rig.Cut.FindAll("button").Select(b => b.TextContent.Trim())).IsEquivalentTo(["Stop navigation"]);
    }

    [Test]
    public async Task TheDistanceReadsAsEverywhere_AndRendersOnlyWhenThatTextChanges()
    {
        using var rig = new Rig();
        rig.Client.Data.ApplyCourseNextPointPosition(50.7, -1.3);
        rig.Client.Data.Apply(SkPaths.Navigation.Course.CalcValues.Distance, 22_780);
        rig.Client.RaiseDataChanged();
        await Assert.That(rig.Cut.Find(".active-route-pin-meta").TextContent).IsEqualTo("12.3 nm to next");

        int renders = rig.Cut.RenderCount;
        rig.Client.Data.Apply(SkPaths.Navigation.Course.CalcValues.Distance, 22_830);
        rig.Client.RaiseDataChanged();
        await Assert.That(rig.Cut.RenderCount).IsEqualTo(renders);
    }

    private sealed class Rig : IDisposable
    {
        private readonly BunitContext _ctx = new();
        public FakeSignalkClient Client { get; } = new();
        public FakeCourseApi Course { get; } = new() { Command = FakeCourseApi.Accepting("clear") };
        public FakeToastService Toasts { get; } = new();
        public IRenderedComponent<ActiveRoutePin> Cut { get; }
        public string Uri => _ctx.Services.GetRequiredService<NavigationManager>().Uri;

        public Rig(UnitSystem? units = null)
        {
            _ctx.ShowIn(units ?? UnitSystem.NauticalMetric);
            _ctx.Services.AddSingleton<ISignalkClient>(Client);
            _ctx.Services.AddSingleton<IToastService>(Toasts);
            _ctx.Services.AddSingleton(Plotter.StopOf(Course, Client, _ => { }, new FakeTimeProvider()));
            Cut = _ctx.Render<ActiveRoutePin>();
        }

        public AngleSharp.Dom.IElement Button(string text) => Cut.FindAll("button").Single(b => b.TextContent.Trim() == text);

        public void Dispose() => _ctx.Dispose();
    }

    private static ActiveRoutePin.Banner Snap(
        bool active = true, string? href = "/resources/routes/abc", string? name = "Solent",
        int? idx = 2, int? total = 8, double? metres = 1852.0)
        => ActiveRoutePin.BannerOf(active, href, name, idx, total, metres, Unit.NauticalMiles);

    [Test]
    public async Task NoActiveCourse_IgnoresEveryOtherField()
    {
        // A stale href / distance left over after Stop must not keep the
        // gate re-rendering an already hidden banner.
        await Assert.That(Snap(active: false)).IsEqualTo(Snap(active: false, href: null, metres: 99));
        await Assert.That(Snap(active: false)).IsEqualTo(default(ActiveRoutePin.Banner));
    }

    [Test]
    public async Task SameDisplayedDistance_IsEqual()
    {
        // 1852 m and 1855 m both render "1.00 nm to next".
        await Assert.That(Snap(metres: 1852)).IsEqualTo(Snap(metres: 1855));
    }

    [Test]
    public async Task DisplayedDistanceChange_IsDifferent()
    {
        // 0.01 nm step = 18.5 m: one more visible tick on the banner.
        await Assert.That(Snap(metres: 1852)).IsNotEqualTo(Snap(metres: 1852 + 18.6));
    }

    [Test]
    public async Task RouteActivatedOrStopped_IsDifferent()
    {
        await Assert.That(Snap(active: true)).IsNotEqualTo(Snap(active: false));
    }

    [Test]
    public async Task HrefNameOrProgressChange_IsDifferent()
    {
        await Assert.That(Snap()).IsNotEqualTo(Snap(href: "/resources/routes/xyz"));
        await Assert.That(Snap()).IsNotEqualTo(Snap(name: "Needles"));
        await Assert.That(Snap()).IsNotEqualTo(Snap(idx: 3));
        await Assert.That(Snap()).IsNotEqualTo(Snap(total: 9));
    }

    [Test]
    public async Task DistanceAppearingOrDisappearing_IsDifferent()
    {
        await Assert.That(Snap(metres: null)).IsNotEqualTo(Snap(metres: 0));
    }
}

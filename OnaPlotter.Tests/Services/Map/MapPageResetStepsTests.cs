using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// <see cref="MapPageResetSteps"/>, the Map page's reset steps (contract
/// §9.1): each step reaches its own controllers and no other, saved routes
/// and the active overlay's edit hide come before the active route's reset,
/// and nothing runs while the page is not live.
/// </summary>
public class MapPageResetStepsTests
{
    private sealed class Page : IMapResetPage
    {
        public List<string> Calls { get; } = [];
        public bool IsLive { get; set; } = true;
        public List<string> Shown { get; } = [];
        public HashSet<string> DrawnByActive { get; } = [];
        public bool ActiveOverlayHidden { get; set; }
        public bool CirclePreviewShown { get; set; }

        public IReadOnlyCollection<string> ShownSavedRouteIds => Shown;

        public Task ResetActiveMobsAsync() => Call("mobs");
        public Task ResetAisAsync() => Call("ais");
        public Task ReplayControlStateAsync() => Call("replay");
        public Task PushDisplaySettingsAsync() => Call("display");
        public void SendOwnShipFrame() => Calls.Add("frame");

        public bool ActiveRouteDraws(string routeId) => DrawnByActive.Contains(routeId);

        public Task AddSavedRouteAsync(string routeId)
        {
            // A Layers toggle during the await: the steps walk a copy.
            Shown.Add("toggled-during-reset");
            return Call($"route {routeId}");
        }

        public Task HideActiveOverlayAsync() => Call("hide active");
        public Task ResetActiveRouteAsync() => Call("active");
        public Task ResetOtherResourcesAsync() => Call("resources");
        public Task ShowCirclePreviewAsync() => Call("circle");
        public Task ResetAtonsAsync() => Call("atons");
        public Task ResetMarinePoisAsync() => Call("pois");
        public Task ResetWeatherAsync() => Call("weather");
        public Task ResetServerTrackAsync() => Call("server track");
        public Task ResetChartsAsync() => Call("charts");

        private Task Call(string what)
        {
            Calls.Add(what);
            return Task.CompletedTask;
        }
    }

    private static async Task<List<string>> Run(MapEngineResetStep step, Page page)
    {
        await new MapPageResetSteps(page).RunAsync(step);
        return page.Calls;
    }

    [Test]
    [Arguments(MapEngineResetStep.Distress, new[] { "mobs" })]
    [Arguments(MapEngineResetStep.Ais, new[] { "ais" })]
    [Arguments(MapEngineResetStep.ControlState, new[] { "replay" })]
    [Arguments(MapEngineResetStep.DisplaySettings, new[] { "display" })]
    [Arguments(MapEngineResetStep.OwnShip, new[] { "frame" })]
    [Arguments(MapEngineResetStep.Routes, new[] { "active" })]
    [Arguments(MapEngineResetStep.Resources, new[] { "resources" })]
    [Arguments(MapEngineResetStep.Marks, new[] { "atons", "pois" })]
    [Arguments(MapEngineResetStep.Overlays, new[] { "weather", "server track" })]
    [Arguments(MapEngineResetStep.Charts, new[] { "charts" })]
    public async Task Each_Step_Reaches_Its_Own_Controllers(MapEngineResetStep step, string[] expected)
    {
        await Assert.That(await Run(step, new Page())).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Every_Step_Has_A_Case_And_An_Unknown_One_Throws()
    {
        // A new step without a case throws here, whatever the rows above list.
        foreach (var step in Enum.GetValues<MapEngineResetStep>())
            await new MapPageResetSteps(new Page()).RunAsync(step);
        await Assert.That(async () => await new MapPageResetSteps(new Page()).RunAsync((MapEngineResetStep)99))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Nothing_Runs_While_The_Page_Is_Not_Live()
    {
        var page = new Page { IsLive = false, CirclePreviewShown = true };
        page.Shown.Add("r1");
        foreach (var step in Enum.GetValues<MapEngineResetStep>())
            await new MapPageResetSteps(page).RunAsync(step);

        await Assert.That(page.Calls).IsEmpty();
    }

    [Test]
    public async Task Saved_Routes_And_The_Edits_Hide_Come_Before_The_Active_Route()
    {
        var page = new Page { ActiveOverlayHidden = true };
        page.Shown.Add("r1");
        page.Shown.Add("active-one");
        page.DrawnByActive.Add("active-one");

        var calls = await Run(MapEngineResetStep.Routes, page);

        // The active overlay's route is not drawn twice, and the toggle
        // made during the awaits waits for its own push.
        await Assert.That(calls).IsEquivalentTo(["route r1", "hide active", "active"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Active_Overlay_Is_Not_Hidden_Without_An_Edit()
    {
        var page = new Page();
        page.Shown.Add("r1");

        await Assert.That(await Run(MapEngineResetStep.Routes, page))
            .IsEquivalentTo(["route r1", "active"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Circle_Preview_Follows_The_Resources_While_The_Dialog_Shows_It()
    {
        var page = new Page { CirclePreviewShown = true };

        await Assert.That(await Run(MapEngineResetStep.Resources, page))
            .IsEquivalentTo(["resources", "circle"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}

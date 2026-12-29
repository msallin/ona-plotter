using System.Text.Json;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

public class SavedRoutesControllerTests
{
    private const string TwoPoints = "[[8.0,47.0],[8.1,47.1]]";
    private const string Unreadable = "[[8.0,47.0],[8.05,null],[8.1,47.1]]";

    /// <summary>The chart as it stands: the lines drawn by route id.</summary>
    private sealed class ChartLines : IRouteLayer
    {
        public Dictionary<string, (string? Name, double[][] Points, double Meters, string?[]? Labels)> Lines { get; } = [];
        public Exception? Refuses { get; set; }

        public void UpdateRoute(string id, string? name, double[][] coords, double totalMeters, string?[]? pointLabels = null)
        {
            if (Refuses is not null) throw Refuses;
            Lines[id] = (name, coords, totalMeters, pointLabels);
        }

        public void RemoveRoute(string id)
        {
            if (Refuses is not null) throw Refuses;
            Lines.Remove(id);
        }

        public void SetActiveRoute(double[][] coords, int wpIndex, string routeId, string routeName, double totalMeters, bool stopping) => throw new NotSupportedException();
        public void ClearActiveRoute() => throw new NotSupportedException();
        public void SetActiveRouteWaypointLabels(RouteWaypointLabel?[] labels) => throw new NotSupportedException();
        public void SetActiveOverlayHidden(bool hidden) => throw new NotSupportedException();
        public void SetActiveRouteStopping(bool stopping) => throw new NotSupportedException();
    }

    private readonly ChartLines _chart = new();
    private readonly FakeSettings _settings = new();
    private readonly HashSet<string> _drawnAsActive = [];
    private readonly List<string> _told = [];
    private readonly SavedRoutesController _sut;

    public SavedRoutesControllerTests()
    {
        _settings.EnabledRouteIds = new HashSet<string> { "kept" };
        _sut = new(new FakeMapLayers(MapLayers.Silent with { Routes = _chart }), _settings, _drawnAsActive.Contains, r => _told.Add(r.Id));
        _sut.Restore();
    }

    private static SignalkRoute Route(string id, string points = TwoPoints, string meta = "[]")
    {
        var route = JsonSerializer.Deserialize<SignalkRoute>($$"""
            {
              "name": "Route {{id}}",
              "feature": {
                "geometry": { "type": "LineString", "coordinates": {{points}} },
                "properties": { "coordinatesMeta": {{meta}} }
              }
            }
            """)!;
        route.Id = id;
        return route;
    }

    [Test]
    public async Task Switched_On_It_Is_Drawn_And_Stored_Beside_The_Restored_Ones()
    {
        await _sut.ToggleAsync(Route("a"), true);

        var line = _chart.Lines["a"];
        await Assert.That(line.Name).IsEqualTo("Route a");
        await Assert.That(line.Points.Select(p => (p[0], p[1]))).IsEquivalentTo([(47.0, 8.0), (47.1, 8.1)]);
        // 6 minutes north and 4.1 east.
        await Assert.That(line.Meters).IsEqualTo(13_450).Within(50);
        await Assert.That(line.Labels).IsNull();
        await Assert.That(_settings.EnabledRouteIds).IsEquivalentTo(["kept", "a"]);
    }

    [Test]
    public async Task Named_Points_Are_Labelled()
    {
        await _sut.ToggleAsync(Route("a", meta: """[{ "name": "Pier" }, {}]"""), true);

        await Assert.That(_chart.Lines["a"].Labels![0]!).Contains("Pier");
    }

    [Test]
    public async Task Switched_Off_It_Leaves_The_Chart_And_The_Settings()
    {
        _sut.Draw(Route("kept"));
        await _sut.ToggleAsync(Route("kept"), false);

        await Assert.That(_chart.Lines).IsEmpty();
        await Assert.That(_sut.Enabled).IsEmpty();
        await Assert.That(_settings.EnabledRouteIds).IsEmpty();
    }

    [Test]
    [Arguments("a", true)]
    [Arguments("kept", false)]
    public async Task A_Change_The_Chart_Refuses_Is_Undone(string id, bool on)
    {
        _chart.Refuses = new InvalidOperationException("no");

        await Assert.That(() => _sut.ToggleAsync(Route(id), on)).Throws<InvalidOperationException>();

        await Assert.That(_sut.Enabled).IsEquivalentTo(["kept"]);
        await Assert.That(_settings.EnabledRouteIds).IsEquivalentTo(["kept"]);
    }

    [Test]
    public async Task A_Failed_Redraw_By_Switching_On_Again_Leaves_It_On()
    {
        _chart.Refuses = new InvalidOperationException("no");

        await Assert.That(() => _sut.ToggleAsync(Route("kept"), true)).Throws<InvalidOperationException>();

        await Assert.That(_sut.Enabled).IsEquivalentTo(["kept"]);
    }

    [Test]
    public async Task Only_Routes_That_Are_On_And_Not_The_Active_One_Are_Drawn()
    {
        _drawnAsActive.Add("kept");
        _sut.Draw(Route("kept"));
        _sut.Draw(Route("off"));
        await Assert.That(_chart.Lines).IsEmpty();

        _drawnAsActive.Clear();
        _sut.Draw(Route("kept"));
        await Assert.That(_chart.Lines.Keys).IsEquivalentTo(["kept"]);
    }

    [Test]
    public async Task A_Route_That_Cannot_Be_Read_Leaves_The_Chart_And_Is_Told_Once_Until_It_Can_Be_Read_Again()
    {
        _sut.Draw(Route("kept"));
        _sut.Draw(Route("kept", Unreadable));
        _sut.Draw(Route("kept", Unreadable));
        await Assert.That(_chart.Lines).IsEmpty();
        await Assert.That(_told).IsEquivalentTo(["kept"]);
        await Assert.That(_sut.IsUnreadable("kept")).IsTrue();

        _sut.Draw(Route("kept"));
        await Assert.That(_sut.IsUnreadable("kept")).IsFalse();
        _sut.Draw(Route("kept", Unreadable));
        await Assert.That(_told).IsEquivalentTo(["kept", "kept"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Unreadable_Route_Is_Told_Of_Again_When_It_Is_Back_Or_Switched_On_Again(bool leftTheStore)
    {
        _sut.Draw(Route("kept", Unreadable));
        if (leftTheStore) _sut.Drop("kept");
        else await _sut.ToggleAsync(Route("kept", Unreadable), false);
        await _sut.ToggleAsync(Route("kept", Unreadable), true);

        await Assert.That(_told.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Route_That_Left_The_Store_Goes_Off_The_Chart_Until_It_Is_Back()
    {
        _sut.Draw(Route("kept"));
        _sut.Drop("kept");
        await Assert.That(_chart.Lines).IsEmpty();

        // The helm shows another meanwhile, which writes the settings.
        await _sut.ToggleAsync(Route("a"), true);
        await Assert.That(_settings.EnabledRouteIds).IsEquivalentTo(["kept", "a"]);

        _sut.Draw(Route("kept"));
        await Assert.That(_chart.Lines.Keys).IsEquivalentTo(["kept", "a"]);
    }

    [Test]
    public async Task A_Route_That_Was_Deleted_For_Good_Is_Forgotten()
    {
        _sut.Drop("kept");
        await _sut.ForgetAsync("kept");

        await Assert.That(_sut.Enabled).IsEmpty();
        await Assert.That(_settings.EnabledRouteIds).IsEmpty();
    }

    [Test]
    public async Task Enabled_For_Later_It_Is_Stored_And_Not_Drawn_Yet()
    {
        await _sut.EnableAsync("new");

        await Assert.That(_chart.Lines).IsEmpty();
        await Assert.That(_settings.EnabledRouteIds).IsEquivalentTo(["kept", "new"]);
    }

    [Test]
    public async Task A_Press_Finds_The_Nearest_Waypoint_Of_The_Lines_On_The_Chart()
    {
        SignalkRoute near = Route("near"), far = Route("far", "[[8.0,47.0],[8.1,47.101]]"), off = Route("off"),
            active = Route("active"), broken = Route("broken", Unreadable);
        SignalkRoute[] all = [far, near, off, active, broken];
        foreach (var route in new[] { far, near, active, broken }) await _sut.ToggleAsync(route, true);
        _drawnAsActive.Add("active");

        await Assert.That(_sut.ResolvePressedWaypoint(all, 47.1, 8.1, 10)).IsEqualTo(new PressedSavedWaypoint(near, 1));
        await Assert.That(_sut.ResolvePressedWaypoint(all, 47.101, 8.1, 10)?.Route).IsEqualTo(far);
        await Assert.That(_sut.ResolvePressedWaypoint(all, 47.05, 8.05, 10)).IsNull();
        await Assert.That(_sut.ResolvePressedWaypoint([off, active, broken], 47.1, 8.1, 10)).IsNull();
    }
}

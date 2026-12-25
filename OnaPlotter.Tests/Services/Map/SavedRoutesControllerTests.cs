using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

public class SavedRoutesControllerTests
{
    private const string TwoPoints = "[[8.0,47.0],[8.1,47.1]]";
    private const string Unreadable = "[[8.0,47.0],[8.05,null],[8.1,47.1]]";

    /// <summary>The chart as it stands: the lines drawn by route id.</summary>
    private sealed class ChartJs : IMapRouteJs
    {
        public Dictionary<string, (string? Name, double[][] Points, double Nm, string?[]? Labels)> Lines { get; } = [];
        public Exception? Refuses { get; set; }

        public Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels = null)
        {
            if (Refuses is not null) return Task.FromException(Refuses);
            Lines[id] = (name, coords, totalNm, pointLabels);
            return Task.CompletedTask;
        }

        public Task RemoveRouteAsync(string id)
        {
            if (Refuses is not null) return Task.FromException(Refuses);
            Lines.Remove(id);
            return Task.CompletedTask;
        }

        public Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm, bool stopping) => throw new NotSupportedException();
        public Task ClearActiveRouteAsync() => throw new NotSupportedException();
        public Task SetActiveRouteWaypointLabelsAsync(RouteWaypointLabel?[] labels) => throw new NotSupportedException();
        public Task SetActiveOverlayHiddenAsync(bool hidden) => throw new NotSupportedException();
        public Task SetActiveRouteStoppingAsync(bool stopping) => throw new NotSupportedException();
        public Task ClearCourseLineAsync() => throw new NotSupportedException();
    }

    private readonly ChartJs _chart = new();
    private readonly FakeSettings _settings = new();
    private readonly HashSet<string> _drawnAsActive = [];
    private readonly List<string> _told = [];
    private readonly SavedRoutesController _sut;

    public SavedRoutesControllerTests()
    {
        _settings.EnabledRouteIds = new HashSet<string> { "kept" };
        _sut = new(_chart, _settings, _drawnAsActive.Contains, r => _told.Add(r.Id));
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
        await Assert.That(line.Nm).IsEqualTo(7.26).Within(0.05);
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
        await _sut.DrawAsync(Route("kept"));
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
        await _sut.DrawAsync(Route("kept"));
        await _sut.DrawAsync(Route("off"));
        await Assert.That(_chart.Lines).IsEmpty();

        _drawnAsActive.Clear();
        await _sut.DrawAsync(Route("kept"));
        await Assert.That(_chart.Lines.Keys).IsEquivalentTo(["kept"]);
    }

    [Test]
    public async Task A_Route_That_Cannot_Be_Read_Leaves_The_Chart_And_Is_Told_Once_Until_It_Can_Be_Read_Again()
    {
        await _sut.DrawAsync(Route("kept"));
        await _sut.DrawAsync(Route("kept", Unreadable));
        await _sut.DrawAsync(Route("kept", Unreadable));
        await Assert.That(_chart.Lines).IsEmpty();
        await Assert.That(_told).IsEquivalentTo(["kept"]);
        await Assert.That(_sut.IsUnreadable("kept")).IsTrue();

        await _sut.DrawAsync(Route("kept"));
        await Assert.That(_sut.IsUnreadable("kept")).IsFalse();
        await _sut.DrawAsync(Route("kept", Unreadable));
        await Assert.That(_told).IsEquivalentTo(["kept", "kept"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Unreadable_Route_Is_Told_Of_Again_When_It_Is_Back_Or_Switched_On_Again(bool leftTheStore)
    {
        await _sut.DrawAsync(Route("kept", Unreadable));
        if (leftTheStore) await _sut.DropAsync("kept");
        else await _sut.ToggleAsync(Route("kept", Unreadable), false);
        await _sut.ToggleAsync(Route("kept", Unreadable), true);

        await Assert.That(_told.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Route_That_Left_The_Store_Goes_Off_The_Chart_And_Stays_In_The_Settings()
    {
        await _sut.DrawAsync(Route("kept"));
        await _sut.DropAsync("kept");

        await Assert.That(_chart.Lines).IsEmpty();
        await Assert.That(_sut.Enabled).IsEmpty();
        await Assert.That(_settings.EnabledRouteIds).IsEquivalentTo(["kept"]);

        await _sut.ForgetAsync("kept");
        await Assert.That(_settings.EnabledRouteIds).IsEmpty();
    }

    [Test]
    public async Task Enabled_For_Later_It_Is_Stored_And_Not_Drawn_Yet()
    {
        await _sut.EnableAsync("new");

        await Assert.That(_chart.Lines).IsEmpty();
        await Assert.That(_settings.EnabledRouteIds).IsEquivalentTo(["kept", "new"]);
    }
}

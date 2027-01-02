using OnaPlotter.Utilities;
using System.Collections.Concurrent;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>The chart page's callbacks, recorded (each call as a line, and
/// the typed arguments of the ones tests read).</summary>
internal sealed class FakeMapPageCallbacks : IMapPageCallbacks
{
    // Several layers call the page at once, from the tests' thread pool.
    public ConcurrentQueue<string> Calls { get; } = [];
    public List<(double West, double South, double East, double North, double Lat, double Lon, double Zoom)> Bounds { get; } = [];
    public List<(double Lat, double Lon, double X, double Y, double MapHeight, double MetersPerPixel)> Menus { get; } = [];
    public List<bool> Follows { get; } = [];
    public List<string> Keys { get; } = [];
    public bool Throws { get; set; }

    public void OnMapBoundsChanged(double west, double south, double east, double north, double centerLat, double centerLon,
        double zoom)
    {
        Calls.Enqueue("bounds");
        Bounds.Add((west, south, east, north, centerLat, centerLon, zoom));
    }

    public Task SetFollowFromMap(bool value)
    {
        Calls.Enqueue($"follow {value}");
        Follows.Add(value);
        if (Throws) throw new InvalidOperationException("the page threw");
        return Task.CompletedTask;
    }

    /// <summary>What the page heard of a follow that comes back.</summary>
    public List<bool> Waiting { get; } = [];

    public Task SetFollowWaiting(bool value)
    {
        Waiting.Add(value);
        return Task.CompletedTask;
    }

    /// <summary>What the page heard of the electronic charts.</summary>
    public List<ChartNotice> ChartNotices { get; } = [];

    public Task OnChartNotice(ChartNotice notice)
    {
        ChartNotices.Add(notice);
        return Task.CompletedTask;
    }

    public Task OnMapContextMenu(double lat, double lon, double px, double py, double mapHeight, double metersPerPixel)
    {
        Calls.Enqueue("menu");
        Menus.Add((lat, lon, px, py, mapHeight, metersPerPixel));
        return Task.CompletedTask;
    }

    public void OnDismissContextMenu() => Calls.Enqueue("dismiss");

    public Task OnKeyShortcut(string key)
    {
        Calls.Enqueue($"key {key}");
        Keys.Add(key);
        return Task.CompletedTask;
    }

    public void OnShowColregsHelp() => Calls.Enqueue("colregs");

    public Task OnToggleBuddy(string context, string? mmsi, string? name, bool currentlyBuddy) =>
        Record($"buddy {context} {mmsi} {name} {currentlyBuddy}");

    public Task OnSnoozeVessel(string context, string? name) => Record($"snooze {context} {name}");

    public Task OnUnsnoozeVessel(string context, string? name) => Record($"unsnooze {context} {name}");

    public Task DeleteWaypoint(string id) => Record($"DeleteWaypoint {id}");
    public Task NavigateToWaypointById(string id) => Record($"NavigateToWaypointById {id}");
    public Task WaypointEdit(string id) => Record($"WaypointEdit {id}");
    public Task WaypointShare(string id) => Record($"WaypointShare {id}");
    public Task DeleteNote(string id) => Record($"DeleteNote {id}");
    public Task NavigateToNoteById(string id) => Record($"NavigateToNoteById {id}");
    public Task NoteEdit(string id) => Record($"NoteEdit {id}");
    public Task NoteShare(string id) => Record($"NoteShare {id}");
    public Task DeleteRegion(string id) => Record($"DeleteRegion {id}");
    public Task EditRegion(string id) => Record($"EditRegion {id}");
    public Task NavigateRouteById(string id) => Record($"NavigateRouteById {id}");
    public Task StartRouteAt(PressedSavedWaypoint waypoint) => Record($"StartRouteAt {waypoint.Route.Id} {waypoint.Index}");
    /// <summary>Where the boat would join a saved route.</summary>
    public int? Nearest { get; set; }
    public PressedSavedWaypoint? NearestRouteWaypoint(string id) =>
        Nearest is { } index ? new(new OnaPlotter.Models.SignalkRoute { Id = id }, index) : null;
    public HashSet<string> TemporaryRoutes { get; } = [];
    public bool IsTemporaryRoute(string id) => TemporaryRoutes.Contains(id);
    public void ShowRoutePoints(string id) => Calls.Enqueue($"ShowRoutePoints {id}");
    /// <summary>The boat's way to the active route's waypoints, by
    /// index.</summary>
    public Dictionary<int, PointProgress> Progress { get; } = [];
    public PointProgress ProgressTo(string routeId, int pointIndex) => Progress.GetValueOrDefault(pointIndex);
    public Task DeleteRouteById(string id, bool isTemporary) =>
        Record($"DeleteRouteById {id}{(isTemporary ? " temporary" : "")}");
    public Task EditRouteById(string id) => Record($"EditRouteById {id}");
    public Task StopRouteNavigation() => Record("StopRouteNavigation");
    public Task JumpToRouteWaypoint(string routeId, int pointIndex) => Record($"JumpToRouteWaypoint {routeId} {pointIndex}");

    /// <summary>What the recorded actions wait for; null for nothing.</summary>
    public Task? Gate { get; set; }

    private Task Record(string call)
    {
        Calls.Enqueue(call);
        if (Throws) throw new InvalidOperationException("the page threw");
        return Gate ?? Task.CompletedTask;
    }
}

/// <summary>The page's keydown listener: tests press keys through
/// <see cref="Press"/> while it is attached.</summary>
internal sealed class FakeKeyboardInput : IKeyboardInput
{
    private Action<string, bool>? _onKey;

    public string[]? Keys { get; private set; }
    public int Attaches { get; private set; }
    public int Detaches { get; private set; }
    public bool IsAttached => _onKey is not null;

    public Task AttachAsync(string[] keys, Action<string, bool> onKey)
    {
        Attaches++;
        Keys = keys;
        _onKey = onKey;
        return Task.CompletedTask;
    }

    /// <summary>Set to make <see cref="Detach"/> fail.</summary>
    public bool DetachThrows { get; set; }

    public void Detach()
    {
        Detaches++;
        if (DetachThrows) throw new InvalidOperationException("the listener is gone");
        _onKey = null;
    }

    /// <summary>A key the listener hands over.</summary>
    public void Press(string key, bool shift = false) =>
        (_onKey ?? throw new InvalidOperationException("the keyboard is not attached"))(key, shift);
}

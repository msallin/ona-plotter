using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests.Engine;

/// <summary>The chart page's callbacks, recorded (each call as a line, and
/// the typed arguments of the ones tests read).</summary>
internal sealed class FakeMapPageCallbacks : IMapPageCallbacks
{
    public List<string> Calls { get; } = [];
    public List<(double West, double South, double East, double North, double Lat, double Lon, double Zoom)> Bounds { get; } = [];
    public List<(double Lat, double Lon, double X, double Y, double MapHeight, double MetersPerPixel)> Menus { get; } = [];
    public List<bool> Follows { get; } = [];
    public List<string> Keys { get; } = [];
    public bool Throws { get; set; }

    public void OnMapBoundsChanged(double west, double south, double east, double north, double centerLat, double centerLon,
        double zoom)
    {
        Calls.Add("bounds");
        Bounds.Add((west, south, east, north, centerLat, centerLon, zoom));
    }

    public Task SetFollowFromJs(bool value)
    {
        Calls.Add($"follow {value}");
        Follows.Add(value);
        if (Throws) throw new InvalidOperationException("the page threw");
        return Task.CompletedTask;
    }

    public Task OnMapContextMenu(double lat, double lon, double px, double py, double mapHeight, double metersPerPixel)
    {
        Calls.Add("menu");
        Menus.Add((lat, lon, px, py, mapHeight, metersPerPixel));
        return Task.CompletedTask;
    }

    public void OnDismissContextMenu() => Calls.Add("dismiss");

    public Task OnKeyShortcut(string key)
    {
        Calls.Add($"key {key}");
        Keys.Add(key);
        return Task.CompletedTask;
    }

    public void OnShowColregsHelp() => Calls.Add("colregs");

    public Task OnToggleBuddy(string context, string? mmsi, string? name, bool currentlyBuddy) =>
        Record($"buddy {context} {mmsi} {name} {currentlyBuddy}");

    public Task OnSnoozeVessel(string context, string? name) => Record($"snooze {context} {name}");

    public Task OnUnsnoozeVessel(string context, string? name) => Record($"unsnooze {context} {name}");

    public void OnPageHidden() => Calls.Add("hidden");

    public void OnPageVisible() => Calls.Add("visible");

    public Task DeleteWaypoint(string id) => Record($"DeleteWaypoint {id}");
    public Task WaypointFocus(string id) => Record($"WaypointFocus {id}");
    public Task WaypointGoTo(string id) => Record($"WaypointGoTo {id}");
    public Task WaypointEdit(string id) => Record($"WaypointEdit {id}");
    public Task WaypointShare(string id) => Record($"WaypointShare {id}");
    public Task DeleteNote(string id) => Record($"DeleteNote {id}");
    public Task NoteGoTo(string id) => Record($"NoteGoTo {id}");
    public Task NoteEdit(string id) => Record($"NoteEdit {id}");
    public Task NoteShare(string id) => Record($"NoteShare {id}");
    public Task DeleteRegion(string id) => Record($"DeleteRegion {id}");
    public Task EditRegion(string id) => Record($"EditRegion {id}");
    public Task ActivateRouteById(string id) => Record($"ActivateRouteById {id}");
    public Task DeleteRouteById(string id) => Record($"DeleteRouteById {id}");
    public Task EditRouteById(string id) => Record($"EditRouteById {id}");
    public Task DeactivateActiveRoute() => Record("DeactivateActiveRoute");
    public Task JumpToRouteWaypoint(string routeId, int pointIndex) => Record($"JumpToRouteWaypoint {routeId} {pointIndex}");

    /// <summary>What the recorded actions wait for; null for nothing.</summary>
    public Task? Gate { get; set; }

    private Task Record(string call)
    {
        Calls.Add(call);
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

    public Task DetachAsync()
    {
        Detaches++;
        _onKey = null;
        return Task.CompletedTask;
    }

    /// <summary>A key the listener hands over.</summary>
    public void Press(string key, bool shift = false) =>
        (_onKey ?? throw new InvalidOperationException("the keyboard is not attached"))(key, shift);
}

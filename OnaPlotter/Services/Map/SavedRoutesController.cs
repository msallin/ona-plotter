using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The saved routes that are switched on, and their lines on the chart. A
/// route that the active overlay draws is switched on without a line of its
/// own: a second line underneath reads as a stuck progress bar.
/// </summary>
internal sealed class SavedRoutesController(
    IMapLayerSource map, IChartSettings settings, Func<string, bool> isDrawnAsActive, Action<SignalkRoute> onUnreadable)
{
    private readonly HashSet<string> _enabled = [];
    private readonly HashSet<string> _unreadable = [];

    /// <summary>Ids of the routes that are switched on; the store may not have
    /// all of them.</summary>
    public IReadOnlySet<string> Enabled => _enabled;

    /// <summary>True for a shown route whose points cannot be read, which was
    /// told already.</summary>
    public bool IsUnreadable(string id) => _unreadable.Contains(id);

    /// <summary>Switches on what the settings hold. What was switched on
    /// before they were read stays on.</summary>
    public void Restore() => _enabled.UnionWith(settings.EnabledRouteIds);

    /// <summary>Switches a route on or off and keeps that in the settings.
    /// It stays as it was when the chart refuses the change.</summary>
    public async Task ToggleAsync(SignalkRoute route, bool enabled)
    {
        bool switched = enabled ? _enabled.Add(route.Id) : _enabled.Remove(route.Id);
        try
        {
            if (enabled) Draw(route);
            else
            {
                _unreadable.Remove(route.Id);
                map.Layers.Routes.RemoveRoute(route.Id);
            }
        }
        catch when (switched)
        {
            _unreadable.Remove(route.Id);
            if (enabled) _enabled.Remove(route.Id);
            else _enabled.Add(route.Id);
            throw;
        }
        await settings.SetEnabledRoutesAsync(_enabled);
    }

    /// <summary>Draws the line of a route that is switched on as it is now:
    /// it is added, replaced in place (an open popup stays), or taken off, and
    /// <c>onUnreadable</c> told once, when its points cannot be read.</summary>
    public void Draw(SignalkRoute route)
    {
        if (!_enabled.Contains(route.Id) || isDrawnAsActive(route.Id)) return;

        var shape = RouteShape.Of(route);
        if (shape.Line.Length == 0)
        {
            if (_unreadable.Add(route.Id)) onUnreadable(route);
            map.Layers.Routes.RemoveRoute(route.Id);
            return;
        }
        _unreadable.Remove(route.Id);

        map.Layers.Routes.UpdateRoute(route.Id, route.Name, shape.Line, shape.Along[^1] / Format.MetersPerNm,
            RouteShape.LabelsOf(route));
    }

    /// <summary>The waypoint of a saved line that a long-press / right-click
    /// at (<paramref name="lat"/>, <paramref name="lon"/>) landed on, the
    /// nearest when several lines are in reach; null without one.</summary>
    /// <param name="routes">The routes there are.</param>
    /// <param name="lat">Latitude of the press.</param>
    /// <param name="lon">Longitude of the press.</param>
    /// <param name="metersPerPixel">Map scale at the press point.</param>
    public PressedSavedWaypoint? ResolvePressedWaypoint(
        IReadOnlyList<SignalkRoute> routes, double lat, double lon, double metersPerPixel)
    {
        SignalkRoute? pressed = null;
        RouteWaypointHit nearest = default;
        foreach (var route in routes)
        {
            if (!_enabled.Contains(route.Id) || isDrawnAsActive(route.Id)
                || RouteWaypointHit.Resolve(RouteShape.Of(route).Line, null, lat, lon, metersPerPixel) is not { } hit
                || (pressed is not null && hit.Meters >= nearest.Meters)) continue;
            (pressed, nearest) = (route, hit);
        }
        return pressed is null ? null : new(pressed, nearest.Index);
    }

    /// <summary>Takes a route that left the store off the chart. It stays
    /// switched on, and its line comes back with it: a server that is still
    /// starting looks the same as a deleted route.</summary>
    public void Drop(string id)
    {
        _unreadable.Remove(id);
        map.Layers.Routes.RemoveRoute(id);
    }

    /// <summary>Switches a route on in the settings, without drawing it.</summary>
    public Task EnableAsync(string id)
    {
        _enabled.Add(id);
        return settings.SetEnabledRoutesAsync(_enabled);
    }

    /// <summary>Forgets a route that was deleted for good.</summary>
    public Task ForgetAsync(string id)
    {
        _enabled.Remove(id);
        return settings.SetEnabledRoutesAsync(_enabled);
    }
}

/// <summary>A waypoint of a saved route the helm picked.</summary>
/// <param name="Route">The route as the helm saw it.</param>
/// <param name="Index">0-based waypoint index in the stored order.</param>
public readonly record struct PressedSavedWaypoint(SignalkRoute Route, int Index);

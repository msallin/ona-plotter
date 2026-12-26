using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Routes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// Map-page partial: following a route. It starts at its first waypoint
/// (Activate, Go) or at any other: the one pressed on the chart, or the one
/// where the boat would join it.
/// </summary>
public partial class Map
{
    // The waypoint of a saved route the context menu was opened on; null for
    // none, or when it was one of the active route.
    private PressedSavedWaypoint? contextMenuSavedWp;

    public Task ActivateRouteById(string id) => StartRouteAt(id, 0);

    public Task StartRouteAt(string id, int pointIndex)
    {
        if (_routes.Find(id) is { } route) return StartRouteAsync(route, pointIndex);
        Toasts.Error("Route not found");
        return Task.CompletedTask;
    }

    public int? NearestRouteWaypoint(string id) =>
        !Data.IsPositionStale && Data.Latitude is { } lat && Data.Longitude is { } lon
            && _routes.Find(id) is { } route && RouteShape.Of(route).Line is { Length: > 1 } line
            ? RouteProgress.JoinIndex(line, lat, lon)
            : null;

    private Task StartRouteFromMenu()
    {
        contextMenuVisible = false;
        return contextMenuSavedWp is { } wp ? StartRouteAsync(wp.Route, wp.Index) : Task.CompletedTask;
    }

    /// <summary>Starts a route at one of its waypoints.</summary>
    /// <param name="route">The route as the helm saw it.</param>
    /// <param name="pointIndex">0-based waypoint index in the stored
    /// order.</param>
    private async Task StartRouteAsync(SignalkRoute route, int pointIndex)
    {
        // If a DIFFERENT route is already the active course, don't
        // silently switch - one stray tap on the route-popup Activate
        // button would drop whatever navigation is running. Prompt so
        // the intent is explicit. No prompt when nothing is active, or
        // this exact route is.
        if (Data.HasActiveCourse && !string.IsNullOrEmpty(Data.ActiveRouteHref)
            && !IsActiveRoute(route.Id))
        {
            var prompt = !string.IsNullOrEmpty(Data.ActiveRouteName)
                ? $"Replace active course '{Data.ActiveRouteName}' with '{RouteLabel(route)}'?"
                : $"Replace the active course with '{RouteLabel(route)}'?";
            bool ok = await Confirmations.ConfirmAsync(prompt);
            if (!ok) return;
        }

        // The menu or the question may have been open for long. In a route
        // that was changed the number can be another place.
        if (pointIndex > 0 && !(ResourceStore.GetRoute(route.Id) is { } now
            && StoredPoints.Same(RouteShape.Of(now).Line, RouteShape.Of(route).Line)))
        {
            Toasts.Error($"Start route failed: '{RouteLabel(route)}' was changed on another plotter, choose the waypoint again");
            return;
        }

        await NavigateRouteAsync(route, pointIndex);
    }

    // Activates a saved route on the SignalK server. The course stream then
    // drives the route HUD card leg by leg, and the approach alarm.
    //
    // Note on anchor / route relationship: route activation does NOT
    // auto-raise the anchor. The reverse direction stays (dropping the
    // anchor clears any active course - see
    // AnchorWatchFlow.DropAsync) because anchoring is the more decisive intent: a
    // boat that just dropped the hook is unambiguously not under way.
    // Going the other direction (activating a route) does NOT mean the
    // helm has actually lifted the anchor yet - they may be planning
    // the next leg while still on the hook. Auto-raising on activate
    // would be wrong for that workflow and surprise users who aren't
    // ready to leave.
    private Task NavigateRoute(SignalkRoute route) => NavigateRouteAsync(route, 0);

    private async Task NavigateRouteAsync(SignalkRoute route, int pointIndex)
    {
        RouteStartResult started = default;
        if (!await Toasts.CommandAsync("Start route",
                () => SetOwnCourseAsync(async () =>
                {
                    started = await CourseApi.StartRouteAsync(Data, new(route.Id, Reverse: false, pointIndex));
                    return started.Course;
                }),
                success: $"Navigating route '{RouteLabel(route)}'{(pointIndex > 0 ? $" from WP {pointIndex + 1}" : "")}"))
            return;
        if (!started.IsLegFromBoat)
            Toasts.Info($"The leg to WP {pointIndex + 1} starts at WP {pointIndex}, not at the boat: the server did not start it anew");

        // Reminder, not an action: if the helm activates a
        // route while still anchored, the boat will start
        // moving but the server's anchor watch is still armed.
        // The drag alarm rule fires the moment the boat leaves
        // the anchor radius, blasting ANCHOR DRAG repeatedly.
        // We deliberately don't auto-raise (per user spec -
        // they may be planning the next leg from the hook),
        // but we DO surface a non-blocking note so the helm
        // remembers to raise before getting under way.
        if (Data.AnchorActive)
        {
            Toasts.Show("Anchor still active - raise it before getting under way to silence the drag alarm",
                ToastLevel.Info, durationSec: 8);
        }
        // Force an immediate route draw instead of waiting for
        // the next delta tick to notice the href change.
        if (_activeRouteSync is null) return;
        try { await _activeRouteSync.SyncAsync(Data, EnabledRoutes, _routes.Items); }
        catch (Exception ex) { Toasts.LogException(ex, "Start route"); }
    }
}

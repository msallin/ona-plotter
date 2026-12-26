using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Routes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// Map-page partial: following a route. It starts at its first waypoint
/// (Activate, Go) or at any other: the one pressed on the chart, the one where
/// the boat would join it, or one from the list of its points
/// (<see cref="RoutePointsSheet"/>), which for the active route tells how far
/// and how long it is to each. The active one can end early at a waypoint ahead
/// (<see cref="RouteEndFlow"/>).
/// </summary>
public partial class Map
{
    // The waypoint of a saved route the context menu was opened on; null for
    // none, or when it was one of the active route.
    private PressedSavedWaypoint? contextMenuSavedWp;

    // The active route as it was when the menu was opened on a waypoint of it.
    private RoutePoints? contextMenuPoints;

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

    // --- The list of a route's points ------------------------------------------

    private RoutePointsSheet? _routePointsSheet;
    private bool _routePointsOpen;
    // The saved route listed; null for the active one, whichever that is.
    private string? _listedRouteId;
    private int? _listedNearest;
    // The points of a saved route are put together once for each version of it.
    private (SignalkRoute Route, RoutePoints? Points)? _listedSaved;

    // Made once: the page renders on every data tick.
    private readonly Func<RoutePoints?> _listedPoints;

    private void ShowActiveRoutePoints() => OpenRoutePoints(null);

    public void ShowRoutePoints(string id) => OpenRoutePoints(IsActiveRoute(id) ? null : id);

    private void ListRouteFromMenu()
    {
        contextMenuVisible = false;
        ShowActiveRoutePoints();
    }

    private void OpenRoutePoints(string? savedId)
    {
        _listedRouteId = savedId;
        _listedNearest = savedId is null ? null : NearestRouteWaypoint(savedId);
        _routePointsOpen = true;
        StateHasChanged();
    }

    private void CloseRoutePoints()
    {
        _routePointsOpen = false;
        _listedSaved = null;
    }

    private string? ListedRouteName => _listedRouteId is { } id ? _routes.Find(id)?.Name : Data.ActiveRouteName;

    private RoutePoints? ListedPoints()
    {
        if (_listedRouteId is not { } id) return _activeRouteSync?.DrawnPoints(Data);
        if (_routes.Find(id) is not { } route) return null;
        if (!ReferenceEquals(route, _listedSaved?.Route)) _listedSaved = (route, RouteShape.PointsOf(route));
        return _listedSaved?.Points;
    }

    /// <summary>On each data tick. The list goes with what it lists: an active
    /// route that is stopped, a saved one that is deleted, or
    /// started.</summary>
    private void RefreshRoutePoints()
    {
        if (!_routePointsOpen) return;
        bool isGone = _listedRouteId is { } id
            ? IsActiveRoute(id) || _routes.Find(id) is null
            : string.IsNullOrEmpty(Data.ActiveRouteHref);
        if (isGone)
        {
            CloseRoutePoints();
            StateHasChanged();
        }
        else _routePointsSheet?.Refresh();
    }

    private Task StartListedRouteAsync(int index)
    {
        var id = _listedRouteId;
        CloseRoutePoints();
        return id is null ? Task.CompletedTask : StartRouteAt(id, index);
    }

    private Task MakeListedNextAsync(PressedWaypoint waypoint)
    {
        CloseRoutePoints();
        return SetNextWaypointAsync(waypoint, confirm: false);
    }

    // --- Ending the active route early ----------------------------------------

    private Task EndRouteFromMenu()
    {
        contextMenuVisible = false;
        return contextMenuPoints is { } points && contextMenuWp is { } wp
            ? EndRouteAsync(points, wp.Index)
            : Task.CompletedTask;
    }

    private Task EndListedRouteAsync((RoutePoints Route, int Index) at)
    {
        CloseRoutePoints();
        return EndRouteAsync(at.Route, at.Index);
    }

    private async Task EndRouteAsync(RoutePoints route, int index)
    {
        string what = $"End route at WP {index + 1}";
        RouteEndResult ended;
        try { ended = await RouteEnd.EndAtAsync(route, index); }
        catch (Exception ex)
        {
            Toasts.LogException(ex, what);
            return;
        }
        if (ended.IsUnknown)
            Toasts.Show($"{what}: no answer from the server. The boat heads for the same waypoint; see on the route card whether the route ends early",
                ToastLevel.Warning, durationSec: 10);
        else if (ended.IsEnded) Toasts.Success($"The route ends at WP {index + 1} now");
        else Toasts.Error($"{what} failed: {ended.Error}");
    }

    public bool IsTemporaryRoute(string id) => _routes.Find(id)?.IsTemporary == true;

    public PointProgress ProgressTo(string routeId, int pointIndex) =>
        _activeRouteSync?.DrawnPoints(Data) is { Next: { } next } points && points.RouteId == routeId
            ? new RoutePointProgress(points.Along, next,
                RouteApproach.Of(Data, points.Coords[next], Avg.SogMean30Sec ?? Data.SpeedOverGround)).At(pointIndex)
            : default;

    /// <summary>Whether <paramref name="index"/> of the active route, in the
    /// direction of travel, is no waypoint but the place where a leg
    /// began.</summary>
    private bool IsLegStart(RouteLeg leg, int index) =>
        _routes.Find(leg.RouteId) is { } route && TemporaryRoute.IsLegStart(route, index, leg.Reverse);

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
            Toasts.Warning($"The leg to WP {pointIndex + 1} starts at WP {pointIndex}, not at the boat: the server did not start it anew");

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

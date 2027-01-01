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

    public Task ActivateRouteById(string id)
    {
        if (_routes.Find(id) is { } route) return StartRouteAt(new(route, 0));
        Toasts.Error("Route not found");
        return Task.CompletedTask;
    }

    public Task StartRouteAt(PressedSavedWaypoint waypoint) =>
        StartRouteAsync(waypoint.Route.Id, SavedRoutePoints.PointsOf(waypoint.Route), waypoint.Index);

    public PressedSavedWaypoint? NearestRouteWaypoint(string id) =>
        !Data.IsPositionStale && Data.Latitude is { } lat && Data.Longitude is { } lon
            && _routes.Find(id) is { } route && SavedRoutePoints.Of(route).Line is { Length: > 1 } line
            ? new(route, RouteProgress.JoinIndex(line, lat, lon))
            : null;

    // --- The list of a route's points ------------------------------------------

    private RoutePointsSheet? _routePointsSheet;
    private bool _routePointsOpen;
    // The saved route listed; null for the active one, whichever that is.
    private string? _listedRouteId;
    private int? _listedNearest;
    // The points of a saved route are put together once for each version of it.
    private (SignalkRoute? Route, RoutePoints? Points) _listedSaved;

    // Made once, not at every render of the page.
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
        _listedNearest = savedId is null ? null : NearestRouteWaypoint(savedId)?.Index;
        _routePointsOpen = true;
        StateHasChanged();
    }

    private void CloseRoutePoints()
    {
        _routePointsOpen = false;
        _listedSaved = default;
    }

    private string? ListedRouteName => _listedRouteId is { } id ? _routes.Find(id)?.Name : Data.ActiveRouteName;

    private RoutePoints? ListedPoints()
    {
        if (_listedRouteId is not { } id) return _live?.ActiveRoute.DrawnPoints(Data);
        if (_routes.Find(id) is not { } route) return null;
        if (!ReferenceEquals(route, _listedSaved.Route)) _listedSaved = (route, SavedRoutePoints.PointsOf(route));
        return _listedSaved.Points;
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
        else _routePointsSheet!.Refresh();
    }

    private Task StartListedRouteAsync((RoutePoints Route, int Index) at)
    {
        CloseRoutePoints();
        return StartRouteAsync(at.Route.RouteId, at.Route, at.Index);
    }

    private Task MakeListedNextAsync(PressedWaypoint waypoint)
    {
        CloseRoutePoints();
        return SetNextWaypointAsync(waypoint.Index, waypoint.Route, confirm: false);
    }

    // --- Ending the active route early ----------------------------------------

    private Task EndRouteFromMenu(PressedWaypoint wp)
    {
        contextMenuVisible = false;
        return EndRouteAsync(wp.Route, wp.Index);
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
        _live!.ActiveRoute.DrawnPoints(Data) is { Next: { } next } points && points.RouteId == routeId
            ? new RoutePointProgress(points.Along, next,
                RouteApproach.Of(Data, points.Coords[next], Avg.SogMean30Sec ?? Data.SpeedOverGround)).At(pointIndex)
            : default;

    private Task StartRouteFromMenu(PressedSavedWaypoint wp)
    {
        contextMenuVisible = false;
        return StartRouteAt(wp);
    }

    /// <summary>Starts a route at one of its waypoints.</summary>
    /// <param name="id">The route's id.</param>
    /// <param name="seen">The route as the helm saw it; null when its points
    /// cannot be read.</param>
    /// <param name="pointIndex">0-based waypoint index in the stored
    /// order.</param>
    private async Task StartRouteAsync(string id, RoutePoints? seen, int pointIndex)
    {
        string label = ShortId.NameOr(ResourceStore.GetRoute(id)?.Name, id);
        if (await MayReplaceCourseAsync(label, isThereAlready: IsActiveRoute(id)) is not { } replaced) return;
        await NavigateRouteAsync(id, label, seen, pointIndex, replaced);
    }

    /// <summary>Asks before a course, a route or a go-to, of this plotter or
    /// another, is replaced: one stray tap would drop whatever navigation is
    /// running. No question when there is none, or it leads there
    /// already.</summary>
    /// <param name="with">What the helm knows the new destination as.</param>
    /// <param name="isThereAlready">The course leads there already.</param>
    /// <returns>The course the helm agreed to replace; the request is refused
    /// if another has been set since. Null when the helm keeps it.</returns>
    private async Task<SeenLeg?> MayReplaceCourseAsync(string with, bool isThereAlready)
    {
        var replaced = SeenLeg.Of(Data);
        if (!Data.HasActiveCourse || isThereAlready) return replaced;
        var question = Data.ActiveRouteName is { } active
            ? $"Replace active course '{active}' with '{with}'?"
            : $"Replace the active course with '{with}'?";
        return await Confirmations.ConfirmAsync(question, "Replace") ? replaced : null;
    }

    // Activates a saved route on the SignalK server; the course stream then
    // drives the route HUD card and the approach alarm.
    //
    // Starting a route does not raise the anchor: the helm may plan the next leg
    // from the hook. Dropping the anchor does clear the course
    // (AnchorWatchFlow.DropAsync).
    private Task NavigateRoute(SignalkRoute route) =>
        StartRouteAsync(route.Id, SavedRoutePoints.PointsOf(route), 0);

    private async Task NavigateRouteAsync(string id, string label, RoutePoints? seen, int pointIndex, SeenLeg replaced)
    {
        RouteStartResult started = default;
        bool isTaken = await Toasts.CommandAsync("Start route", async () =>
        {
            started = await StopFlow.SupersedeWithStartAsync(() => RouteRequests.StartAsync(id, seen, pointIndex, replaced));
            return started.Course;
        });
        if (isTaken) await AfterRouteStartAsync(started, label, pointIndex);
    }

    /// <summary>What follows every start of a route that the server
    /// took.</summary>
    private async Task AfterRouteStartAsync(RouteStartResult started, string label, int pointIndex)
    {
        if (started.Warning is { } warning) Toasts.Warning(warning);
        else Toasts.Success($"Navigating route '{label}'{(pointIndex > 0 ? $" from WP {pointIndex + 1}" : "")}");

        // Only a reminder (see NavigateRoute): the drag alarm sounds as
        // soon as the boat leaves the circle.
        if (Data.AnchorActive)
        {
            Toasts.Show("Anchor still active - raise it before getting under way to silence the drag alarm",
                ToastLevel.Info, durationSec: 8);
        }
        // Force an immediate route draw instead of waiting for
        // the next delta tick to notice the href change. Before the chart
        // is there, its start draws the route.
        if (_live is not { } live) return;
        try { await live.ActiveRoute.SyncAsync(Data, EnabledRoutes, _routes.Items); }
        catch (Exception ex) { Toasts.LogException(ex, "Start route"); }
    }
}

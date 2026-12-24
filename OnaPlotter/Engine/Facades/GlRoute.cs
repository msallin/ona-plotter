using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IMapRouteJs"/> on the engine: the routes go to the route layer,
/// and the next-leg course line, which the per-tick frame draws, to the
/// own-ship layer (<see cref="GlMapLayers"/>).
/// </summary>
public sealed class GlRoute(GlMapLayerRoute layers) : IMapRouteJs
{
    private GlMapLayers L => layers.Current;

    public Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels = null) =>
        L.Routes.UpdateRouteAsync(id, name, coords, totalNm, pointLabels);

    public Task RemoveRouteAsync(string id) => L.Routes.RemoveRouteAsync(id);

    public Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm, bool stopping) =>
        L.Routes.SetActiveRouteAsync(coords, wpIndex, routeId, routeName, totalNm, stopping);

    public Task ClearActiveRouteAsync() => L.Routes.ClearActiveRouteAsync();

    public Task SetActiveRouteWaypointLabelsAsync(RouteWaypointLabel?[] labels) =>
        L.Routes.SetActiveRouteWaypointLabelsAsync(labels);

    public Task SetActiveOverlayHiddenAsync(bool hidden) => L.Routes.SetActiveOverlayHiddenAsync(hidden);
    public Task SetActiveRouteStoppingAsync(bool stopping) => L.Routes.SetActiveRouteStoppingAsync(stopping);
    public Task ClearCourseLineAsync() => L.OwnShip.ClearCourseLineAsync();
}

using OnaPlotter.Models;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services;

/// <summary>Who moves the active route on at a waypoint.</summary>
public enum RouteAdvancer
{
    /// <summary>Only the helm.</summary>
    None,
    /// <summary><see cref="AutoAdvanceService"/>.</summary>
    ThisPlotter,
    /// <summary>The Signal K server.</summary>
    Server,
}

/// <summary>
/// The one rule for who moves the active route on. A server that has the
/// setting decides alone, also when it is off: the helm's own switch is for
/// servers without it. While the server has not told, the switch counts, and
/// <see cref="AutoAdvanceService"/> asks the server before it moves anything.
/// </summary>
public static class RouteAdvancePolicy
{
    /// <summary>Who moves on the route that <paramref name="data"/> holds.</summary>
    public static RouteAdvancer Of(NavigationData data, INavPreferences preferences) => data.ServerAutoAdvance switch
    {
        { AdvancesRoutes: true } => RouteAdvancer.Server,
        { IsPresent: true } => RouteAdvancer.None,
        _ => preferences.AutoAdvanceWaypoints ? RouteAdvancer.ThisPlotter : RouteAdvancer.None,
    };
}

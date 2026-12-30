using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>How far it is to a waypoint and how long it takes.</summary>
/// <param name="Meters">Along the route from the boat; null when the boat's
/// position is not known, or the waypoint is behind it.</param>
/// <param name="Seconds">At the current speed; null as well while the boat is
/// too slow to tell.</param>
public readonly record struct PointProgress(double? Meters, double? Seconds);

/// <summary>What the distances and times along the active route start
/// from.</summary>
/// <param name="MetersToNext">From the boat to the next waypoint.</param>
/// <param name="SecondsToNext">The server's time to the next waypoint.</param>
/// <param name="RouteSeconds">The server's time to the end of the
/// route.</param>
/// <param name="SpeedMs">Speed over ground, m/s.</param>
public readonly record struct RouteApproach(
    double? MetersToNext, double? SecondsToNext, double? RouteSeconds, double? SpeedMs)
{
    /// <summary>The approach of the boat to <paramref name="next"/>. Without a
    /// live position nothing is known: the server's values are as old as the
    /// fix. They count only for the waypoint they are of: the number of the next
    /// one comes before its place, and the new values after it.</summary>
    /// <param name="data">The boat and its course.</param>
    /// <param name="next">The next waypoint, <c>[lat, lon]</c>.</param>
    /// <param name="speedMs">The speed the times assume.</param>
    public static RouteApproach Of(NavigationData data, double[] next, double? speedMs)
    {
        if (data.IsPositionStale || data.Latitude is not { } lat) return default;
        double lon = data.Longitude!.Value;
        bool isTold = NavigationData.IsSameWaypoint((next[0], next[1]), (data.CourseNextPointLatitude, data.CourseNextPointLongitude));
        double meters = isTold && data.CourseNextPointDistance is { } told and >= 0 && double.IsFinite(told)
            ? told : GeoMath.HaversineMeters(lat, lon, next[0], next[1]);
        return isTold ? new(meters, data.CourseNextPointTimeToGo, data.ActiveRouteTimeToGo, speedMs) : new(meters, null, null, speedMs);
    }
}

/// <summary>
/// The one chain of distances and times from the boat along the active route,
/// for everything that says when it will be where: the list of the route's
/// points, the waypoints' tooltips and the weather along the route
/// (<see cref="RouteForecast"/>).
/// <list type="bullet">
/// <item>the next waypoint and the end of the route: the server's times to go,
/// which the route card shows as well;</item>
/// <item>the waypoints between: by their distance between those two;</item>
/// <item>what the server does not tell: by the distance at the boat's
/// speed;</item>
/// <item>no times at all below <see cref="MinSpeedMs"/>.</item>
/// </list>
/// <code>
/// legs of 6 nm, 6 kn, next waypoint 6 nm away -> 6 nm 1 h, 12 nm 2 h, 18 nm 3 h
/// </code>
/// </summary>
public readonly struct RoutePointProgress
{
    /// <summary>Below this the times mean nothing (drifting, hove to,
    /// alongside); 0.5 kn.</summary>
    internal const double MinSpeedMs = 0.5 / Unit.MsToKnots;

    private readonly double[] _along;
    private readonly int _next;
    private readonly double? _metersToNext;
    private readonly double? _secondsToNext;
    // Seconds a metre of the route after the next waypoint takes.
    private readonly double _pace;

    /// <param name="along">Metres from the route's first point to each one, in
    /// travel order (<see cref="RouteProgress.AlongMeters"/>).</param>
    /// <param name="next">Index of the next waypoint in it.</param>
    /// <param name="boat">Where the boat is on the way to it.</param>
    public RoutePointProgress(double[] along, int next, in RouteApproach boat)
    {
        _along = along;
        _next = next;
        _metersToNext = boat.MetersToNext;
        if (boat.SpeedMs is not { } speed || !double.IsFinite(speed) || speed < MinSpeedMs || next >= along.Length) return;
        double beyond = along[^1] - along[next];
        double? toEnd = boat.RouteSeconds is { } route && double.IsFinite(route) && route > 0 ? route : null;
        _secondsToNext = boat.SecondsToNext is { } told && double.IsFinite(told) && told >= 0 ? told
            // At the waypoint already, there may be nothing to divide.
            : boat.MetersToNext is 0 ? 0
            : boat.MetersToNext / (toEnd is { } all ? (boat.MetersToNext + beyond) / all : speed);
        // Of two different fixes the one time can be behind the other.
        _pace = beyond > 0 && toEnd - _secondsToNext is { } rest and >= 0 ? rest / beyond : 1 / speed;
    }

    /// <summary>The progress to the waypoint at <paramref name="index"/>;
    /// empty for one the boat has passed.</summary>
    public PointProgress At(int index)
    {
        if (index < _next || index >= _along.Length) return default;
        double beyond = _along[index] - _along[_next];
        return new(_metersToNext + beyond, _secondsToNext + beyond * _pace);
    }
}

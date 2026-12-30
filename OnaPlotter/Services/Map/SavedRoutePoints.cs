using System.Runtime.CompilerServices;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>The points of a saved route, read once per version of the route:
/// a changed one comes as another object.</summary>
/// <param name="Line">The points its line is drawn through, each
/// <c>[lat, lon]</c>. Empty when one of them cannot be read.</param>
/// <param name="Along">Metres from the first of them to each one.</param>
/// <param name="Bounds">The box round the points that can be read; it goes on
/// past 180 degrees for a route across the antimeridian. Null without
/// any.</param>
internal sealed record SavedRoutePoints(double[][] Line, double[] Along, GeoBounds? Bounds)
{
    private static readonly ConditionalWeakTable<SignalkRoute, SavedRoutePoints> Read = [];

    public static SavedRoutePoints Of(SignalkRoute route) => Read.GetValue(route, static r =>
    {
        var points = ReadablePoints(r);
        double[][] line = RouteGeometry.IsWhole(r, points) ? points : [];
        return new(line, RouteProgress.AlongMeters(line), BoundsOf(points));
    });

    /// <summary>The points of a saved route for their list; null when they
    /// cannot be read.</summary>
    public static RoutePoints? PointsOf(SignalkRoute route) =>
        Of(route) is { Line.Length: > 1 } shape
            ? new(route.Id, shape.Line, shape.Along, LabelsOf(route), Next: null, Reverse: false)
            : null;

    /// <summary>Name and description of each point of the line; null when none
    /// has any, so a plain route holds nothing extra.</summary>
    public static string?[]? LabelsOf(SignalkRoute route) =>
        RoutePointLabels.Build(RoutePointMetaMerge.ForParsedRoute(route), Of(route).Line.Length) is { } labels
            && RoutePointLabels.Any(labels) ? labels : null;

    /// <summary>The points of a route as <c>[lat, lon]</c> pairs, a new array
    /// at every call. A position the helm can't use (null or string member,
    /// fewer than two numbers, past a pole) is skipped rather than thrown on:
    /// the server's schema rejects those on write, but resources written
    /// straight to disk or by an older server still carry them. Altitude is
    /// dropped.
    /// <code>
    /// [[24.95, 60.15, 1.5], [24.96, null], [24.97, 60.16]]
    ///   -> [[60.15, 24.95], [60.16, 24.97]]
    /// </code></summary>
    public static double[][] ReadablePoints(SignalkRoute route) =>
        route.Feature?.Geometry?.Coordinates.ToLineString() ?? [];

    private static GeoBounds? BoundsOf(double[][] points)
    {
        if (points.Length == 0) return null;
        // A copy: the line keeps the longitudes of the route.
        double[][] joined = [.. points.Select(p => (double[])[p[0], p[1]])];
        ChartPosition.JoinAcrossAntimeridian(joined);
        return new(joined.Min(p => p[0]), joined.Min(p => p[1]), joined.Max(p => p[0]), joined.Max(p => p[1]));
    }
}

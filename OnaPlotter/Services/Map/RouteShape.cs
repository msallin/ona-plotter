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
/// <param name="Bounds">The box round the points that can be read; null
/// without any.</param>
internal sealed record RouteShape(double[][] Line, GeoBounds? Bounds)
{
    private static readonly ConditionalWeakTable<SignalkRoute, RouteShape> Read = [];

    public static RouteShape Of(SignalkRoute route) => Read.GetValue(route, static r =>
    {
        var points = ReadablePoints(r);
        return new(RouteGeometry.IsWhole(r, points) ? points : [], BoundsOf(points));
    });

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

    private static GeoBounds? BoundsOf(double[][] points) => points.Length == 0
        ? null
        : new(points.Min(p => p[0]), points.Min(p => p[1]), points.Max(p => p[0]), points.Max(p => p[1]));
}

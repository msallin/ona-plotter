using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Routes;

/// <summary>
/// A copy of a route that ends at one of its waypoints, for a server that
/// follows every route to its last point. It has the waypoints in the order they
/// are followed, so it is followed forwards, and all of them up to the end, the
/// passed ones too: every waypoint keeps its number, for the helm and for a move
/// that another plotter sent for the route and that reaches the copy instead.
/// <para>The server starts a leg at the waypoint before. Where the current leg
/// did not start there (it was started anew at the boat), its start takes the
/// place of that waypoint, which is passed, or the boat would get another line to
/// steer by. On the first leg there is none: the server starts it at the boat,
/// as when the route was started.</para>
/// <para>A copy is of one leg only. On an earlier one that start would lie ahead
/// of the boat.</para>
/// <para>Every waypoint keeps the name the server tells it by, the generic ones
/// their number: an autopilot takes a new name for a new leg.</para>
/// </summary>
internal static class TemporaryRouteCopy
{
    /// <summary>Copies <paramref name="route"/>, all of whose points can be
    /// read.</summary>
    /// <param name="route">The route as the server has it.</param>
    /// <param name="coords">Its points in the order they are followed.</param>
    /// <param name="reverse">It is followed from its end.</param>
    /// <param name="end">Index of the last waypoint of the copy, as
    /// followed.</param>
    /// <param name="next">Index of the next waypoint, as followed.</param>
    /// <param name="legStart">Where the current leg began; null when that is not
    /// known.</param>
    /// <returns>The resource to store.</returns>
    public static JsonObject Of(SignalkRoute route, double[][] coords, bool reverse, int end, int next,
        (double Latitude, double Longitude)? legStart)
    {
        var properties = route.Feature!.Properties;
        var stored = RouteProgress.InTravelOrder([.. route.Feature.Geometry!.Coordinates.EnumerateArray()], reverse);
        var meta = new JsonElement?[stored.Length];
        if (properties?.CoordinatesMeta is { ValueKind: JsonValueKind.Array } entries)
            for (int i = 0; i < Math.Min(meta.Length, entries.GetArrayLength()); i++) meta[i] = entries[i];
        meta = RouteProgress.InTravelOrder(meta, reverse);

        double[][] points = coords[..(end + 1)];
        var positions = new JsonNode?[end + 1];
        var pointEntries = new JsonNode?[end + 1];
        for (int i = 0; i <= end; i++)
        {
            positions[i] = JsonArray.Create(stored[i]);
            pointEntries[i] = Entry(meta[i], i);
        }
        if (next > 0 && legStart is { } start
            && !NavigationData.IsSameWaypoint((points[next - 1][0], points[next - 1][1]), start))
        {
            points[next - 1] = [start.Latitude, start.Longitude];
            positions[next - 1] = new JsonArray(start.Longitude, start.Latitude);
            pointEntries[next - 1] = TemporaryRoute.LegStartEntry();
        }

        string endName = (string)pointEntries[end]!["name"]!;
        // A copy of a copy is still one of the route the helm saved.
        string source = (route.IsTemporary ? TemporaryRoute.SourceNameOf(route) : null)
            ?? (string.IsNullOrWhiteSpace(route.Name) ? "Route" : route.Name);
        string name = $"{source} → {(RoutePointNames.IsGeneric(endName) ? $"WP {end + 1}" : endName)}";
        string description = (string.IsNullOrWhiteSpace(route.Description) ? properties?.Description : route.Description) ?? "";
        var copy = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["distance"] = RouteProgress.TotalDistanceMeters(points),
            ["feature"] = new JsonObject
            {
                ["type"] = "Feature",
                ["geometry"] = new JsonObject { ["type"] = "LineString", ["coordinates"] = new JsonArray(positions) },
                ["properties"] = new JsonObject
                {
                    ["name"] = name,
                    ["description"] = description,
                    ["coordinatesMeta"] = new JsonArray(pointEntries),
                },
            },
        };
        TemporaryRoute.Set(copy, source, (route.IsTemporary ? TemporaryRoute.SourceIdOf(route) : null) ?? route.Id);
        return copy;
    }

    // The entry of a point as it is stored, with the name the server gives a
    // point without one (its Course API, getRoutePointName).
    // {"href":"/resources/waypoints/a"}, 2 -> {"href":"/resources/waypoints/a","name":"WP3"}
    private static JsonObject Entry(JsonElement? stored, int index)
    {
        var entry = stored is { ValueKind: JsonValueKind.Object } kept ? JsonObject.Create(kept)! : [];
        if (stored is not { ValueKind: JsonValueKind.Object } from
            || !from.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(name.GetString()))
            entry["name"] = $"WP{index + 1}";
        return entry;
    }
}

namespace OnaPlotter.Services.Map;

/// <summary>A route as the list of its points shows it: the active one in the
/// order it is followed, or a saved one as it is stored.</summary>
/// <param name="RouteId">Id of the route.</param>
/// <param name="Coords">Its points, <c>[lat, lon]</c> each.</param>
/// <param name="Along">Metres from the first point to each one.</param>
/// <param name="Labels">Name and description of each point
/// (<c>RoutePointLabels</c>), null where it has none; null when none
/// has.</param>
/// <param name="Next">Index of the next waypoint of the active route; null
/// for a saved one.</param>
/// <param name="Reverse">The active route is followed from its end.</param>
public sealed record RoutePoints(
    string RouteId, double[][] Coords, double[] Along, string?[]? Labels, int? Next, bool Reverse)
{
    /// <summary>Whether the active route can end at its waypoint
    /// <paramref name="index"/>: one the boat has still to reach, with a leg to
    /// it, and not the one it ends at anyway.</summary>
    public bool CanEndAt(int index) => Next is { } next && index >= Math.Max(next, 1) && index < Coords.Length - 1;

    /// <summary>The waypoint at <paramref name="index"/> of the active route,
    /// for a move of the helm's.</summary>
    public PressedWaypoint Pressed(int index) => new(index, RouteId, Reverse, index == Next);
}

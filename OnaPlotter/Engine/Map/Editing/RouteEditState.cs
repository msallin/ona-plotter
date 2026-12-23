namespace OnaPlotter.Engine.Map.Editing;

/// <summary>Snapshot of the route-edit overlay: vertices in
/// <c>[lat, lon]</c> order and, parallel to them, each vertex's index in
/// the route as loaded (-1 = added during the edit).
/// <code>
/// { "coords": [[60.1, 24.9], [60.2, 25.0]], "origins": [1, -1] }
/// </code></summary>
public sealed record RouteEditState(double[][] Coords, int[] Origins);

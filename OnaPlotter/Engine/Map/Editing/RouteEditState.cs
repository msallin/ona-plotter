namespace OnaPlotter.Engine.Map.Editing;

/// <summary>Snapshot of the route-edit overlay: vertices in
/// <c>[lat, lon]</c> order and, parallel to them, each vertex's index in
/// the route as loaded (-1 = added during the edit).
/// <code>
/// Coords [[60.1, 24.9], [60.2, 25.0]], Origins [1, -1]
/// </code></summary>
/// <param name="Coords">The vertices.</param>
/// <param name="Origins">Their indices in the route as loaded.</param>
/// <param name="CanUndo">There is an edit to take back.</param>
public sealed record RouteEditState(double[][] Coords, int[] Origins, bool CanUndo);

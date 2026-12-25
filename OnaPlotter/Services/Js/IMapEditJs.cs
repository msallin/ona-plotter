using OnaPlotter.Engine.Map.Editing;
namespace OnaPlotter.Services.Js;

/// <summary>
/// Typed C# contract over the map's route-edit, polygon-edit and
/// measure-tool surface. Coordinates are <c>[lat, lon]</c> pairs.
/// </summary>
public interface IMapEditJs
{
    /// <summary>The route or the polygon being edited has changed, by the
    /// helm on the chart or by a call. Raised within the frame that draws the
    /// change, at most once per frame: read the drawing after it, not in the
    /// handler. The ruler does not raise it.</summary>
    event Action? DrawingChanged;

    /// <summary>Enter route-edit mode (fresh route). Hooks click-to-add
    /// + drag-to-reposition handlers on the map.</summary>
    Task StartRouteEditAsync();

    /// <summary>Exit route-edit mode. Removes the edit overlay + click
    /// handlers; safe to call when not in edit mode.</summary>
    Task StopRouteEditAsync();

    /// <summary>Seed the route-edit overlay with an existing route's
    /// vertices so the user can mutate in place.</summary>
    Task LoadRouteForEditAsync(double[][] coords);

    /// <summary>Remove the waypoint at the given 0-based index from
    /// the route-edit overlay.</summary>
    Task RemoveRouteEditWaypointAsync(int index);

    /// <summary>Flip the route-edit waypoint order in place.</summary>
    Task ReverseEditRouteAsync();

    /// <summary>Returns the current route-edit vertices together with
    /// each vertex's index in the route as loaded (-1 when added during
    /// the edit), read in one call so the two always describe the same
    /// edit step. Null when no route is being edited, and once the
    /// chart is torn down. The page derives the stats (count + total
    /// NM) from the coords via <c>RouteProgress.TotalDistanceMeters</c>; the
    /// origins feed <c>RoutePointMetaMerge.Apply</c>.</summary>
    Task<RouteEditState?> GetEditRouteStateAsync();

    /// <summary>Enter polygon-edit mode (fresh region). Hooks
    /// click-to-add-vertex + drag-to-reposition handlers.</summary>
    Task StartPolygonEditAsync();

    /// <summary>Seed the polygon-edit overlay with an existing region's
    /// outer ring so the user can mutate vertices in place. Caller
    /// drops the closing duplicate vertex first.</summary>
    Task LoadPolygonForEditAsync(double[][] coords);

    /// <summary>Exit polygon-edit mode. Removes the edit overlay +
    /// click handlers.</summary>
    Task StopPolygonEditAsync();

    /// <summary>Drop the most-recently-added vertex from the
    /// polygon-edit overlay. Bound to the Undo button on the edit
    /// bar.</summary>
    Task UndoLastPolygonVertexAsync();

    /// <summary>Remove the vertex at the given 0-based index from the
    /// polygon-edit overlay.</summary>
    Task RemovePolygonEditVertexAsync(int index);

    /// <summary>Returns the current polygon-edit vertices (open ring -
    /// no closing duplicate). Null when no polygon is being edited, and
    /// when the chart has torn down.</summary>
    Task<double[][]?> GetPolygonEditCoordsAsync();

    /// <summary>Toggle the bearing-line measure tool. While active,
    /// taps drop ruler points and the map renders a multi-leg
    /// polyline with leg-distance labels.</summary>
    Task SetMeasureModeAsync(bool active);

    /// <summary>Drop a fresh two-point measurement: own boat as the
    /// moving anchor, the given lat/lon as the fixed endpoint.</summary>
    Task MeasureFromVesselToAsync(double lat, double lon);

    /// <summary>Activate the measure tool and seed a single fixed
    /// point at the given lat/lon. The helm's next tap on the chart
    /// adds the second point and the running tooltip kicks in. Used
    /// by "Measure from here" in the map context menu.</summary>
    Task MeasureFromPointAsync(double lat, double lon);
}

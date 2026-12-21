using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Pushes the Stop Navigation dim to the chart's drawn route: dimmed from
/// the tap until the stop ended (<see cref="StopNavigationFlow.StopInProgress"/>),
/// lifted after. The flow outlives the Map page, so a stop started
/// elsewhere (the Resources page) is dimmed as soon as the chart opens.
/// The page calls <see cref="SyncAsync"/> once its route JS is ready, on
/// every <see cref="StopNavigationFlow.Changed"/> and on every data tick.
/// Pushes only a change; a new stop (<see cref="StopNavigationFlow.StopSerial"/>)
/// is a change even when the last one it saw was still dimmed, so a stop
/// that ended unseen cannot leave the next one undimmed.
/// </summary>
public sealed class CourseStopDim
{
    private readonly StopNavigationFlow _flow;
    private readonly IMapRouteJs _routeJs;
    // What the chart holds; it starts undimmed.
    private bool _dimmed;
    private int _serial;

    /// <param name="flow">The app's stop owner.</param>
    /// <param name="routeJs">The chart's route renderer.</param>
    public CourseStopDim(StopNavigationFlow flow, IMapRouteJs routeJs)
    {
        _flow = flow ?? throw new ArgumentNullException(nameof(flow));
        _routeJs = routeJs ?? throw new ArgumentNullException(nameof(routeJs));
        _serial = flow.StopSerial;
    }

    /// <summary>Brings the chart's dim in line with the stop.</summary>
    public Task SyncAsync()
    {
        bool dim = _flow.StopInProgress;
        int serial = _flow.StopSerial;
        if (dim == _dimmed && (!dim || serial == _serial)) return Task.CompletedTask;
        _dimmed = dim;
        _serial = serial;
        return _routeJs.SetActiveRouteStoppingAsync(dim);
    }
}

using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary><see cref="IMapEditJs"/> on the engine, over the edit layer
/// (<see cref="GlMapLayers"/>).</summary>
public sealed class GlEdit(GlMapLayerRoute layers) : IMapEditJs
{
    private GlMapLayers L => layers.Current;

    public event Action? DrawingChanged
    {
        add => L.Edit.DrawingChanged += value;
        remove => L.Edit.DrawingChanged -= value;
    }

    public Task StartRouteEditAsync() => L.Edit.StartRouteEditAsync();
    public Task StopRouteEditAsync() => L.Edit.StopRouteEditAsync();
    public Task LoadRouteForEditAsync(double[][] coords) => L.Edit.LoadRouteForEditAsync(coords);
    public Task RemoveRouteEditWaypointAsync(int index) => L.Edit.RemoveRouteEditWaypointAsync(index);
    public Task ReverseEditRouteAsync() => L.Edit.ReverseEditRouteAsync();
    public Task<RouteEditState?> GetEditRouteStateAsync() => L.Edit.GetEditRouteStateAsync();
    public Task StartPolygonEditAsync() => L.Edit.StartPolygonEditAsync();
    public Task LoadPolygonForEditAsync(double[][] coords) => L.Edit.LoadPolygonForEditAsync(coords);
    public Task StopPolygonEditAsync() => L.Edit.StopPolygonEditAsync();
    public Task UndoLastPolygonVertexAsync() => L.Edit.UndoLastPolygonVertexAsync();
    public Task RemovePolygonEditVertexAsync(int index) => L.Edit.RemovePolygonEditVertexAsync(index);
    public Task<double[][]?> GetPolygonEditCoordsAsync() => L.Edit.GetPolygonEditCoordsAsync();
    public Task SetMeasureModeAsync(bool active) => L.Edit.SetMeasureModeAsync(active);
    public Task MeasureFromVesselToAsync(double lat, double lon) => L.Edit.MeasureFromVesselToAsync(lat, lon);
    public Task MeasureFromPointAsync(double lat, double lon) => L.Edit.MeasureFromPointAsync(lat, lon);
}

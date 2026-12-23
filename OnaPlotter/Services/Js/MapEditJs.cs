using Microsoft.JSInterop;
using OnaPlotter.Engine.Map.Editing;

namespace OnaPlotter.Services.Js;

/// <summary>
/// <see cref="IMapEditJs"/> backed by an <see cref="IJSObjectReference"/>
/// handle to the leafletInterop.js module. Centralises the
/// JSDisconnected / ObjectDisposed swallow so call sites don't each
/// re-implement it. After <see cref="MarkDisposed"/> every
/// method becomes a silent no-op.
/// </summary>
public sealed class MapEditJs : IMapEditJs
{
    private readonly SafeJsModule _js;

    public MapEditJs(IJSObjectReference module)
    {
        _js = new SafeJsModule(module);
    }

    public void MarkDisposed() => _js.MarkDisposed();

    public Task StartRouteEditAsync()
        => _js.InvokeVoidAsync("startRouteEdit");

    public Task StopRouteEditAsync()
        => _js.InvokeVoidAsync("stopRouteEdit");

    public Task LoadRouteForEditAsync(double[][] coords)
        => _js.InvokeVoidAsync("loadRouteForEdit", (object)coords);

    public Task RemoveRouteEditWaypointAsync(int index)
        => _js.InvokeVoidAsync("removeRouteEditWaypoint", index);

    public Task ReverseEditRouteAsync()
        => _js.InvokeVoidAsync("reverseEditRoute");

    public Task<RouteEditState?> GetEditRouteStateAsync()
        => _js.InvokeAsync<RouteEditState?>(null, "getEditRouteState");

    public Task StartPolygonEditAsync()
        => _js.InvokeVoidAsync("startPolygonEdit");

    public Task LoadPolygonForEditAsync(double[][] coords)
        => _js.InvokeVoidAsync("loadPolygonForEdit", (object)coords);

    public Task StopPolygonEditAsync()
        => _js.InvokeVoidAsync("stopPolygonEdit");

    public Task UndoLastPolygonVertexAsync()
        => _js.InvokeVoidAsync("undoLastPolygonVertex");

    public Task RemovePolygonEditVertexAsync(int index)
        => _js.InvokeVoidAsync("removePolygonEditVertex", index);

    public Task<double[][]?> GetPolygonEditCoordsAsync()
        => _js.InvokeAsync<double[][]?>(null, "getPolygonEditCoords");

    public Task SetMeasureModeAsync(bool active)
        => _js.InvokeVoidAsync("setMeasureMode", active);

    public Task MeasureFromVesselToAsync(double lat, double lon)
        => _js.InvokeVoidAsync("measureFromVesselTo", lat, lon);

    public Task MeasureFromPointAsync(double lat, double lon)
        => _js.InvokeVoidAsync("measureFromPoint", lat, lon);
}

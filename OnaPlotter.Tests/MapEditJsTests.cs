using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the MapEditJs wrapper around the leafletInterop.js
/// route-edit, polygon-edit, and measure-tool surface. Mirrors
/// <see cref="MapAnchorJsTests"/> in shape: representative happy
/// paths via the recording fake, dispose gate via MarkDisposed,
/// swallow / propagate via the throw-next flags. Doesn't pin every
/// no-arg method individually since the lifecycle calls share the
/// same InvokeSafe path.
/// </summary>
public class MapEditJsTests
{
    [Test]
    public async Task StartRouteEditAsync_NoArgs()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        await sut.StartRouteEditAsync();

        await Assert.That(fake.Calls[0].id).IsEqualTo("startRouteEdit");
        await Assert.That(fake.Calls[0].args.Length).IsEqualTo(0);
    }

    [Test]
    public async Task StopRouteEditAsync_NoArgs()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        await sut.StopRouteEditAsync();

        await Assert.That(fake.Calls[0].id).IsEqualTo("stopRouteEdit");
    }

    [Test]
    public async Task LoadRouteForEditAsync_PassesCoordsAsSingleArg()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);
        var coords = new[] { new[] { 54.5, 11.2 } };

        await sut.LoadRouteForEditAsync(coords);

        await Assert.That(fake.Calls[0].id).IsEqualTo("loadRouteForEdit");
        // (object) cast in the impl ensures the array lands as one
        // parameter, not as N spread args.
        await Assert.That(fake.Calls[0].args.Length).IsEqualTo(1);
        await Assert.That(fake.Calls[0].args[0]).IsSameReferenceAs(coords);
    }

    [Test]
    public async Task RemoveRouteEditWaypointAsync_PassesIndex()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        await sut.RemoveRouteEditWaypointAsync(3);

        await Assert.That(fake.Calls[0].id).IsEqualTo("removeRouteEditWaypoint");
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo(3);
    }

    [Test]
    public async Task ReverseEditRouteAsync_NoArgs()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        await sut.ReverseEditRouteAsync();

        await Assert.That(fake.Calls[0].id).IsEqualTo("reverseEditRoute");
    }

    [Test]
    public async Task LoadPolygonForEditAsync_PassesCoordsAsSingleArg()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);
        var coords = new[] { new[] { 54.5, 11.2 }, new[] { 54.6, 11.3 }, new[] { 54.4, 11.1 } };

        await sut.LoadPolygonForEditAsync(coords);

        await Assert.That(fake.Calls[0].id).IsEqualTo("loadPolygonForEdit");
        await Assert.That(fake.Calls[0].args.Length).IsEqualTo(1);
        await Assert.That(fake.Calls[0].args[0]).IsSameReferenceAs(coords);
    }

    [Test]
    public async Task SetMeasureModeAsync_PassesBool()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        await sut.SetMeasureModeAsync(true);

        await Assert.That(fake.Calls[0].id).IsEqualTo("setMeasureMode");
        await Assert.That((bool)fake.Calls[0].args[0]!).IsTrue();
    }

    [Test]
    public async Task MeasureFromVesselToAsync_PassesLatLon()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        await sut.MeasureFromVesselToAsync(54.5, 11.2);

        await Assert.That(fake.Calls[0].id).IsEqualTo("measureFromVesselTo");
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo(54.5);
        await Assert.That(fake.Calls[0].args[1]).IsEqualTo(11.2);
    }

    [Test]
    public async Task MeasureFromPointAsync_PassesLatLon()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        await sut.MeasureFromPointAsync(48.01, 7.86);

        await Assert.That(fake.Calls[0].id).IsEqualTo("measureFromPoint");
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo(48.01);
        await Assert.That(fake.Calls[0].args[1]).IsEqualTo(7.86);
    }

    [Test]
    public async Task RemovePolygonEditVertexAsync_PassesIndex()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        await sut.RemovePolygonEditVertexAsync(0);

        await Assert.That(fake.Calls[0].id).IsEqualTo("removePolygonEditVertex");
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo(0);
    }

    [Test]
    public async Task MarkDisposed_SubsequentCallsAreNoOps()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);

        sut.MarkDisposed();
        await sut.StartRouteEditAsync();
        await sut.StopRouteEditAsync();
        await sut.StartPolygonEditAsync();
        await sut.StopPolygonEditAsync();
        await sut.UndoLastPolygonVertexAsync();
        await sut.SetMeasureModeAsync(true);

        await Assert.That(fake.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task JsDisconnectedException_IsSwallowed()
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var sut = new MapEditJs(fake);

        await sut.SetMeasureModeAsync(true);
        await Assert.That(fake.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ObjectDisposedException_IsSwallowed()
    {
        var fake = new RecordingJsRef { ThrowDisposedNext = true };
        var sut = new MapEditJs(fake);

        await sut.UndoLastPolygonVertexAsync();
        await Assert.That(fake.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task JsException_Propagates()
    {
        var fake = new RecordingJsRef { ThrowJsExceptionNext = true };
        var sut = new MapEditJs(fake);

        await Assert.ThrowsAsync<JSException>(() => sut.StartRouteEditAsync());
    }

    // Route-edit stats (count + total NM) are derived in C# from
    // getEditRouteState + RouteProgress
    // .TotalDistanceMeters. The route-edit-stats poll behaviour is
    // exercised end-to-end through the in-page UpdateRouteStats path
    // and the existing GetEditRouteStateAsync test below.

    [Test]
    public async Task GetEditRouteStateAsync_ReturnsJsPayloadAsIs()
    {
        var fake = new RecordingJsRef();
        var state = new RouteEditState(
            [[54.5, 11.2], [54.6, 11.3]],
            [1, -1]);
        fake.Returns["getEditRouteState"] = state;
        var sut = new MapEditJs(fake);

        var result = await sut.GetEditRouteStateAsync();

        await Assert.That(fake.Calls[0].id).IsEqualTo("getEditRouteState");
        await Assert.That(fake.Calls[0].args.Length).IsEqualTo(0);
        await Assert.That(result).IsSameReferenceAs(state);
    }

    [Test]
    public async Task RouteEditState_DeserialisesTheJsShape()
    {
        // The interop layer reads the JS object with web defaults
        // (camelCase); pin that the record binds from that shape.
        var json = """{"coords":[[60.1,24.9],[60.2,25.0]],"origins":[1,-1]}""";
        var state = System.Text.Json.JsonSerializer.Deserialize<RouteEditState>(
            json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        await Assert.That(state!.Coords.Length).IsEqualTo(2);
        await Assert.That(state.Coords[1][1]).IsEqualTo(25.0);
        await Assert.That(string.Join(",", state.Origins)).IsEqualTo("1,-1");
    }

    [Test]
    public async Task GetPolygonEditCoordsAsync_ReturnsJsPayloadAsIs()
    {
        var fake = new RecordingJsRef();
        var coords = new double[][] { new[] { 54.5, 11.2 }, new[] { 54.6, 11.3 }, new[] { 54.4, 11.1 } };
        fake.Returns["getPolygonEditCoords"] = coords;
        var sut = new MapEditJs(fake);

        var result = await sut.GetPolygonEditCoordsAsync();

        await Assert.That(fake.Calls[0].id).IsEqualTo("getPolygonEditCoords");
        await Assert.That(result).IsSameReferenceAs(coords);
    }

    [Test]
    public async Task GetEditRouteStateAsync_AfterDisposed_ReturnsNullWithoutCall()
    {
        var fake = new RecordingJsRef();
        var sut = new MapEditJs(fake);
        sut.MarkDisposed();

        var result = await sut.GetEditRouteStateAsync();

        await Assert.That(result).IsNull();
        await Assert.That(fake.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task GetPolygonEditCoordsAsync_OnDisconnected_ReturnsNull()
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var sut = new MapEditJs(fake);

        var result = await sut.GetPolygonEditCoordsAsync();

        await Assert.That(result).IsNull();
    }
}

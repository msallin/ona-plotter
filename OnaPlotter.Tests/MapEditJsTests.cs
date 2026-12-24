using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>
/// What the edit facade reads back.
/// The plain calls are in <see cref="MapFacadeCallTests"/>.
/// </summary>
public class MapEditJsTests
{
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

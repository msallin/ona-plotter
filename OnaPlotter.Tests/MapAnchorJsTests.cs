using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>
/// What the anchor facade reads back.
/// The plain calls are in <see cref="MapFacadeCallTests"/>.
/// </summary>
public class MapAnchorJsTests
{
    [Test]
    public async Task GetAnchorMovedLatLngAsync_CallsGetter()
    {
        // The recording fake returns default(TValue) = null for the
        // nullable struct, so this pins the JS identifier + that a
        // null result (move mode off / nothing dragged) round-trips
        // without throwing.
        var fake = new RecordingJsRef();
        var sut = new MapAnchorJs(fake);

        var result = await sut.GetAnchorMovedLatLngAsync();

        await Assert.That(fake.Calls[0].id).IsEqualTo("getAnchorMovedLatLng");
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task GetAnchorMovedLatLngAsync_WhenDisposed_ReturnsNull()
    {
        // Value-returning calls during teardown must yield the
        // whenDisposed fallback (null) instead of reaching the
        // disposed module reference.
        var fake = new RecordingJsRef();
        var sut = new MapAnchorJs(fake);

        sut.MarkDisposed();
        var result = await sut.GetAnchorMovedLatLngAsync();

        await Assert.That(result).IsNull();
        await Assert.That(fake.Calls.Count).IsEqualTo(0);
    }
}

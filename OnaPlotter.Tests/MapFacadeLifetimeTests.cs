using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The map facades over a module reference that goes away with its page:
/// no call reaches JS after <c>MarkDisposed</c>, and a call cut off by the
/// page unmounting does not throw, so no call site needs its own
/// try/catch.
/// </summary>
public class MapFacadeLifetimeTests
{
    // One facade over a module reference, with a sample of its calls.
    private sealed record Facade(Action MarkDisposed, Func<Task>[] Calls);

    private static Facade Create(string name, RecordingJsRef js)
    {
        switch (name)
        {
            case nameof(MapAnchorJs):
            {
                var sut = new MapAnchorJs(js);
                return new(sut.MarkDisposed,
                [
                    () => sut.SetAnchorAsync(1, 2, 3, false),
                    sut.ClearAnchorAsync,
                    () => sut.SetAnchorRaisingAsync(true),
                    () => sut.UpdateAnchorRadiusAsync(10),
                    () => sut.SetAnchorMoveModeAsync(true),
                    () => sut.SetAnchorPositionAsync(1, 2),
                ]);
            }
            case nameof(MapControlsJs):
            {
                var sut = new MapControlsJs(js, new RecordingLogger<MapControlsJs>());
                return new(sut.MarkDisposed,
                [
                    () => sut.SetFollowAsync(true),
                    () => sut.SetNightModeAsync(true),
                    () => sut.PanToAsync(0, 0),
                    () => sut.ZoomToTrackAsync(default),
                ]);
            }
            case nameof(MapAisJs):
            {
                var sut = new MapAisJs(js);
                var update = new AisUpdatePayload(Seq: 1, BaseSeq: AisUpdatePayload.FullSnapshot,
                    NowUtc: "2026-01-01T12:00:00Z", Vessels: [new() { Context = "abc", Lat = 0, Lon = 0 }], Removed: []);
                return new(sut.MarkDisposed,
                [
                    () => sut.UpdateAisTargetsAsync(update),
                    () => sut.SetAtonsAsync([]),
                    () => sut.SetAtonsVisibleAsync(true),
                    () => sut.SetOwnMmsiAsync("x"),
                    () => sut.SetHarborModeAsync(true),
                ]);
            }
            case nameof(MapEditJs):
            {
                var sut = new MapEditJs(js);
                return new(sut.MarkDisposed,
                [
                    sut.StartRouteEditAsync,
                    sut.StopRouteEditAsync,
                    sut.StartPolygonEditAsync,
                    sut.StopPolygonEditAsync,
                    sut.UndoLastPolygonVertexAsync,
                    () => sut.SetMeasureModeAsync(true),
                ]);
            }
            case nameof(MapResourceJs):
            {
                var sut = new MapResourceJs(js);
                return new(sut.MarkDisposed,
                [
                    () => sut.AddWaypointMarkerAsync("w", 0, 0, null, null, isMob: false, isActive: false),
                    () => sut.RemoveWaypointMarkerAsync("w"),
                    () => sut.AddNoteMarkerAsync("n", 0, 0, null, null, null),
                    () => sut.RemoveNoteMarkerAsync("n"),
                    () => sut.OpenNotePopupAsync("n"),
                    sut.ClearNotesAsync,
                    () => sut.AddRegionAsync("r", new List<double[][]>(), null, null, isHazard: false, areaSqM: 0,
                        centerLat: null, centerLon: null, radiusMeters: null, createdAtIso: null),
                    sut.ClearCirclePreviewAsync,
                ]);
            }
            case nameof(MapRouteJs):
            {
                var sut = new MapRouteJs(js);
                return new(sut.MarkDisposed,
                [
                    () => sut.UpdateRouteAsync("r", null, new[] { new[] { 0.0, 0.0 } }, totalNm: 0),
                    () => sut.RemoveRouteAsync("r"),
                    sut.ClearActiveRouteAsync,
                    () => sut.SetActiveOverlayHiddenAsync(true),
                ]);
            }
            case nameof(MapOverlaysJs):
            {
                var sut = new MapOverlaysJs(js);
                return new(sut.MarkDisposed,
                [
                    () => sut.AddChartLayerAsync("c", "u", 1, 18, 1.0, null, 0, "", false),
                    () => sut.RemoveChartLayerAsync("c"),
                    () => sut.SetWeatherOverlayAsync("u", 1.0),
                    sut.ClearWeatherOverlayAsync,
                    () => sut.SetColoredTrackAsync(Array.Empty<TrackPolylineRun>()),
                    sut.ClearServerTrackAsync,
                    () => sut.SetServerTrackClipToBoundsAsync(true),
                ]);
            }
            default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    [Test]
    [Arguments(nameof(MapAnchorJs))]
    [Arguments(nameof(MapControlsJs))]
    [Arguments(nameof(MapAisJs))]
    [Arguments(nameof(MapEditJs))]
    [Arguments(nameof(MapResourceJs))]
    [Arguments(nameof(MapRouteJs))]
    [Arguments(nameof(MapOverlaysJs))]
    public async Task After_MarkDisposed_No_Call_Reaches_The_Module(string name)
    {
        var js = new RecordingJsRef();
        var facade = Create(name, js);

        facade.MarkDisposed();
        foreach (var call in facade.Calls) await call();

        await Assert.That(js.Calls).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task A_Call_Cut_Off_By_The_Page_Going_Away_Does_Not_Throw(
        [Matrix(nameof(MapAnchorJs), nameof(MapControlsJs), nameof(MapAisJs), nameof(MapEditJs),
            nameof(MapResourceJs), nameof(MapRouteJs), nameof(MapOverlaysJs))] string name,
        [Matrix(true, false)] bool disconnected)
    {
        for (int i = 0; i < Create(name, new RecordingJsRef()).Calls.Length; i++)
        {
            var js = new RecordingJsRef { ThrowDisconnectedNext = disconnected, ThrowDisposedNext = !disconnected };
            await Create(name, js).Calls[i]();
            await Assert.That(js.Calls.Count).IsEqualTo(1);
        }
    }
}

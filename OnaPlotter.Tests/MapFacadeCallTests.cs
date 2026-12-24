using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Each call of a map facade reaches the module under the name the JS side
/// exports, with every argument in its place: a slot that moves would show
/// as a misplaced popup field at runtime. Results are in the tests of the
/// facade, a page that goes away in <see cref="MapFacadeLifetimeTests"/>.
/// </summary>
public class MapFacadeCallTests
{
    private static readonly double[][] Coords = [[54.5, 11.2], [54.6, 11.3], [54.4, 11.1]];

    [Test]
    public async Task Anchor()
    {
        var js = new RecordingJsRef();
        var sut = new MapAnchorJs(js);

        await Check(js, () => sut.SetAnchorAsync(54.5, 11.2, 30, true), "setAnchor", 54.5, 11.2, 30.0, true);
        await Check(js, sut.ClearAnchorAsync, "clearAnchor");
        await Check(js, () => sut.SetAnchorRaisingAsync(true), "setAnchorRaising", true);
        await Check(js, () => sut.UpdateAnchorRadiusAsync(45.5), "updateAnchorRadius", 45.5);
        await Check(js, () => sut.SetAnchorMoveModeAsync(true), "setAnchorMoveMode", true);
        await Check(js, () => sut.SetAnchorPositionAsync(54.5, 11.2), "setAnchorPosition", 54.5, 11.2);
    }

    [Test]
    public async Task Ais()
    {
        var js = new RecordingJsRef();
        var sut = new MapAisJs(js);
        AtonPayload[] atons = [new("buoy1", 1, 2, "Lateral", "Port", false, "B1", null, null)];

        await Check(js, () => sut.SetAtonsAsync(atons), "setAtons", [atons]);
        await Check(js, () => sut.SetAtonsVisibleAsync(true), "setAtonsVisible", true);
        await Check(js, () => sut.SetOwnMmsiAsync("123456789"), "setOwnMmsi", "123456789");
        await Check(js, () => sut.SetHarborModeAsync(false), "setHarborMode", false);
    }

    [Test]
    public async Task Edit()
    {
        var js = new RecordingJsRef();
        var sut = new MapEditJs(js);

        await Check(js, sut.StartRouteEditAsync, "startRouteEdit");
        await Check(js, sut.StopRouteEditAsync, "stopRouteEdit");
        // Coordinates arrive as one parameter, not one per point.
        await Check(js, () => sut.LoadRouteForEditAsync(Coords), "loadRouteForEdit", [Coords]);
        await Check(js, () => sut.RemoveRouteEditWaypointAsync(3), "removeRouteEditWaypoint", 3);
        await Check(js, sut.ReverseEditRouteAsync, "reverseEditRoute");
        await Check(js, () => sut.LoadPolygonForEditAsync(Coords), "loadPolygonForEdit", [Coords]);
        await Check(js, () => sut.RemovePolygonEditVertexAsync(0), "removePolygonEditVertex", 0);
        await Check(js, () => sut.SetMeasureModeAsync(true), "setMeasureMode", true);
        await Check(js, () => sut.MeasureFromVesselToAsync(54.5, 11.2), "measureFromVesselTo", 54.5, 11.2);
        await Check(js, () => sut.MeasureFromPointAsync(48.01, 7.86), "measureFromPoint", 48.01, 7.86);
    }

    [Test]
    public async Task Route()
    {
        var js = new RecordingJsRef();
        var sut = new MapRouteJs(js);
        string?[] names = [null, "Buoy A"];
        RouteWaypointLabel?[] labels = [null, new("14:20 · 14 kn g20", "14 kn g20")];

        await Check(js, () => sut.UpdateRouteAsync("r1", "Plan A", Coords, 6.4, names),
            "updateRoute", "r1", "Plan A", Coords, 6.4, names);
        await Check(js, () => sut.RemoveRouteAsync("r1"), "removeRoute", "r1");
        await Check(js, () => sut.SetActiveRouteAsync(Coords, 2, "rid", "rname", 3.5, true),
            "setActiveRoute", Coords, 2, "rid", "rname", 3.5, true);
        await Check(js, sut.ClearActiveRouteAsync, "clearActiveRoute");
        await Check(js, () => sut.SetActiveOverlayHiddenAsync(true), "setActiveOverlayHidden", true);
        await Check(js, () => sut.SetActiveRouteStoppingAsync(false), "setActiveRouteStopping", false);
        await Check(js, sut.ClearCourseLineAsync, "clearCourseLine");
        await Check(js, () => sut.SetActiveRouteWaypointLabelsAsync(labels), "setActiveRouteWaypointLabels", [labels]);
    }

    [Test]
    public async Task Overlays()
    {
        var js = new RecordingJsRef();
        var sut = new MapOverlaysJs(js);
        double[] bounds = [-10.0, 50.0, 10.0, 60.0];
        TrackPolylineRun[] runs = [new() { Bucket = 2, Coords = Coords }];

        await Check(js, () => sut.AddChartLayerAsync("c1", "https://tiles/{z}/{x}/{y}.png", 1, 18, 0.8, bounds, 2, "© Example", true),
            "addChartLayer", "c1", "https://tiles/{z}/{x}/{y}.png", 1, 18, 0.8, bounds, 2, "© Example", true);
        // A chart of the whole world has no bounds, one of the chart server no attribution.
        await Check(js, () => sut.AddChartLayerAsync("c1", "url", 1, 18, 1.0, null, 0, "", false),
            "addChartLayer", "c1", "url", 1, 18, 1.0, null, 0, "", false);
        await Check(js, () => sut.RemoveChartLayerAsync("c1"), "removeChartLayer", "c1");
        // Unlike coordinates, the ids arrive as one parameter each.
        await Check(js, () => sut.SetChartLayerOrderAsync(["c1", "c2", "c3"]), "setChartLayerOrder", "c1", "c2", "c3");
        await Check(js, () => sut.SetWeatherOverlayAsync("https://radar/{z}/{x}/{y}.png", 0.6),
            "setWeatherOverlay", "https://radar/{z}/{x}/{y}.png", 0.6);
        await Check(js, () => sut.SetWeatherOverlayOpacityAsync(0.4), "setWeatherOverlayOpacity", 0.4);
        await Check(js, sut.ClearWeatherOverlayAsync, "clearWeatherOverlay");
        await Check(js, () => sut.SetColoredTrackAsync(runs), "setColoredTrack", [runs]);
        await Check(js, () => sut.SetServerTrackAsync(Coords, true), "setServerTrack", Coords, true);
        await Check(js, () => sut.SetServerTrackClipToBoundsAsync(false), "setServerTrackClipToBounds", false);
        await Check(js, sut.ClearServerTrackAsync, "clearServerTrack");
    }

    [Test]
    public async Task Resource()
    {
        const string Created = "2026-04-25T12:00:00Z";
        var js = new RecordingJsRef();
        var sut = new MapResourceJs(js);
        IReadOnlyList<double[][]> rings = [Coords];

        await Check(js, () => sut.AddWaypointMarkerAsync("w1", 54.5, 11.2, "Buoy A", Created, isMob: false, isActive: false),
            "addWaypointMarker", "w1", 54.5, 11.2, "Buoy A", Created, false, false);
        await Check(js, () => sut.AddWaypointMarkerAsync("mob1", 54.5, 11.2, null, null, isMob: true, isActive: true),
            "addWaypointMarker", "mob1", 54.5, 11.2, null, null, true, true);
        // A man overboard that was cleared stays on the chart as history.
        await Check(js, () => sut.AddWaypointMarkerAsync("mob1", 54.5, 11.2, "MOB", Created, isMob: true, isActive: false),
            "addWaypointMarker", "mob1", 54.5, 11.2, "MOB", Created, true, false);
        await Check(js, () => sut.RemoveWaypointMarkerAsync("w1"), "removeWaypointMarker", "w1");
        await Check(js, () => sut.AddNoteMarkerAsync("n1", 54.5, 11.2, "title", "description", Created),
            "addNoteMarker", "n1", 54.5, 11.2, "title", "description", Created);
        // Notes of other Signal K clients have no creation time.
        await Check(js, () => sut.AddNoteMarkerAsync("n1", 54.5, 11.2, "title", "description", null),
            "addNoteMarker", "n1", 54.5, 11.2, "title", "description", null);
        await Check(js, () => sut.RemoveNoteMarkerAsync("n1"), "removeNoteMarker", "n1");
        await Check(js, sut.ClearNotesAsync, "clearNotes");
        await Check(js, () => sut.OpenNotePopupAsync("n1"), "openNotePopup", "n1");
        await Check(js, () => sut.AddRegionAsync("rg1", rings, "title", "desc", isHazard: true, areaSqM: 12500.0,
                centerLat: 54.5, centerLon: 11.2, radiusMeters: 50.0, createdAtIso: Created),
            "addRegion", "rg1", rings, "title", "desc", true, 12500.0, 54.5, 11.2, 50.0, Created);
        await Check(js, () => sut.RemoveRegionAsync("rg1"), "removeRegion", "rg1");
        await Check(js, () => sut.FocusRegionAsync("rg1", Coords, new FitInsets(1, 2, 3, 4)),
            "focusRegion", "rg1", Coords, 1.0, 2.0, 3.0, 4.0);
        await Check(js, () => sut.SetCirclePreviewAsync(54.5, 11.2, 250.0), "setCirclePreview", 54.5, 11.2, 250.0);
        await Check(js, sut.ClearCirclePreviewAsync, "clearCirclePreview");
    }

    [Test]
    public async Task An_Error_Of_The_Module_Is_Thrown_On()
    {
        // Only the page going away is quiet: a bug on the JS side must surface.
        (string Facade, Func<IJSObjectReference, Task> Call)[] calls =
        [
            (nameof(MapAnchorJs), js => new MapAnchorJs(js).SetAnchorAsync(54.5, 11.2, 30, true)),
            (nameof(MapAisJs), js => new MapAisJs(js).SetHarborModeAsync(true)),
            (nameof(MapEditJs), js => new MapEditJs(js).StartRouteEditAsync()),
            (nameof(MapRouteJs), js => new MapRouteJs(js).ClearActiveRouteAsync()),
            (nameof(MapOverlaysJs), js => new MapOverlaysJs(js).ClearServerTrackAsync()),
            (nameof(MapResourceJs), js => new MapResourceJs(js).ClearNotesAsync()),
        ];

        foreach (var (facade, call) in calls)
        {
            await Assert.That(() => call(new RecordingJsRef { ThrowJsExceptionNext = true }))
                .Throws<JSException>().Because(facade);
        }
    }

    // Arrays count as the same argument only when they are the same instance.
    private static async Task Check(RecordingJsRef js, Func<Task> call, string id, params object?[] args)
    {
        js.Calls.Clear();
        await call();
        await Assert.That(js.Calls.Count).IsEqualTo(1);
        await Assert.That(js.Calls[0].id).IsEqualTo(id);
        await Assert.That(js.Calls[0].args.SequenceEqual(args)).IsTrue()
            .Because($"{id} got ({string.Join(", ", js.Calls[0].args)})");
    }
}

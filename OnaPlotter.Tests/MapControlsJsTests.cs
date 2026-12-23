using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the IMapControlsJs wrapper around the leafletInterop.js
/// imperative-map-state surface. Mirrors <see cref="MapAnchorJsTests"/>
/// in shape: representative happy paths, dispose gate, swallow /
/// propagate behaviour. Doesn't pin every no-arg method individually
/// since they share the same InvokeSafe path.
/// </summary>
public class MapControlsJsTests
{
    [Test]
    public async Task SetSignalKBaseUrlAsync_PassesUrl()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.SetSignalKBaseUrlAsync("https://sk.local:3000");

        await Assert.That(fake.Calls[0].id).IsEqualTo("setSignalKBaseUrl");
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo("https://sk.local:3000");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SetRadarClutterFilterAsync_PassesBool(bool enabled)
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.SetRadarClutterFilterAsync(enabled);

        await Assert.That(fake.Calls[0].id).IsEqualTo("setRadarClutterFilter");
        await Assert.That((bool)fake.Calls[0].args[0]!).IsEqualTo(enabled);
    }

    [Test]
    public async Task SetMapOrientationAsync_PassesMode()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.SetMapOrientationAsync("course");

        await Assert.That(fake.Calls[0].id).IsEqualTo("setMapOrientation");
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo("course");
    }

    [Test]
    public async Task SetFollowAsync_PassesBool()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.SetFollowAsync(true);

        await Assert.That(fake.Calls[0].id).IsEqualTo("setFollow");
        await Assert.That((bool)fake.Calls[0].args[0]!).IsTrue();
    }

    [Test]
    public async Task ClearLaylinesAsync_NoArgs()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.ClearLaylinesAsync();

        await Assert.That(fake.Calls[0].id).IsEqualTo("clearLaylines");
    }

    [Test]
    public async Task SetNightModeAsync_PassesBoolAndTrackPalette()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.SetNightModeAsync(true);
        await sut.SetNightModeAsync(false);

        await Assert.That(fake.Calls[0].id).IsEqualTo("setNightMode");
        await Assert.That((bool)fake.Calls[0].args[0]!).IsTrue();
        await Assert.That(fake.Calls[0].args[1]).IsSameReferenceAs(SpeedColor.NightBucketPalette);
        await Assert.That((bool)fake.Calls[1].args[0]!).IsFalse();
        await Assert.That(fake.Calls[1].args[1]).IsSameReferenceAs(SpeedColor.BucketPalette);
    }

    [Test]
    public async Task PanToAsync_PassesLatLon()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.PanToAsync(54.5, 11.2);

        await Assert.That(fake.Calls[0].id).IsEqualTo("panTo");
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo(54.5);
        await Assert.That(fake.Calls[0].args[1]).IsEqualTo(11.2);
    }

    [Test]
    public async Task ShowFirstFixAsync_PassesThePositionAndTheZoom()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.ShowFirstFixAsync(54.5, 11.2, 14);

        await Assert.That(fake.Calls[0].id).IsEqualTo("showFirstFix");
        await Assert.That(fake.Calls[0].args).IsEquivalentTo(new object?[] { 54.5, 11.2, 14.0 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ZoomToTrackAsync_PassesTheInsets()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.ZoomToTrackAsync(new FitInsets(1, 2, 3, 4));

        await Assert.That(fake.Calls[0].id).IsEqualTo("zoomToTrack");
        await Assert.That(fake.Calls[0].args).IsEquivalentTo(new object?[] { 1.0, 2.0, 3.0, 4.0 });
    }

    [Test]
    public async Task FitBoundsAsync_PassesTheBoxThenTheInsets()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.FitBoundsAsync(54.0, 11.0, 55.0, 12.0, new FitInsets(1, 2, 3, 4));

        await Assert.That(fake.Calls[0].id).IsEqualTo("fitBounds");
        await Assert.That(fake.Calls[0].args).IsEquivalentTo(new object?[] { 54.0, 11.0, 55.0, 12.0, 1.0, 2.0, 3.0, 4.0 });
    }

    [Test]
    public async Task EnableKeyboardShortcutsAsync_PassesDotNetRef()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());
        // Concrete reference type just to exercise the generic; the
        // test class itself stands in for "any C# class".
        using var dotNetRef = DotNetObjectReference.Create(this);

        string[] keys = ["f", "escape"];

        await sut.EnableKeyboardShortcutsAsync(dotNetRef, keys);

        await Assert.That(fake.Calls[0].id).IsEqualTo("enableKeyboardShortcuts");
        await Assert.That(fake.Calls[0].args[0]).IsSameReferenceAs(dotNetRef);
        await Assert.That(fake.Calls[0].args[1]).IsSameReferenceAs(keys);
    }

    [Test]
    public async Task ApplyFrameAsync_PassesFrame()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());
        var frame = new { pos = new { lat = 54.5, lon = 11.2 } };

        await sut.ApplyFrameAsync(frame);

        await Assert.That(fake.Calls[0].id).IsEqualTo("applyFrame");
        await Assert.That(fake.Calls[0].args[0]).IsSameReferenceAs(frame);
    }

    [Test]
    public async Task MarkDisposed_SubsequentCallsAreNoOps()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        sut.MarkDisposed();
        await sut.SetFollowAsync(true);
        await sut.SetNightModeAsync(true);
        await sut.PanToAsync(0, 0);
        await sut.ZoomToTrackAsync(default);

        await Assert.That(fake.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task JsDisconnectedException_IsSwallowed()
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.SetFollowAsync(true);
        await Assert.That(fake.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ObjectDisposedException_IsSwallowed()
    {
        var fake = new RecordingJsRef { ThrowDisposedNext = true };
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.SetNightModeAsync(true);
        await Assert.That(fake.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task JsException_Is_Swallowed_Not_Propagated()
    {
        // A JS-side regression should NOT bubble out of the wrapper.
        // The wrapper is called from OnAfterRenderAsync +
        // HandleSettingsChanged + per-tick frame dispatch; a propagated
        // exception trips Blazor's renderer error UI which empties the
        // chart for the rest of the session. Scenario: helm enables the
        // radar HUD while a stale radar-overlay record points at a
        // disposed Leaflet map; surfacing that JS crash through here
        // would cascade past every subsequent _controlsJs call and
        // blank the chart.
        var fake = new RecordingJsRef { ThrowJsExceptionNext = true };
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        // Must complete without throwing; the diagnostic is logged as a
        // handled error for the SK server log.
        await sut.PanToAsync(0, 0);
        await Assert.That(fake.Calls.Count).IsEqualTo(1);
    }

    // The display-settings pushes, by JS name, as their one caller
    // (MapDisplaySettingsController) makes them.
    private static Task DisplaySettingsPush(MapControlsJs js, string id) => id switch
    {
        "setCogVectorMinutes" => js.SetCogVectorMinutesAsync(5, 5),
        "setRadarRangeRings" => js.SetRadarRangeRingsAsync(true, 3),
        "setDistanceRings" => js.SetDistanceRingsAsync(true, 0.5, 3),
        "setRadarUseWireBearing" => js.SetRadarUseWireBearingAsync(true),
        "setRadarClutterFilter" => js.SetRadarClutterFilterAsync(true),
        "setRadarBearingCorrection" => js.SetRadarBearingCorrectionAsync(2),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, null),
    };

    [Test]
    [Arguments("setCogVectorMinutes")]
    [Arguments("setRadarRangeRings")]
    [Arguments("setDistanceRings")]
    [Arguments("setRadarUseWireBearing")]
    [Arguments("setRadarClutterFilter")]
    [Arguments("setRadarBearingCorrection")]
    public async Task DisplaySettingsPush_JsException_Propagates(string id)
    {
        // The caller must learn the push failed so it sends the value
        // again; it logs the failure itself.
        var fake = new RecordingJsRef { ThrowJsExceptionNext = true };
        var logger = new RecordingLogger<MapControlsJs>();
        var sut = new MapControlsJs(fake, logger);

        await Assert.That(async () => await DisplaySettingsPush(sut, id)).Throws<JSException>();
        await Assert.That(fake.Calls[0].id).IsEqualTo(id);
        await Assert.That(logger.Entries).IsEmpty();
    }

    [Test]
    [Arguments("setCogVectorMinutes")]
    [Arguments("setRadarRangeRings")]
    [Arguments("setDistanceRings")]
    [Arguments("setRadarUseWireBearing")]
    [Arguments("setRadarClutterFilter")]
    [Arguments("setRadarBearingCorrection")]
    public async Task DisplaySettingsPush_Disconnect_IsSwallowed(string id)
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await DisplaySettingsPush(sut, id);

        await Assert.That(fake.Calls.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("setCogVectorMinutes")]
    [Arguments("setRadarRangeRings")]
    [Arguments("setDistanceRings")]
    [Arguments("setRadarUseWireBearing")]
    [Arguments("setRadarClutterFilter")]
    [Arguments("setRadarBearingCorrection")]
    public async Task DisplaySettingsPush_AfterMarkDisposed_IsANoOp(string id)
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());
        sut.MarkDisposed();

        await DisplaySettingsPush(sut, id);

        await Assert.That(fake.Calls).IsEmpty();
    }

    [Test]
    public async Task GetMapCenterAsync_ReturnsJsPayloadAsIs()
    {
        var fake = new RecordingJsRef();
        fake.Returns["getMapCenter"] = new double[] { 54.5, 11.2 };
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        var result = await sut.GetMapCenterAsync();

        await Assert.That(fake.Calls[0].id).IsEqualTo("getMapCenter");
        await Assert.That(result).IsNotNull();
        await Assert.That(result![0]).IsEqualTo(54.5);
        await Assert.That(result[1]).IsEqualTo(11.2);
    }

    [Test]
    public async Task GetMapCenterAsync_AfterDisposed_ReturnsNullWithoutCall()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());
        sut.MarkDisposed();

        var result = await sut.GetMapCenterAsync();

        await Assert.That(result).IsNull();
        await Assert.That(fake.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task GetMapCenterAsync_OnDisconnected_ReturnsNull()
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        var result = await sut.GetMapCenterAsync();

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task JsException_IsLoggedOncePerFunction()
    {
        // applyFrame runs every map frame: a persistent JS failure in it
        // is logged (and relayed to the SK server log) once, not every
        // tick. A different function failing is still logged.
        var fake = new RecordingJsRef();
        var logger = new RecordingLogger<MapControlsJs>();
        var sut = new MapControlsJs(fake, logger);

        for (int i = 0; i < 5; i++)
        {
            fake.ThrowJsExceptionNext = true;
            await sut.ApplyFrameAsync(new { });
        }
        fake.ThrowJsExceptionNext = true;
        await sut.PanToAsync(0, 0);

        await Assert.That(fake.Calls.Count).IsEqualTo(6);
        await Assert.That(logger.Entries.Count).IsEqualTo(2);
        await Assert.That(logger.Entries.All(e => e.Level == LogLevel.Error)).IsTrue();
        await Assert.That(logger.Entries[0].Message).Contains("'applyFrame'");
        await Assert.That(logger.Entries[1].Message).Contains("'panTo'");
    }

    [Test]
    public async Task JsException_AfterTheFunctionRecovered_IsLoggedAgain()
    {
        // applyFrame fails, recovers on the next frame, then fails again:
        // the second fault is a new streak and is logged.
        var fake = new RecordingJsRef();
        var logger = new RecordingLogger<MapControlsJs>();
        var sut = new MapControlsJs(fake, logger);

        fake.ThrowJsExceptionNext = true;
        await sut.ApplyFrameAsync(new { });
        fake.ThrowJsExceptionNext = true;
        await sut.ApplyFrameAsync(new { });
        await sut.ApplyFrameAsync(new { });
        fake.ThrowJsExceptionNext = true;
        await sut.ApplyFrameAsync(new { });

        await Assert.That(logger.Entries.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(true, "zoomIn")]
    [Arguments(false, "zoomOut")]
    public async Task ZoomByStepAsync_LeavesTheStepToTheMap(bool zoomIn, string expected)
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.ZoomByStepAsync(zoomIn);

        await Assert.That(fake.Calls[0].id).IsEqualTo(expected);
        await Assert.That(fake.Calls[0].args).IsEmpty();
    }

    [Test]
    [Arguments(true, "zoomIn")]
    [Arguments(false, "zoomOut")]
    public async Task ZoomByLevelsAsync_PassesTheLevels(bool zoomIn, string expected)
    {
        // Topbar +/-: a whole level per tap.
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.ZoomByLevelsAsync(zoomIn, 1);

        await Assert.That(fake.Calls[0].id).IsEqualTo(expected);
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo(1.0);
    }

    [Test]
    public async Task SearchPinAndPalette_UseTheirExports()
    {
        var fake = new RecordingJsRef();
        var sut = new MapControlsJs(fake, new RecordingLogger<MapControlsJs>());

        await sut.FlyToSearchResultAsync(59.3, 18.1, null);
        await sut.ClearSearchPinAsync();
        await sut.RefreshPaletteAsync();

        await Assert.That(string.Join(",", fake.Calls.Select(c => c.id)))
            .IsEqualTo("flyToSearchResult,clearSearchPin,refreshPalette");
        await Assert.That(fake.Calls[0].args.Length).IsEqualTo(3);
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo(59.3);
        await Assert.That(fake.Calls[0].args[1]).IsEqualTo(18.1);
        await Assert.That(fake.Calls[0].args[2]).IsNull();
    }

    [Test]
    public async Task TopbarCall_JsFailure_IsLoggedNotThrown()
    {
        // The topbar buttons call these straight from @onclick; a JS
        // failure must not reach Blazor's error UI.
        var fake = new RecordingJsRef { ThrowJsExceptionNext = true };
        var logger = new RecordingLogger<MapControlsJs>();
        var sut = new MapControlsJs(fake, logger);

        await sut.FlyToSearchResultAsync(59.3, 18.1, null);

        await Assert.That(logger.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }
}

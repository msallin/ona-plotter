using System.Reflection;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the write-through of the map's global state into
/// <see cref="MapControlState"/> by the engine-neutral recorders
/// (<see cref="StateRecordingControls"/>, <see cref="StateRecordingAis"/>):
/// every state setter assigns its value (the last one wins), even when the JS
/// call is lost or the wrapper is already disposed, calls that do not set
/// state leave it alone, and a set allocates nothing of its own.
/// </summary>
public class MapControlStateTests
{
    private static (StateRecordingControls Controls, StateRecordingAis Ais, MapControlState State, RecordingJsRef Js) Make()
    {
        var js = new RecordingJsRef();
        var state = new MapControlState();
        return (new StateRecordingControls(new MapControlsJs(js, new RecordingLogger<MapControlStateTests>()), state),
            new StateRecordingAis(new MapAisJs(js), state), state, js);
    }

    private static readonly PropertyInfo[] Members = typeof(MapControlState).GetProperties();

    /// <summary>The members still unset (null), by name.</summary>
    private static string[] Unset(MapControlState state) =>
        Members.Where(p => p.GetValue(state) is null).Select(p => p.Name).ToArray();

    [Test]
    public async Task Starts_Empty()
    {
        await Assert.That(Unset(new MapControlState())).IsEquivalentTo(Members.Select(p => p.Name));
    }

    [Test]
    public async Task Every_State_Setter_Is_Recorded()
    {
        // The Map page's boot sequence, as it pushes the persisted
        // settings into a fresh map.
        var (controls, ais, state, _) = Make();

        await controls.SetSignalKBaseUrlAsync("https://boat.local");
        await controls.SetMapOrientationAsync("course");
        await controls.SetFollowAsync(true);
        await controls.SetShipLinesVisibleAsync(false);
        await controls.SetRadarRangeRingsAsync(true, 4);
        await controls.SetDistanceRingsAsync(true, 0.5, 3);
        await controls.SetRadarUseWireBearingAsync(true);
        await controls.SetRadarClutterFilterAsync(true);
        await controls.SetRadarBearingCorrectionAsync(-2.5);
        await controls.SetNightModeAsync(true);
        await controls.SetBigTypeAsync(true);
        await controls.SetCogVectorMinutesAsync(10, 6);
        await ais.SetOwnMmsiAsync("211000000");
        await ais.SetOwnCallsignAsync("DA1234");
        await ais.SetAisLabelsVisibleAsync(false);
        await ais.SetHarborModeAsync(true);

        await Assert.That(Unset(state)).IsEmpty();
        await Assert.That(state.SignalKBaseUrl).IsEqualTo("https://boat.local");
        await Assert.That(state.Orientation).IsEqualTo("course");
        await Assert.That(state.Follow).IsTrue();
        await Assert.That(state.ShipLinesVisible).IsFalse();
        await Assert.That(state.RadarRangeRings).IsEqualTo(new RadarRangeRingsState(true, 4));
        await Assert.That(state.DistanceRings).IsEqualTo(new DistanceRingsState(true, 0.5, 3));
        await Assert.That(state.RadarUseWireBearing).IsTrue();
        await Assert.That(state.RadarClutterFilter).IsTrue();
        await Assert.That(state.RadarBearingCorrectionDeg).IsEqualTo(-2.5);
        await Assert.That(state.NightMode).IsTrue();
        await Assert.That(state.BigType).IsTrue();
        await Assert.That(state.CogVectorMinutes).IsEqualTo(new CogVectorState(10, 6));
        await Assert.That(state.OwnMmsi).IsEqualTo("211000000");
        await Assert.That(state.OwnCallsign).IsEqualTo("DA1234");
        await Assert.That(state.AisLabelsVisible).IsFalse();
        await Assert.That(state.HarborMode).IsTrue();
    }

    [Test]
    public async Task Last_Value_Wins()
    {
        var (controls, _, state, _) = Make();

        await controls.SetNightModeAsync(true);
        await controls.SetNightModeAsync(false);
        await controls.SetMapOrientationAsync("head");
        await controls.SetMapOrientationAsync("north");

        await Assert.That(state.NightMode).IsFalse();
        await Assert.That(state.Orientation).IsEqualTo("north");
    }

    [Test]
    public async Task Recorded_Even_When_The_JS_Call_Is_Lost_Or_The_Wrapper_Disposed()
    {
        var js = new RecordingJsRef();
        var state = new MapControlState();
        var innerControls = new MapControlsJs(js, new RecordingLogger<MapControlStateTests>());
        var innerAis = new MapAisJs(js);
        var controls = new StateRecordingControls(innerControls, state);
        var ais = new StateRecordingAis(innerAis, state);

        js.ThrowDisconnectedNext = true;
        await controls.SetFollowAsync(true);
        innerControls.MarkDisposed();
        innerAis.MarkDisposed();
        await controls.SetNightModeAsync(true);
        await ais.SetHarborModeAsync(true);

        await Assert.That(state.Follow).IsTrue();
        await Assert.That(state.NightMode).IsTrue();
        await Assert.That(state.HarborMode).IsTrue();
    }

    [Test]
    public async Task Calls_That_Set_No_State_Leave_It_Alone()
    {
        var (controls, ais, state, _) = Make();

        await controls.PanToAsync(60, 25);
        await controls.ApplyFrameAsync(new object());
        await controls.ZoomByStepAsync(true);
        await controls.RefreshPaletteAsync();
        await ais.SetAtonsVisibleAsync(true);
        await ais.FocusVesselAsync("urn:mrn:imo:mmsi:211000001");

        await Assert.That(Unset(state)).IsEquivalentTo(Members.Select(p => p.Name));
    }

    [Test]
    public async Task Surfaces_Expose_Only_A_Read_Only_View()
    {
        // Every holder of the surfaces reads the state; only the
        // recording wrappers write it.
        var exposed = typeof(MapSurfaces).GetProperty(nameof(MapSurfaces.ControlState))!.PropertyType;
        await Assert.That(exposed).IsEqualTo(typeof(IMapControlStateView));
        await Assert.That(typeof(IMapControlStateView).GetProperties().Any(p => p.CanWrite)).IsFalse();
    }

    [Test]
    public async Task The_View_Lists_Every_Member_Of_The_State()
    {
        var view = typeof(IMapControlStateView).GetProperties().Select(p => p.Name).Order();
        await Assert.That(view).IsEquivalentTo(Members.Select(p => p.Name).Order(),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Recording_A_Set_Allocates_Nothing()
    {
        // The rings and COG vector members are nullable structs: a set is a
        // plain field write, with no closure, copy or boxed value.
        var state = new MapControlState();
        state.DistanceRings = new DistanceRingsState(true, 0.5, 3);

        long allocated = Allocations.MinOf(() =>
        {
            for (int i = 0; i < 1000; i++)
            {
                state.NightMode = (i & 1) == 0;
                state.DistanceRings = new DistanceRingsState(true, 0.5, i);
                state.CogVectorMinutes = new CogVectorState(i, 6);
                state.RadarRangeRings = new RadarRangeRingsState(true, i);
                state.RadarBearingCorrectionDeg = i;
            }
        });

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(state.DistanceRings!.Value.Count).IsEqualTo(999);
    }
}

using System.Reflection;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the write-through of the map's global state into
/// <see cref="MapControlState"/> by the recorders around the chart's surfaces
/// (<see cref="StateRecordingControls"/>, <see cref="StateRecordingAis"/>):
/// every state setter assigns its value (the last one wins), even before the
/// chart started or after it is gone, and calls that do not set state leave
/// it alone.
/// </summary>
public class MapControlStateTests
{
    private static (StateRecordingControls Controls, StateRecordingAis Ais, MapControlState State, GlMapEngineSession Engine) Make()
    {
        var engine = new GlMapEngineSession(new FakeGlBridge(), new RecordingLogger<MapControlStateTests>(),
            new SwitchableRadarOverlayHost(), _ => { });
        var state = new MapControlState();
        return (new StateRecordingControls(engine.Controls, state),
            new StateRecordingAis(engine.Ais, state), state, engine);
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
        var (controls, ais, state, _) = Make();

        await controls.SetSignalKBaseUrlAsync("https://boat.local");
        await controls.SetMapOrientationAsync("course");
        await controls.SetFollowAsync(true);
        await controls.SetShipLinesVisibleAsync(false);
        await controls.SetNightModeAsync(true);
        await ais.SetOwnMmsiAsync("211000000");
        await ais.SetOwnCallsignAsync("DA1234");
        await ais.SetHarborModeAsync(true);

        await Assert.That(Unset(state)).IsEmpty();
        await Assert.That(state.SignalKBaseUrl).IsEqualTo("https://boat.local");
        await Assert.That(state.Orientation).IsEqualTo("course");
        await Assert.That(state.Follow).IsTrue();
        await Assert.That(state.ShipLinesVisible).IsFalse();
        await Assert.That(state.NightMode).IsTrue();
        await Assert.That(state.OwnMmsi).IsEqualTo("211000000");
        await Assert.That(state.OwnCallsign).IsEqualTo("DA1234");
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
    public async Task Recorded_Even_When_The_Chart_Has_Not_Started_Or_Is_Gone()
    {
        var (controls, ais, state, engine) = Make();

        await controls.SetFollowAsync(true);
        engine.MarkDisposed();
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
        await controls.ApplyFrameAsync(new MapFrameBuilder().Build(new NavigationData()));
        await controls.ZoomByStepAsync(true);
        await controls.RefreshPaletteAsync();
        await controls.SetBigTypeAsync(true);
        await ais.SetAtonsVisibleAsync(true);
        await ais.FocusVesselAsync("urn:mrn:imo:mmsi:211000001");

        await Assert.That(Unset(state)).IsEquivalentTo(Members.Select(p => p.Name));
    }
}

using System.Reflection;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="MapControlStateReplay"/>, step one of the Map page's
/// engine reset: every member the page set is replayed through the call
/// that set it, in the boot order, a member never set is skipped, and a
/// replay through the recording wrappers leaves the state as it was, so a
/// second replay issues the same calls.
/// </summary>
public class MapControlStateReplayTests
{
    private static (StateRecordingControls Controls, StateRecordingAis Ais, MapControlState State, RecordingJsRef Js) Make()
    {
        var (controls, ais, state, js, _) = MakeCounted();
        return (controls, ais, state, js);
    }

    // The same wrappers with every engine call counted where it enters the
    // engine's surface: a member the Leaflet chart takes from CSS (big
    // type) reaches the engine but sends no JS.
    private static (StateRecordingControls Controls, StateRecordingAis Ais, MapControlState State, RecordingJsRef Js,
        List<string> EngineCalls) MakeCounted()
    {
        var js = new RecordingJsRef();
        var state = new MapControlState();
        var calls = new List<string>();
        var controls = Counting<IMapControlsJs>.Wrap(new MapControlsJs(js, new RecordingLogger<MapControlStateReplayTests>()), calls);
        var ais = Counting<IMapAisJs>.Wrap(new MapAisJs(js), calls);
        return (new StateRecordingControls(controls, state), new StateRecordingAis(ais, state), state, js, calls);
    }

    /// <summary>Forwards every call to the engine's surface and names it.</summary>
    public class Counting<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private List<string> _calls = null!;

        public static T Wrap(T inner, List<string> calls)
        {
            var proxy = Create<T, Counting<T>>();
            var counting = (Counting<T>)(object)proxy;
            counting._inner = inner;
            counting._calls = calls;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _calls.Add(targetMethod!.Name);
            return targetMethod.Invoke(_inner, args);
        }
    }

    private static readonly PropertyInfo[] Members = typeof(MapControlState).GetProperties();

    /// <summary>A non-null value of the member's type. A new member type
    /// fails here until it gets a sample, so the reflection tests below
    /// cover it.</summary>
    private static object SampleFor(Type type) => type switch
    {
        _ when type == typeof(bool?) => true,
        _ when type == typeof(string) => "sample",
        _ when type == typeof(double?) => 1.25,
        _ when type == typeof(DistanceRingsState?) => new DistanceRingsState(true, 0.5, 3),
        _ when type == typeof(CogVectorState?) => new CogVectorState(10, 6),
        _ when type == typeof(RadarRangeRingsState?) => new RadarRangeRingsState(true, 4),
        _ => throw new InvalidOperationException($"No sample for {type}: add one."),
    };

    /// <summary>The state the Map page's boot sequence leaves behind.</summary>
    private static void SetAll(MapControlState state)
    {
        state.SignalKBaseUrl = "https://boat.local";
        state.Orientation = "course";
        state.Follow = true;
        state.ShipLinesVisible = false;
        state.RadarRangeRings = new RadarRangeRingsState(true, 4);
        state.DistanceRings = new DistanceRingsState(true, 0.5, 3);
        state.RadarUseWireBearing = true;
        state.RadarClutterFilter = false;
        state.RadarBearingCorrectionDeg = -2.5;
        state.NightMode = true;
        state.BigType = true;
        state.CogVectorMinutes = new CogVectorState(10, 6);
        state.OwnMmsi = "211000000";
        state.OwnCallsign = "DA1234";
        state.AisLabelsVisible = false;
        state.HarborMode = true;
    }

    [Test]
    public async Task An_Empty_State_Replays_Nothing()
    {
        var (controls, ais, state, js) = Make();

        await MapControlStateReplay.ReplayAsync(state, controls, ais);

        await Assert.That(js.Calls).IsEmpty();
    }

    [Test]
    public async Task A_Full_State_Replays_Every_Member_In_Boot_Order_With_Its_Values()
    {
        // A GL context came back after the helm had set up the chart:
        // course-up, following, night mode, harbor mode, labels off.
        var (controls, ais, state, js) = Make();
        SetAll(state);

        await MapControlStateReplay.ReplayAsync(state, controls, ais);

        await Assert.That(js.Calls.Select(c => c.id)).IsEquivalentTo(new[]
        {
            "setSignalKBaseUrl", "setFollow", "setNightMode", "setMapOrientation", "setCogVectorMinutes",
            "setShipLinesVisible", "setRadarRangeRings", "setDistanceRings", "setRadarUseWireBearing",
            "setRadarClutterFilter", "setRadarBearingCorrection",
            "setAisLabelsVisible", "setOwnMmsi", "setOwnCallsign", "setHarborMode",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        object?[] Args(string id) => js.Calls.Single(c => c.id == id).args;
        await Assert.That(Args("setSignalKBaseUrl")).IsEquivalentTo(new object?[] { "https://boat.local" });
        await Assert.That(Args("setMapOrientation")).IsEquivalentTo(new object?[] { "course" });
        await Assert.That(Args("setFollow")).IsEquivalentTo(new object?[] { true });
        await Assert.That(Args("setShipLinesVisible")).IsEquivalentTo(new object?[] { false });
        await Assert.That(Args("setRadarRangeRings")).IsEquivalentTo(new object?[] { true, 4 });
        await Assert.That(Args("setDistanceRings")).IsEquivalentTo(new object?[] { true, 0.5, 3 });
        await Assert.That(Args("setRadarUseWireBearing")).IsEquivalentTo(new object?[] { true });
        await Assert.That(Args("setRadarClutterFilter")).IsEquivalentTo(new object?[] { false });
        await Assert.That(Args("setRadarBearingCorrection")).IsEquivalentTo(new object?[] { -2.5 });
        await Assert.That((bool)Args("setNightMode")[0]!).IsTrue();
        await Assert.That(Args("setCogVectorMinutes")).IsEquivalentTo(new object?[] { 10.0, 6.0 });
        await Assert.That(Args("setOwnMmsi")).IsEquivalentTo(new object?[] { "211000000" });
        await Assert.That(Args("setOwnCallsign")).IsEquivalentTo(new object?[] { "DA1234" });
        await Assert.That(Args("setAisLabelsVisible")).IsEquivalentTo(new object?[] { false });
        await Assert.That(Args("setHarborMode")).IsEquivalentTo(new object?[] { true });
    }

    [Test]
    public async Task Every_Member_Is_Replayed_On_Its_Own_And_Only_Once()
    {
        // A member added to the state without a replay line would leave a
        // restored engine on its default for it: this walks every member.
        foreach (var member in Members)
        {
            var (controls, ais, state, js, engine) = MakeCounted();
            member.SetValue(state, SampleFor(member.PropertyType));

            await MapControlStateReplay.ReplayAsync(state, controls, ais);

            await Assert.That(engine.Count).IsEqualTo(1).Because(member.Name);
            // Leaflet sends one JS call for each, but big type, which its
            // labels take from the container's CSS class.
            await Assert.That(js.Calls.Count).IsEqualTo(member.Name == nameof(MapControlState.BigType) ? 0 : 1).Because(member.Name);
        }
    }

    [Test]
    public async Task Unset_Members_Are_Skipped()
    {
        // Only what the page asked for: an engine keeps its own default
        // for a flag the page never pushed.
        var (controls, ais, state, js) = Make();
        state.NightMode = false;
        state.HarborMode = false;

        await MapControlStateReplay.ReplayAsync(state, controls, ais);

        await Assert.That(js.Calls.Select(c => c.id)).IsEquivalentTo(new[] { "setNightMode", "setHarborMode" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Replaying_Leaves_The_State_Unchanged_And_Repeats_Identically()
    {
        var (controls, ais, state, js) = Make();
        SetAll(state);
        var before = Members.Select(p => p.GetValue(state)).ToArray();

        await MapControlStateReplay.ReplayAsync(state, controls, ais);
        var first = js.Calls.ToArray();
        js.Calls.Clear();
        await MapControlStateReplay.ReplayAsync(state, controls, ais);

        await Assert.That(Members.Select(p => p.GetValue(state))).IsEquivalentTo(before,
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(js.Calls.Select(c => c.id)).IsEquivalentTo(first.Select(c => c.id),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Lost_Call_Does_Not_Stop_The_Rest()
    {
        // A page tearing down mid-replay: the wrappers swallow the
        // disconnect, so the remaining members still go out.
        var (controls, ais, state, js, engine) = MakeCounted();
        SetAll(state);
        js.ThrowDisconnectedNext = true;

        await MapControlStateReplay.ReplayAsync(state, controls, ais);

        await Assert.That(engine.Count).IsEqualTo(Members.Length);
        await Assert.That(js.Calls.Count).IsEqualTo(Members.Length - 1);
    }

    [Test]
    public async Task Null_Arguments_Throw()
    {
        var (controls, ais, state, _) = Make();

        await Assert.That(() => MapControlStateReplay.ReplayAsync(null!, controls, ais)).Throws<ArgumentNullException>();
        await Assert.That(() => MapControlStateReplay.ReplayAsync(state, null!, ais)).Throws<ArgumentNullException>();
        await Assert.That(() => MapControlStateReplay.ReplayAsync(state, controls, null!)).Throws<ArgumentNullException>();
    }
}

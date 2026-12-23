using System.Reflection;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="MapControlStateReplay"/>, a step of the Map page's
/// engine reset: every member the page set is replayed through the call
/// that set it, in order, a member never set is skipped, and a
/// replay through the recording wrappers leaves the state as it was, so a
/// second replay issues the same calls.
/// </summary>
public class MapControlStateReplayTests
{
    private static (StateRecordingControls Controls, StateRecordingAis Ais, MapControlState State, RecordingJsRef Js) Make()
    {
        var js = new RecordingJsRef();
        var state = new MapControlState();
        return (new StateRecordingControls(new MapControlsJs(js, new RecordingLogger<MapControlStateReplayTests>()), state),
            new StateRecordingAis(new MapAisJs(js), state), state, js);
    }

    private static readonly PropertyInfo[] Members = typeof(MapControlState).GetProperties();

    /// <summary>A non-null value of the member's type. A new member type
    /// fails here until it gets a sample, so the reflection tests below
    /// cover it.</summary>
    private static object SampleFor(Type type) => type switch
    {
        _ when type == typeof(bool?) => true,
        _ when type == typeof(string) => "sample",
        _ => throw new InvalidOperationException($"No sample for {type}: add one."),
    };

    /// <summary>Every member set.</summary>
    private static void SetAll(MapControlState state)
    {
        state.SignalKBaseUrl = "https://boat.local";
        state.Orientation = "course";
        state.Follow = true;
        state.ShipLinesVisible = false;
        state.NightMode = true;
        state.OwnMmsi = "211000000";
        state.OwnCallsign = "DA1234";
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
    public async Task A_Full_State_Replays_Every_Member_In_Order_With_Its_Values()
    {
        // A GL context came back after the helm had set up the chart:
        // course-up, following, night mode, harbor mode.
        var (controls, ais, state, js) = Make();
        SetAll(state);

        await MapControlStateReplay.ReplayAsync(state, controls, ais);

        await Assert.That(js.Calls.Select(c => c.id)).IsEquivalentTo(new[]
        {
            "setSignalKBaseUrl", "setFollow", "setNightMode", "setMapOrientation", "setShipLinesVisible",
            "setOwnMmsi", "setOwnCallsign", "setHarborMode",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        object?[] Args(string id) => js.Calls.Single(c => c.id == id).args;
        await Assert.That(Args("setSignalKBaseUrl")).IsEquivalentTo(new object?[] { "https://boat.local" });
        await Assert.That(Args("setMapOrientation")).IsEquivalentTo(new object?[] { "course" });
        await Assert.That(Args("setFollow")).IsEquivalentTo(new object?[] { true });
        await Assert.That(Args("setShipLinesVisible")).IsEquivalentTo(new object?[] { false });
        await Assert.That((bool)Args("setNightMode")[0]!).IsTrue();
        await Assert.That(Args("setOwnMmsi")).IsEquivalentTo(new object?[] { "211000000" });
        await Assert.That(Args("setOwnCallsign")).IsEquivalentTo(new object?[] { "DA1234" });
        await Assert.That(Args("setHarborMode")).IsEquivalentTo(new object?[] { true });
    }

    [Test]
    public async Task Every_Member_Is_Replayed_On_Its_Own_And_Only_Once()
    {
        // A member added to the state without a replay line would leave a
        // restored engine on its default for it: this walks every member.
        foreach (var member in Members)
        {
            var (controls, ais, state, js) = Make();
            member.SetValue(state, SampleFor(member.PropertyType));

            await MapControlStateReplay.ReplayAsync(state, controls, ais);

            await Assert.That(js.Calls.Count).IsEqualTo(1).Because(member.Name);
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
        var (controls, ais, state, js) = Make();
        SetAll(state);
        js.ThrowDisconnectedNext = true;

        await MapControlStateReplay.ReplayAsync(state, controls, ais);

        await Assert.That(js.Calls.Count).IsEqualTo(Members.Length);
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

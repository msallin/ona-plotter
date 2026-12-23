using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins <see cref="MapEngineReset"/>, the Map page's engine reset: the
/// order the page's slices are re-pushed in after a context restore
/// (distress first, the control state before the other controllers, the
/// charts last), that a burst of restores coalesces and re-pushes the MOB
/// at once even while a long step runs, that a failing step never keeps the
/// later ones back, and that a reinit waits for an edit to end, needs the
/// link and keeps a cooldown, while a real loss never waits.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class MapEngineResetTests
{
    private sealed class Steps : IMapEngineResetSteps
    {
        public List<MapEngineResetStep> Ran { get; } = [];
        /// <summary>Holds this step open until the test completes it.</summary>
        public (MapEngineResetStep Step, TaskCompletionSource Gate)? Hold { get; set; }
        public HashSet<MapEngineResetStep> Throwing { get; } = [];
        public Action<MapEngineResetStep>? OnRun { get; set; }

        public Task RunAsync(MapEngineResetStep step)
        {
            Ran.Add(step);
            OnRun?.Invoke(step);
            if (Throwing.Contains(step)) throw new InvalidOperationException("simulated step failure");
            if (Hold is { } h && h.Step == step)
            {
                Hold = null;
                return h.Gate.Task;
            }
            return Task.CompletedTask;
        }
    }

    private sealed class Edits : IEditSessionState
    {
        public bool IsActive { get; set; }
    }

    private sealed class Harness
    {
        public Steps Steps { get; } = new();
        public Edits Edits { get; } = new();
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        public int Reinits { get; private set; }
        public bool CanReinit { get; set; } = true;
        public bool LinkUp { get; set; } = true;
        public RecordingLogger<MapEngineReset> Log { get; } = new();
        public MapEngineReset Reset { get; }

        public Harness() => Reset = new MapEngineReset(Steps, Edits, () => { Reinits++; return CanReinit; },
            () => LinkUp, Time, Log);
    }

    private static readonly MapEngineResetStep[] Expected =
    [
        MapEngineResetStep.Distress,
        MapEngineResetStep.Ais,
        MapEngineResetStep.ControlState,
        MapEngineResetStep.DisplaySettings,
        MapEngineResetStep.OwnShip,
        MapEngineResetStep.Anchor,
        MapEngineResetStep.Radar,
        MapEngineResetStep.Routes,
        MapEngineResetStep.Resources,
        MapEngineResetStep.Marks,
        MapEngineResetStep.Overlays,
        MapEngineResetStep.LocalTrail,
        MapEngineResetStep.Charts,
    ];

    // A context restore leaves the anchor watch, the radar and the local
    // trail to the layers that kept them.
    private static readonly MapEngineResetStep[] Restored = Expected
        .Where(s => s is not (MapEngineResetStep.Anchor or MapEngineResetStep.Radar or MapEngineResetStep.LocalTrail))
        .ToArray();

    private static IEnumerable<MapEngineResetStep> Until(MapEngineResetStep last) =>
        Expected.TakeWhile(s => s != last).Append(last);

    [Test]
    public async Task Order_Is_Distress_Then_Ais_ControlState_Before_The_Rest_Charts_Last()
    {
        await Assert.That(MapEngineReset.Order.ToArray()).IsEquivalentTo(Expected,
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Every step is in the order once.
        await Assert.That(MapEngineReset.Order.Length).IsEqualTo(Enum.GetValues<MapEngineResetStep>().Length);
    }

    [Test]
    public async Task A_Context_Restore_Leaves_What_The_Layers_Kept_A_New_Engine_Gets_Everything()
    {
        // A11: the GL anchor layer keeps the watch through a loss; a
        // ServerAnchorController re-push would start a new one.
        foreach (var step in Expected)
        {
            await Assert.That(MapEngineReset.RunsOn(step, MapEngineResetKind.EngineRecreated)).IsTrue();
            await Assert.That(MapEngineReset.RunsOn(step, MapEngineResetKind.ContextRestored))
                .IsEqualTo(Restored.Contains(step));
        }
        await Assert.That(Restored).DoesNotContain(MapEngineResetStep.Anchor);
        await Assert.That(Restored).DoesNotContain(MapEngineResetStep.Radar);
        await Assert.That(Restored).DoesNotContain(MapEngineResetStep.LocalTrail);
        await Assert.That(Restored[0]).IsEqualTo(MapEngineResetStep.Distress);
    }

    [Test]
    public async Task A_Re_Creation_Asked_During_A_Restore_Widens_The_Pass_And_The_Next_Restore_Is_Narrow_Again()
    {
        var h = new Harness();
        var gate = new TaskCompletionSource();
        h.Steps.Hold = (MapEngineResetStep.Ais, gate);
        var run = h.Reset.RunAsync(MapEngineResetKind.ContextRestored);
        _ = h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);

        gate.SetResult();
        await run;

        var expected = Until(MapEngineResetStep.Ais).Append(MapEngineResetStep.Distress).Concat(Expected).ToArray();
        await Assert.That(h.Steps.Ran).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        h.Steps.Ran.Clear();
        await h.Reset.RunAsync(MapEngineResetKind.ContextRestored);
        await Assert.That(h.Steps.Ran).IsEquivalentTo(Restored, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Restore_Runs_Every_Step_In_Order()
    {
        var h = new Harness();
        h.Reset.OnContextLost();
        await Assert.That(h.Reset.ContextLost).IsTrue();
        await Assert.That(h.Steps.Ran).IsEmpty();

        await h.Reset.OnContextRestoredAsync();

        await Assert.That(h.Reset.ContextLost).IsFalse();
        await Assert.That(h.Steps.Ran).IsEquivalentTo(Restored, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Restore_Hides_The_Fallback_Before_Its_First_Await_And_Pushes_After_A_Yield()
    {
        // The page renders the chart back in the restore callback, before
        // any push; the re-push runs outside that callback.
        var h = new Harness();
        h.Reset.OnContextLost();

        var run = h.Reset.OnContextRestoredAsync();
        bool lostAfterCall = h.Reset.ContextLost;
        int ranInCall = h.Steps.Ran.Count;
        await run;

        await Assert.That(lostAfterCall).IsFalse();
        await Assert.That(ranInCall).IsEqualTo(0);
        await Assert.That(h.Steps.Ran.Count).IsEqualTo(Restored.Length);
    }

    [Test]
    public async Task A_Failing_Step_Is_Logged_Once_And_The_Rest_Still_Run()
    {
        var h = new Harness();
        h.Steps.Throwing.Add(MapEngineResetStep.ControlState);

        await h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);
        await h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);

        await Assert.That(h.Steps.Ran.Count).IsEqualTo(2 * Expected.Length);
        await Assert.That(h.Log.Entries.Count).IsEqualTo(1);
        await Assert.That(h.Log.Entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(h.Log.Entries[0].Message).Contains("ControlState");

        // Recovered, then failing again: logged again.
        h.Steps.Throwing.Clear();
        await h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);
        h.Steps.Throwing.Add(MapEngineResetStep.ControlState);
        await h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);
        await Assert.That(h.Log.Entries.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Distress_Step_That_Fails_Does_Not_Stop_The_AIS_Picture()
    {
        var h = new Harness();
        h.Steps.Throwing.Add(MapEngineResetStep.Distress);

        await h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);

        await Assert.That(h.Steps.Ran[1]).IsEqualTo(MapEngineResetStep.Ais);
        await Assert.That(h.Steps.Ran[^1]).IsEqualTo(MapEngineResetStep.Charts);
    }

    [Test]
    public async Task A_Restore_During_A_Long_Step_Re_Pushes_The_MOB_At_Once_Then_Starts_Over()
    {
        // The charts' reset settles only once every chart loop is in line
        // (retries included): a second restore must not wait for it.
        var h = new Harness();
        var gate = new TaskCompletionSource();
        h.Steps.Hold = (MapEngineResetStep.Charts, gate);

        var first = h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);
        await Assert.That(first.IsCompleted).IsFalse();
        h.Reset.OnContextLost();
        var second = h.Reset.OnContextRestoredAsync();

        // Distress ran at once, the charts step still out.
        await WaitUntil(() => h.Steps.Ran.Count == Expected.Length + 1);
        await Assert.That(h.Steps.Ran[^1]).IsEqualTo(MapEngineResetStep.Distress);
        await Assert.That(gate.Task.IsCompleted).IsFalse();
        await Assert.That(h.Reset.IsRunning).IsTrue();

        gate.SetResult();
        await first;
        await second;

        // The first pass, the MOB at once, then the whole order again.
        var expected = Expected.Append(MapEngineResetStep.Distress).Concat(Expected).ToArray();
        await Assert.That(h.Steps.Ran).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(h.Reset.IsRunning).IsFalse();
    }

    [Test]
    public async Task A_Restore_During_A_Reset_Starts_Over_From_Distress_At_The_Next_Step()
    {
        var h = new Harness();
        var gate = new TaskCompletionSource();
        h.Steps.Hold = (MapEngineResetStep.Routes, gate);

        var first = h.Reset.OnContextRestoredAsync();
        await WaitUntil(() => h.Steps.Ran.Contains(MapEngineResetStep.Routes));
        h.Reset.OnContextLost();
        var second = h.Reset.OnContextRestoredAsync();
        await WaitUntil(() => h.Steps.Ran.Count(s => s == MapEngineResetStep.Distress) == 2);

        gate.SetResult();
        await first;
        await second;

        // Through the anchor, the MOB at once, then the whole order again.
        var expected = Restored.TakeWhile(s => s != MapEngineResetStep.Routes).Append(MapEngineResetStep.Routes)
            .Append(MapEngineResetStep.Distress).Concat(Restored).ToArray();
        await Assert.That(h.Steps.Ran).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Loss_During_A_Reset_Stops_The_Pass_Until_The_Restore()
    {
        var h = new Harness();
        var gate = new TaskCompletionSource();
        h.Steps.Hold = (MapEngineResetStep.Anchor, gate);
        var run = h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);

        h.Reset.OnContextLost();
        gate.SetResult();
        await run;

        // Nothing more is pushed to the engine that went.
        await Assert.That(h.Steps.Ran).IsEquivalentTo(Until(MapEngineResetStep.Anchor),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await h.Reset.OnContextRestoredAsync();
        await Assert.That(h.Steps.Ran.Skip(Until(MapEngineResetStep.Anchor).Count())).IsEquivalentTo(Expected,
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Ten_Restores_In_A_Burst_Each_Re_Push_The_MOB_And_End_In_One_Full_Pass()
    {
        var h = new Harness();
        var gate = new TaskCompletionSource();
        h.Steps.Hold = (MapEngineResetStep.Ais, gate);
        var run = h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);
        // Restores during a re-creation's pass: the pass still owed stays a
        // re-creation.
        for (int i = 0; i < 9; i++) _ = h.Reset.RunAsync(MapEngineResetKind.ContextRestored);

        gate.SetResult();
        await run;

        // The first pass up to its held AIS step, the MOB once per later
        // restore, then one whole pass.
        var expected = Until(MapEngineResetStep.Ais)
            .Concat(Enumerable.Repeat(MapEngineResetStep.Distress, 9)).Concat(Expected).ToArray();
        await Assert.That(h.Steps.Ran).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Reset_After_One_Completed_Synchronously_Runs_Again()
    {
        var h = new Harness();
        await h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);
        await h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);

        await Assert.That(h.Steps.Ran.Count).IsEqualTo(2 * Expected.Length);
    }

    [Test]
    public async Task Dispose_Stops_A_Running_Reset_At_The_Next_Step_And_Every_Later_One()
    {
        var h = new Harness();
        var gate = new TaskCompletionSource();
        h.Steps.Hold = (MapEngineResetStep.Ais, gate);
        var run = h.Reset.RunAsync(MapEngineResetKind.EngineRecreated);

        h.Reset.Dispose();
        gate.SetResult();
        await run;
        await h.Reset.OnContextRestoredAsync();
        h.Reset.OnContextLost();

        await Assert.That(h.Steps.Ran[^1]).IsEqualTo(MapEngineResetStep.Ais);
        await Assert.That(h.Reset.ContextLost).IsFalse();
        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Ignored);
    }

    [Test]
    public async Task Reinit_Runs_At_Once_Without_An_Edit()
    {
        var h = new Harness();

        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Started);
        await Assert.That(h.Reinits).IsEqualTo(1);
        await Assert.That(h.Reset.ReinitPending).IsFalse();
    }

    [Test]
    public async Task Reinit_During_A_Route_Edit_Waits_For_The_Edit_To_End()
    {
        var h = new Harness();
        h.Edits.IsActive = true;

        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Deferred);
        await Assert.That(h.Reinits).IsEqualTo(0);
        await Assert.That(h.Reset.ReinitPending).IsTrue();
        // Ticks while the edit is open do nothing.
        await Assert.That(h.Reset.PollDeferred()).IsNull();
        await Assert.That(h.Reinits).IsEqualTo(0);

        h.Edits.IsActive = false;
        await Assert.That(h.Reset.PollDeferred()).IsEqualTo(MapEngineReinitOutcome.Started);
        await Assert.That(h.Reinits).IsEqualTo(1);
        // Once.
        await Assert.That(h.Reset.PollDeferred()).IsNull();
        await Assert.That(h.Reinits).IsEqualTo(1);
    }

    [Test]
    public async Task A_Real_Loss_During_An_Edit_Is_Reset_At_Once_And_Drops_The_Deferred_Reinit()
    {
        var h = new Harness();
        h.Edits.IsActive = true;
        h.Reset.RequestReinit();

        h.Reset.OnContextLost();
        await h.Reset.OnContextRestoredAsync();

        await Assert.That(h.Steps.Ran).IsEquivalentTo(Restored, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(h.Reset.ReinitPending).IsFalse();
        h.Edits.IsActive = false;
        await Assert.That(h.Reset.PollDeferred()).IsNull();
        await Assert.That(h.Reinits).IsEqualTo(0);
    }

    [Test]
    public async Task Reinit_While_Lost_Is_Ignored()
    {
        var h = new Harness();
        h.Reset.OnContextLost();

        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Ignored);
        await Assert.That(h.Reinits).IsEqualTo(0);
    }

    [Test]
    public async Task Reinit_An_Engine_Cannot_Do_Is_Unavailable()
    {
        var h = new Harness { CanReinit = false };

        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Unavailable);
        await Assert.That(h.Reset.ReinitPending).IsFalse();
        // Nothing happened, so no cooldown either.
        h.CanReinit = true;
        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Started);
    }

    [Test]
    public async Task Reinit_While_Offline_Is_Refused_And_Not_Kept()
    {
        // A stall for want of a network: a rebuild brings no tiles back.
        var h = new Harness { LinkUp = false };

        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Offline);
        await Assert.That(h.Reinits).IsEqualTo(0);
        await Assert.That(h.Reset.ReinitPending).IsFalse();

        // Deferred for an edit, then the link went: the poll does nothing.
        h.LinkUp = true;
        h.Edits.IsActive = true;
        h.Reset.RequestReinit();
        h.LinkUp = false;
        h.Edits.IsActive = false;
        await Assert.That(h.Reset.PollDeferred()).IsEqualTo(MapEngineReinitOutcome.Offline);
        await Assert.That(h.Reinits).IsEqualTo(0);
        await Assert.That(h.Reset.ReinitPending).IsFalse();
    }

    [Test]
    public async Task Reinit_Keeps_A_Cooldown_Between_Two()
    {
        var h = new Harness();
        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Started);

        h.Time.Advance(MapEngineReset.ReinitCooldown - TimeSpan.FromSeconds(1));
        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.CoolingDown);
        await Assert.That(h.Reset.ReinitPending).IsFalse();
        await Assert.That(h.Reinits).IsEqualTo(1);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(h.Reset.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Started);
        await Assert.That(h.Reinits).IsEqualTo(2);
    }

    /// <summary>Waits for work the reset continues after a yield; throws
    /// after 10 s.</summary>
    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Yield();
        }
    }
}

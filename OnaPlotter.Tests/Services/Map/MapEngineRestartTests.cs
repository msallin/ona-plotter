using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Engine;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// <see cref="MapEngineRestart"/>: the lost flag from a context loss to its
/// restore, and that a reinit waits for an edit to end, needs the link and
/// keeps a cooldown.
/// </summary>
public class MapEngineRestartTests
{
    private sealed class Harness
    {
        public FakeEditSession Edits { get; } = new();
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        public int Reinits { get; private set; }
        public bool CanReinit { get; set; } = true;
        public bool LinkUp { get; set; } = true;
        public MapEngineRestart Restart { get; }

        public Harness() => Restart = new MapEngineRestart(Edits, () => { Reinits++; return CanReinit; }, () => LinkUp, Time);
    }

    [Test]
    public async Task The_Context_Is_Lost_Until_It_Is_Restored()
    {
        var h = new Harness();
        await Assert.That(h.Restart.ContextLost).IsFalse();

        h.Restart.OnContextLost();
        await Assert.That(h.Restart.ContextLost).IsTrue();

        h.Restart.OnContextRestored();
        await Assert.That(h.Restart.ContextLost).IsFalse();
    }

    [Test]
    public async Task Nothing_Happens_Once_Disposed()
    {
        var h = new Harness();
        h.Edits.IsActive = true;
        h.Restart.RequestReinit();

        h.Restart.Dispose();
        h.Restart.OnContextLost();
        h.Edits.IsActive = false;

        await Assert.That(h.Restart.ContextLost).IsFalse();
        await Assert.That(h.Restart.PollDeferred()).IsNull();
        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Ignored);
        await Assert.That(h.Reinits).IsEqualTo(0);
    }

    [Test]
    public async Task Reinit_Runs_At_Once_Without_An_Edit()
    {
        var h = new Harness();

        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Started);
        await Assert.That(h.Reinits).IsEqualTo(1);
        await Assert.That(h.Restart.ReinitPending).IsFalse();
    }

    [Test]
    public async Task Reinit_During_A_Route_Edit_Waits_For_The_Edit_To_End()
    {
        var h = new Harness();
        h.Edits.IsActive = true;

        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Deferred);
        await Assert.That(h.Reinits).IsEqualTo(0);
        await Assert.That(h.Restart.ReinitPending).IsTrue();
        // Ticks while the edit is open do nothing.
        await Assert.That(h.Restart.PollDeferred()).IsNull();
        await Assert.That(h.Reinits).IsEqualTo(0);

        h.Edits.IsActive = false;
        await Assert.That(h.Restart.PollDeferred()).IsEqualTo(MapEngineReinitOutcome.Started);
        await Assert.That(h.Reinits).IsEqualTo(1);
        // Once.
        await Assert.That(h.Restart.PollDeferred()).IsNull();
        await Assert.That(h.Reinits).IsEqualTo(1);
    }

    [Test]
    public async Task A_Real_Loss_During_An_Edit_Drops_The_Deferred_Reinit()
    {
        var h = new Harness();
        h.Edits.IsActive = true;
        h.Restart.RequestReinit();

        h.Restart.OnContextLost();
        h.Restart.OnContextRestored();

        await Assert.That(h.Restart.ReinitPending).IsFalse();
        h.Edits.IsActive = false;
        await Assert.That(h.Restart.PollDeferred()).IsNull();
        await Assert.That(h.Reinits).IsEqualTo(0);
    }

    [Test]
    public async Task Reinit_While_Lost_Is_Ignored()
    {
        var h = new Harness();
        h.Restart.OnContextLost();

        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Ignored);
        await Assert.That(h.Reinits).IsEqualTo(0);
    }

    [Test]
    public async Task Reinit_An_Engine_Cannot_Do_Is_Unavailable()
    {
        var h = new Harness { CanReinit = false };

        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Unavailable);
        await Assert.That(h.Restart.ReinitPending).IsFalse();
        // Nothing happened, so no cooldown either.
        h.CanReinit = true;
        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Started);
    }

    [Test]
    public async Task Reinit_While_Offline_Is_Refused_And_Not_Kept()
    {
        // A stall for want of a network: a rebuild brings no tiles back.
        var h = new Harness { LinkUp = false };

        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Offline);
        await Assert.That(h.Reinits).IsEqualTo(0);
        await Assert.That(h.Restart.ReinitPending).IsFalse();

        // Deferred for an edit, then the link went: the poll does nothing.
        h.LinkUp = true;
        h.Edits.IsActive = true;
        h.Restart.RequestReinit();
        h.LinkUp = false;
        h.Edits.IsActive = false;
        await Assert.That(h.Restart.PollDeferred()).IsEqualTo(MapEngineReinitOutcome.Offline);
        await Assert.That(h.Reinits).IsEqualTo(0);
        await Assert.That(h.Restart.ReinitPending).IsFalse();
    }

    [Test]
    public async Task Reinit_Keeps_A_Cooldown_Between_Two()
    {
        var h = new Harness();
        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Started);

        h.Time.Advance(MapEngineRestart.ReinitCooldown - TimeSpan.FromSeconds(1));
        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.CoolingDown);
        await Assert.That(h.Restart.ReinitPending).IsFalse();
        await Assert.That(h.Reinits).IsEqualTo(1);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(h.Restart.RequestReinit()).IsEqualTo(MapEngineReinitOutcome.Started);
        await Assert.That(h.Reinits).IsEqualTo(2);
    }
}

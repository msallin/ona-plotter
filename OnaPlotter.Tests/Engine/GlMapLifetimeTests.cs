using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// What <see cref="GlMapLifetime"/> does for both GL pages alike and
/// neither facade's tests show: the engine follows the page's visibility
/// from its start to its release. The rest of the life is pinned through
/// the facades (<see cref="GlMapEngineSessionTests"/>, the History map's).
/// </summary>
public class GlMapLifetimeTests
{
    [Test]
    public async Task The_Engine_Follows_The_Page_From_Its_Start_To_Its_Release()
    {
        var bridge = new FakeGlBridge();
        var page = new FakePageVisibility();
        var life = new GlMapLifetime(bridge, new RecordingLogger<GlMapLifetimeTests>(), "[test]", gridPhaseMs: 0, visibility: page);
        await Assert.That(page.OnHidden).IsNull();
        var host = life.Start("map", new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), 0, 20, 0, static _ => { })!;
        bridge.Settle();

        page.OnHidden!(true);
        bridge.RaisesContextEvents = false;
        host.OnContextLost(bridge.Clock);
        bridge.FireWake();
        await Assert.That(bridge.ContextRestores).IsEqualTo(0);
        page.OnHidden(false);
        bridge.FireWake();
        await Assert.That(bridge.ContextRestores).IsEqualTo(1);

        await Assert.That(page.Stopped).IsFalse();
        life.Dispose();
        await Assert.That(page.Stopped).IsTrue();
    }

    private sealed class SettleRig
    {
        public readonly FakeGlBridge Bridge = new();
        public readonly FakePageVisibility Page = new();
        public readonly FakeTimeProvider Time = new();
        public readonly GlMapLifetime Life;
        public readonly GlEngineHost Host;
        public int Settled;

        public SettleRig()
        {
            Life = new GlMapLifetime(Bridge, new RecordingLogger<GlMapLifetimeTests>(), "[test]", gridPhaseMs: 0,
                visibility: Page, time: Time);
            Life.Health.Settled += () => Settled++;
            Host = Life.Start("map", new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), 0, 20, 0, static _ => { })!;
        }
    }

    public enum Ending { Waited, Hidden, Left, Released }

    [Test]
    [Arguments(Ending.Waited)]
    [Arguments(Ending.Hidden)]
    [Arguments(Ending.Left)]
    [Arguments(Ending.Released)]
    public async Task An_Engine_That_Drew_Settles_Once(Ending ending)
    {
        var rig = new SettleRig();
        void End()
        {
            switch (ending)
            {
                case Ending.Waited: rig.Time.Advance(GlMapLifetime.SettleTime); break;
                case Ending.Hidden: rig.Page.OnHidden!(true); break;
                case Ending.Left: rig.Life.MarkDisposed(); break;
                case Ending.Released: rig.Life.Dispose(); break;
            }
        }

        rig.Bridge.Frame();
        await Assert.That(rig.Settled).IsEqualTo(0);
        End();
        await Assert.That(rig.Settled).IsEqualTo(1);
        rig.Time.Advance(GlMapLifetime.SettleTime);
        rig.Life.Dispose();
        await Assert.That(rig.Settled).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Engine_That_Failed_Or_Never_Drew_Never_Settles(bool drew)
    {
        var rig = new SettleRig();
        if (drew)
        {
            rig.Bridge.Frame();
            rig.Host.OnRendererFailed(rig.Bridge.Clock);
        }

        rig.Page.OnHidden!(true);
        rig.Time.Advance(GlMapLifetime.SettleTime);
        rig.Life.Dispose();

        await Assert.That(rig.Settled).IsEqualTo(0);
    }
}

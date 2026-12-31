using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>The signs <see cref="StalledSwapRetry"/> tells its owner of, and
/// how soon a move may ask a <see cref="StalledAddress"/> again.</summary>
public class StalledSwapRetryTests
{
    private static (GlEngineHost Host, FakeGlBridge Bridge) Make()
    {
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), TileBudget.For(false), new RecordingLogger<StalledSwapRetryTests>());
        host.Mount("map");
        bridge.Settle();
        return (host, bridge);
    }

    [Test]
    public async Task A_Settled_Move_Asks_For_The_Frame_The_Owner_Takes_It_In()
    {
        var (host, bridge) = Make();
        using var retry = new StalledSwapRetry(host) { Waiting = true };
        host.Camera.JumpTo(Projection.ToWorld(50.8, -1.3), 12, 0);
        await Assert.That(bridge.FrameRequested).IsFalse();

        host.Camera.Settle();

        await Assert.That(bridge.FrameRequested).IsTrue();
        await Assert.That(retry.Take()).IsEqualTo(RetrySign.Moved);
        await Assert.That(retry.Take()).IsEqualTo(RetrySign.None);
    }

    [Test]
    public async Task With_Nothing_Stalled_Any_More_An_Earlier_Sign_Is_Gone()
    {
        var (host, _) = Make();
        using var retry = new StalledSwapRetry(host) { Waiting = true };
        host.OnNetworkOnline(100);

        retry.Waiting = false;

        await Assert.That(retry.Take()).IsEqualTo(RetrySign.None);
    }

    [Test]
    public async Task A_Move_May_Ask_Once_The_Wait_Is_Over()
    {
        var stalled = default(StalledAddress).Stalled("osm", 1000);

        await Assert.That(stalled.MayAsk(RetrySign.Moved, stalled.NotBeforeMs - 1)).IsFalse();
        await Assert.That(stalled.MayAsk(RetrySign.Moved, stalled.NotBeforeMs)).IsTrue();
    }
}

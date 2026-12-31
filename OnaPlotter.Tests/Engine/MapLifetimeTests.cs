using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// What <see cref="MapLifetime"/> does for both GL pages alike and
/// neither facade's tests show: the engine follows the page's visibility
/// from its start to its release. The rest of the life is pinned through
/// the facades (<see cref="MapSessionTests"/>, the History map's).
/// </summary>
public class MapLifetimeTests
{
    [Test]
    public async Task The_Engine_Follows_The_Page_From_Its_Start_To_Its_Release()
    {
        var bridge = new FakeGlBridge();
        var page = new FakePageVisibility();
        var life = new MapLifetime(bridge, new RecordingLogger<MapLifetimeTests>(), "[test]", TestClock.New(), gridPhaseMs: 0, visibility: page);
        await Assert.That(page.OnHidden).IsNull();
        var host = life.Start("map", new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), 0, 20, static _ => { })!;
        // A first frame is asked for, and no label machinery without labels.
        await Assert.That(bridge.FrameRequested).IsTrue();
        await Assert.That(life.Glyphs).IsNull();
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

    private static TileBudget Budget => new(400 * TileBudget.StandardTileBytes, 1.0, 1);

    [Test]
    public async Task Leaving_Releases_The_Renderer_Although_Every_Step_Before_It_Throws()
    {
        var bridge = new FakeGlBridge { ThrowOnUnmount = true };
        var page = new FakePageVisibility { ThrowOnStop = true };
        var log = new RecordingLogger<MapLifetimeTests>();
        var life = new MapLifetime(bridge, log, "[test]", TestClock.New(), gridPhaseMs: 0, visibility: page);
        life.Start("map", Budget, 0, 20, static _ => { });
        bridge.Settle();

        life.Dispose(static _ => throw new InvalidOperationException("detach failed"));
        life.Dispose();

        await Assert.That(page.Stopped).IsTrue();
        await Assert.That(bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
        await Assert.That(log.Entries.Select(e => e.Message)).IsEquivalentTo(
        [
            "[test] the page visibility watch failed on the map", "[test] detaching failed on the map", "[test] dispose failed on the map",
        ], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Leaving_From_Inside_A_Frame_Releases_The_Renderer_Although_The_Label_Atlas_Cannot_Detach()
    {
        var bridge = new FakeGlBridge();
        var log = new RecordingLogger<MapLifetimeTests>();
        var life = new MapLifetime(bridge, log, "[test]", TestClock.New(), gridPhaseMs: 0, visibility: new FakePageVisibility());
        Exception? thrown = null;
        life.Start("map", Budget, 0, 20, host => host.AddStage(FramePhase.Layers, new ActionStage(_ =>
        {
            try { life.Dispose(); }
            catch (Exception ex) { thrown = ex; }
        })), placesLabels: true);

        // The rest of the frame runs on a renderer that is gone.
        try { bridge.Frame(); }
        catch (ObjectDisposedException) { }

        await Assert.That(thrown).IsNull();
        await Assert.That(bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
        await Assert.That(log.Entries.Single().Message).IsEqualTo("[test] the label atlas failed on the map");
    }

    [Test]
    public async Task Leaving_Before_The_Start_Survives_A_Renderer_That_Does_Not_Unmount()
    {
        var bridge = new FakeGlBridge { ThrowOnUnmount = true };
        var log = new RecordingLogger<MapLifetimeTests>();
        var life = new MapLifetime(bridge, log, "[test]", TestClock.New(), gridPhaseMs: 0, visibility: new FakePageVisibility());

        life.Dispose();

        await Assert.That(log.Entries.Single().Message).IsEqualTo("[test] dispose failed on the map");
    }

    [Test]
    public async Task A_Failed_Start_Is_Reported_Although_The_Renderer_Does_Not_Unmount()
    {
        var bridge = new FakeGlBridge { ThrowOnUnmount = true };
        var log = new RecordingLogger<MapLifetimeTests>();
        var life = new MapLifetime(bridge, log, "[test]", TestClock.New(), gridPhaseMs: 0, visibility: new FakePageVisibility());

        var host = life.Start("map", Budget, 0, 20, static _ => throw new InvalidOperationException("no layers"));

        await Assert.That(host).IsNull();
        await Assert.That(life.Health.Failure).IsEqualTo(MapEngineFailure.Stopped);
        await Assert.That(log.Entries.Select(e => e.Message)).IsEquivalentTo(
            ["[test] the map failed to start", "[test] releasing the renderer failed on the map"], CollectionOrdering.Matching);
        // The renderer was let go once: leaving does not try again.
        life.Dispose();
        await Assert.That(bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
    }
}

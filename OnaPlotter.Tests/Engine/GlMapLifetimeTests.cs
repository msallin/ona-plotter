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
}

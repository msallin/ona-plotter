using OnaPlotter.Engine;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="MapReadyHook"/>, the values the Map and History pages
/// render as <c>data-map-engine</c> / <c>data-map-ready</c> for the UI
/// tests: "0" until both the engine's first frame and the page's
/// bootstrap, "1" after, and the engine spelt as <c>?mapEngine=</c>
/// spells it.
/// </summary>
public class MapReadyHookTests
{
    [Test]
    public async Task Before_The_Map_Exists_It_Reads_Not_Ready_With_No_Engine()
    {
        using var hook = new MapReadyHook();

        await Assert.That(hook.Ready).IsEqualTo("0");
        await Assert.That(hook.Engine).IsNull();
    }

    [Test]
    [Arguments(MapEngineKind.Leaflet, "leaflet")]
    [Arguments(MapEngineKind.Gl, "gl")]
    [Arguments(MapEngineKind.MapLibre, "maplibre")]
    public async Task Attach_Names_The_Engine_And_Asks_For_A_Render(MapEngineKind kind, string engine)
    {
        using var hook = new MapReadyHook();
        int renders = 0;

        hook.Attach(kind, new MapEngineHealth(), () => renders++);

        await Assert.That(hook.Engine).IsEqualTo(engine);
        await Assert.That(hook.Ready).IsEqualTo(MapReadyHook.NotReadyValue);
        await Assert.That(renders).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Ready_Needs_The_First_Frame_And_The_Page_Bootstrap_In_Either_Order(bool frameFirst)
    {
        using var hook = new MapReadyHook();
        var health = new MapEngineHealth();
        int renders = 0;
        hook.Attach(MapEngineKind.Gl, health, () => renders++);

        if (frameFirst) health.RaiseFirstFrame(); else hook.MarkPageReady();
        await Assert.That(hook.Ready).IsEqualTo("0");
        if (frameFirst) hook.MarkPageReady(); else health.RaiseFirstFrame();
        health.RaiseFirstFrame();
        hook.MarkPageReady();

        await Assert.That(hook.Ready).IsEqualTo(MapReadyHook.ReadyValue);
        // Attach, then one per signal; repeats ask for nothing.
        await Assert.That(renders).IsEqualTo(3);
    }

    [Test]
    public async Task A_Map_That_Already_Drew_Is_Ready_With_The_Bootstrap()
    {
        using var hook = new MapReadyHook();
        var health = new MapEngineHealth();
        health.RaiseFirstFrame();

        hook.Attach(MapEngineKind.Leaflet, health, () => { });
        hook.MarkPageReady();

        await Assert.That(hook.Ready).IsEqualTo("1");
    }

    [Test]
    public async Task Dispose_Stops_Following_The_Map()
    {
        var hook = new MapReadyHook();
        var health = new MapEngineHealth();
        int renders = 0;
        hook.Attach(MapEngineKind.Gl, health, () => renders++);
        hook.MarkPageReady();

        hook.Dispose();
        hook.Dispose();
        health.RaiseFirstFrame();
        hook.MarkPageReady();

        await Assert.That(renders).IsEqualTo(2);
        await Assert.That(hook.Ready).IsEqualTo("0");
        await Assert.That(hook.Engine).IsNull();
    }

    [Test]
    public async Task Attaching_Again_Drops_The_Previous_Map()
    {
        using var hook = new MapReadyHook();
        var first = new MapEngineHealth();
        var second = new MapEngineHealth();
        int firstRenders = 0;
        int secondRenders = 0;
        hook.Attach(MapEngineKind.Gl, first, () => firstRenders++);
        hook.MarkPageReady();

        hook.Attach(MapEngineKind.Leaflet, second, () => secondRenders++);
        first.RaiseFirstFrame();

        await Assert.That(firstRenders).IsEqualTo(2);
        await Assert.That(hook.Ready).IsEqualTo("0");
        await Assert.That(hook.Engine).IsEqualTo("leaflet");
        second.RaiseFirstFrame();
        await Assert.That(secondRenders).IsEqualTo(2);
        await Assert.That(hook.Ready).IsEqualTo("1");
    }

    [Test]
    public async Task Rendered_Values_Are_Constants_So_A_Re_Render_Allocates_Nothing()
    {
        using var hook = new MapReadyHook();
        var health = new MapEngineHealth();
        hook.Attach(MapEngineKind.Gl, health, () => { });
        health.RaiseFirstFrame();
        hook.MarkPageReady();

        long bytes = Allocations.MinOf(() =>
        {
            _ = hook.Ready;
            _ = hook.Engine;
        });

        await Assert.That(bytes).IsEqualTo(0);
    }
}

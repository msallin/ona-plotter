using OnaPlotter.Engine;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="MapReadyHook"/>, the values the Map and History pages
/// render as <c>data-map-ready</c> for the UI tests ("0" until both the
/// engine's first frame and the page's bootstrap, "1" after), and the
/// failure they tell the helm about.
/// </summary>
public class MapReadyHookTests
{
    [Test]
    public async Task Before_The_Map_Exists_It_Reads_Not_Ready()
    {
        using var hook = new MapReadyHook();

        await Assert.That(hook.Ready).IsEqualTo("0");
    }

    [Test]
    public async Task A_Failure_And_A_Recovery_Each_Ask_For_A_Render()
    {
        using var hook = new MapReadyHook();
        var health = new MapEngineHealth();
        var seen = new List<MapEngineFailure?>();
        hook.Attach(health, () => seen.Add(hook.Failure));

        health.RaiseFirstFrame();
        health.RaiseFailed(MapEngineFailure.NoWebGl2);
        // The first reason stands until the engine recovers.
        health.RaiseFailed(MapEngineFailure.Stopped);
        health.RaiseRecovered();

        await Assert.That(seen).IsEquivalentTo(new MapEngineFailure?[] { null, null, MapEngineFailure.NoWebGl2, null },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Ready_Needs_The_First_Frame_And_The_Page_Bootstrap_In_Either_Order(bool frameFirst)
    {
        using var hook = new MapReadyHook();
        var health = new MapEngineHealth();
        int renders = 0;
        hook.Attach(health, () => renders++);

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

        hook.Attach(health, () => { });
        hook.MarkPageReady();

        await Assert.That(hook.Ready).IsEqualTo("1");
    }

    [Test]
    public async Task Dispose_Stops_Following_The_Map()
    {
        var hook = new MapReadyHook();
        var health = new MapEngineHealth();
        int renders = 0;
        hook.Attach(health, () => renders++);
        hook.MarkPageReady();

        hook.Dispose();
        hook.Dispose();
        health.RaiseFirstFrame();
        hook.MarkPageReady();

        await Assert.That(renders).IsEqualTo(2);
        await Assert.That(hook.Ready).IsEqualTo("0");
    }

    [Test]
    public async Task A_Page_That_Leaves_On_The_First_Frame_Is_Not_Asked_To_Render()
    {
        using var hook = new MapReadyHook();
        var health = new MapEngineHealth();
        int renders = 0;
        // Told before the hook, which the raise under way still calls.
        health.FirstFrame += hook.Dispose;
        hook.Attach(health, () => renders++);

        health.RaiseFirstFrame();
        // Its bootstrap ends after it left.
        hook.MarkPageReady();

        await Assert.That(renders).IsEqualTo(1);
    }

    [Test]
    public async Task Attaching_Again_Drops_The_Previous_Map()
    {
        using var hook = new MapReadyHook();
        var first = new MapEngineHealth();
        var second = new MapEngineHealth();
        int firstRenders = 0;
        int secondRenders = 0;
        hook.Attach(first, () => firstRenders++);
        hook.MarkPageReady();

        hook.Attach(second, () => secondRenders++);
        first.RaiseFirstFrame();

        await Assert.That(firstRenders).IsEqualTo(2);
        await Assert.That(hook.Ready).IsEqualTo("0");
        second.RaiseFirstFrame();
        await Assert.That(secondRenders).IsEqualTo(2);
        await Assert.That(hook.Ready).IsEqualTo("1");
    }
}

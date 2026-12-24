using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the Map page teardown through <see cref="MapSurfaces"/>:
/// <see cref="MapSurfaces.MarkDisposed"/> gates every surface first, then
/// <see cref="MapSurfaces.DisposeAsync"/> releases the engine, once.
/// </summary>
public class MapSurfacesTests
{
    private static async Task<(MapSurfaces Surfaces, FakeGlBridge Bridge, MapSurfacesHolder Holder)> StartAsync()
    {
        var bridge = new FakeGlBridge();
        var session = new GlMapEngineSession(bridge, new RecordingLogger<MapSurfacesTests>(),
            new SwitchableRadarOverlayHost(), _ => { });
        var holder = new MapSurfacesHolder();
        var surfaces = new MapSurfaces(session, new MapControlState(), holder.Withdraw);
        holder.Publish(surfaces);
        await surfaces.InitAsync(TestMapInit.At(60.1, 24.9));
        bridge.Settle();
        return (surfaces, bridge, holder);
    }

    [Test]
    public async Task MarkDisposed_Gates_Every_Surface_And_The_Teardown_Still_Runs()
    {
        // The page's dispose order: gate first, stop timers (in-flight
        // calls land as no-ops), then tear down.
        var (surfaces, bridge, _) = await StartAsync();

        surfaces.MarkDisposed();
        int frames = bridge.FrameRequests;
        int batches = bridge.Batches.Count;
        await surfaces.Controls.PanToAsync(1, 2);
        await surfaces.Resources.AddWaypointMarkerAsync("w1", 60.1, 24.9, "Buoy", null, false, false);
        await surfaces.Anchor.ClearAnchorAsync();
        await Assert.That(surfaces.Reinit()).IsFalse();
        await Assert.That((bridge.FrameRequests, bridge.Batches.Count)).IsEqualTo((frames, batches));
        await Assert.That(bridge.Log).DoesNotContain("unmount");

        await surfaces.DisposeAsync();
        await surfaces.DisposeAsync();
        await Assert.That(bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
        await Assert.That(surfaces.IsDisposed).IsTrue();
    }

    [Test]
    public async Task MarkDisposed_Withdraws_From_The_Holder()
    {
        var (surfaces, _, holder) = await StartAsync();

        surfaces.MarkDisposed();
        surfaces.MarkDisposed();

        await Assert.That(holder.Current).IsNull();
    }

    [Test]
    public async Task Holder_Withdraw_Of_Other_Surfaces_Keeps_The_Current_One()
    {
        var (current, _, holder) = await StartAsync();
        var (other, _, _) = await StartAsync();

        holder.Withdraw(other);

        await Assert.That(holder.Current).IsSameReferenceAs(current);
    }

    [Test]
    public async Task Constructor_Rejects_A_Missing_Engine() =>
        await Assert.That(() => new MapSurfaces(null!, new MapControlState())).Throws<ArgumentNullException>();

    [Test]
    public async Task Health_FirstFrame_Fires_Once()
    {
        var health = new MapEngineHealth();
        int fired = 0;
        health.FirstFrame += () => fired++;

        health.RaiseFirstFrame();
        health.RaiseFirstFrame();

        await Assert.That(fired).IsEqualTo(1);
        await Assert.That(health.HasDrawnFirstFrame).IsTrue();
    }

    [Test]
    public async Task Health_Forwards_The_Gpu_Signals()
    {
        var health = new MapEngineHealth();
        var seen = new List<string>();
        health.ContextLost += () => seen.Add("lost");
        health.ContextRestored += () => seen.Add("restored");
        health.TilesStalled += () => seen.Add("stalled");

        health.RaiseContextLost();
        health.RaiseContextRestored();
        health.RaiseTilesStalled();

        await Assert.That(string.Join(",", seen)).IsEqualTo("lost,restored,stalled");
    }
}

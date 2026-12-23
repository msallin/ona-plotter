using OnaPlotter.Engine;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the Map page teardown through <see cref="MapSurfaces"/> on
/// Leaflet: <see cref="MapSurfaces.MarkDisposed"/> gates every surface
/// first, then <see cref="MapSurfaces.DisposeAsync"/> issues the page's
/// raw teardown calls in their fixed order and disposes the module, once.
/// </summary>
public class MapSurfacesTests
{
    private const string TeardownSequence =
        "clearActiveRoute,clearCourseLine,clearLaylines,clearCurrentArrow,clearWeatherOverlay,disableKeyboardShortcuts,dispose";

    /// <summary>Records calls like <see cref="RecordingJsRef"/> and also
    /// counts disposals.</summary>
    private sealed class CountingJsRef : Microsoft.JSInterop.IJSObjectReference
    {
        public List<(string id, object?[] args)> Calls { get; } = [];
        public int Disposals { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            return ValueTask.FromResult<TValue>(default!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            return ValueTask.FromResult<TValue>(default!);
        }

        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    private static (MapSurfaces Surfaces, CountingJsRef Module, MapSurfacesHolder Holder) Make()
    {
        var module = new CountingJsRef();
        var state = new MapControlState();
        var session = new LeafletMapEngineSession(module, new RecordingLogger<MapSurfacesTests>(),
            new JsRadarOverlayHost(), new SwitchableRadarOverlayHost());
        var holder = new MapSurfacesHolder();
        var surfaces = new MapSurfaces(session, state, holder.Withdraw);
        holder.Publish(surfaces);
        return (surfaces, module, holder);
    }

    [Test]
    public async Task DisposeAsync_Issues_The_Teardown_Calls_In_Order_Then_Disposes_The_Module()
    {
        var (surfaces, module, _) = Make();

        await surfaces.DisposeAsync();

        await Assert.That(string.Join(",", module.Calls.Select(c => c.id))).IsEqualTo(TeardownSequence);
        await Assert.That(module.Calls.All(c => c.args.Length == 0)).IsTrue();
        await Assert.That(module.Disposals).IsEqualTo(1);
    }

    [Test]
    public async Task MarkDisposed_Gates_Every_Surface_But_Not_The_Teardown()
    {
        // The page's dispose order: gate first, stop timers (in-flight
        // calls land as no-ops), then tear down.
        var (surfaces, module, _) = Make();

        surfaces.MarkDisposed();
        await surfaces.Controls.PanToAsync(1, 2);
        await surfaces.Ais.SetHarborModeAsync(true);
        await surfaces.Overlays.ClearWeatherOverlayAsync();
        await surfaces.Resources.ClearRegionsAsync();
        await surfaces.Route.ClearActiveRouteAsync();
        await surfaces.Anchor.ClearAnchorAsync();
        await surfaces.MarinePoi.SetMarinePoisVisibleAsync(true);
        await surfaces.Edit.StopPolygonEditAsync();
        await Assert.That(module.Calls).IsEmpty();

        await surfaces.DisposeAsync();
        await Assert.That(string.Join(",", module.Calls.Select(c => c.id))).IsEqualTo(TeardownSequence);
        await Assert.That(surfaces.IsDisposed).IsTrue();
    }

    [Test]
    public async Task DisposeAsync_Twice_Tears_Down_Once()
    {
        var (surfaces, module, _) = Make();

        await surfaces.DisposeAsync();
        await surfaces.DisposeAsync();

        await Assert.That(module.Calls.Count).IsEqualTo(7);
        await Assert.That(module.Disposals).IsEqualTo(1);
    }

    [Test]
    public async Task MarkDisposed_Withdraws_From_The_Holder()
    {
        var (surfaces, _, holder) = Make();

        surfaces.MarkDisposed();
        surfaces.MarkDisposed();

        await Assert.That(holder.Current).IsNull();
    }

    [Test]
    public async Task Teardown_Survives_A_Page_That_Is_Already_Gone()
    {
        var module = new RecordingJsRef { ThrowDisconnectedNext = true };
        var state = new MapControlState();
        var surfaces = new MapSurfaces(new LeafletMapEngineSession(module, new RecordingLogger<MapSurfacesTests>(),
            new JsRadarOverlayHost(), new SwitchableRadarOverlayHost()), state);

        await surfaces.DisposeAsync();

        await Assert.That(module.Calls.Count).IsEqualTo(7);
    }

    [Test]
    public async Task Holder_Withdraw_Of_Other_Surfaces_Keeps_The_Current_One()
    {
        var (current, _, holder) = Make();
        var (other, _, _) = Make();

        holder.Withdraw(other);

        await Assert.That(holder.Current).IsSameReferenceAs(current);
    }

    [Test]
    public async Task Constructor_Rejects_Null_Parts()
    {
        await Assert.That(() => new MapSurfaces(null!, new MapControlState())).Throws<ArgumentNullException>();
        await Assert.That(() => new LeafletMapEngineSession(null!, new RecordingLogger<MapSurfacesTests>(),
            new JsRadarOverlayHost(), new SwitchableRadarOverlayHost()))
            .Throws<ArgumentNullException>();
    }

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

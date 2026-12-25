using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="WeatherLayer"/> through the engine host and
/// <see cref="FakeGlBridge"/>: RainViewer's zooms, the helm's opacity as a
/// clamped whole-layer tint, a new frame staged behind the drawn one without
/// a blank, a frame with holes that never takes over (the previous one
/// stays), and the credit while it shows.
/// </summary>
public class WeatherLayerTests
{
    private const string Frame1 = "rain/1000/{z}/{x}/{y}";
    private const string Frame2 = "rain/1600/{z}/{x}/{y}";

    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<WeatherLayerTests> Log { get; } = new();
        public GlEngineHost Host { get; }
        public WeatherLayer Weather { get; }

        public Rig(double zoom = 8, TimeProvider? clock = null)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                Log, 0, 22, gridPhaseMs: 0);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(54.3, 10.1), zoom, 0);
            Weather = new WeatherLayer(Host, new MapAttribution(Bridge), Log, clock);
            Bridge.Settle();
        }

        public bool Drawn => Bridge.Batches.TryGetValue(Weather.Batch.Value, out var b) && b.Records.Length > 0;

        public Rgba Tint => Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Bridge.Batches[Weather.Batch.Value].Records)[QuadRecord.Color]);

        public void NextFrame()
        {
            Host.RequestFrame();
            Bridge.Frame();
        }
    }

    [Test]
    public async Task A_Frame_Draws_In_The_Weather_Slot_Native_To_Zoom_12_At_The_Clamped_Opacity()
    {
        var rig = new Rig(zoom: 15);
        rig.Weather.SetWeatherOverlay(Frame1, 0.99);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Batches[rig.Weather.Batch.Value].Slot).IsEqualTo(SceneSlot.WeatherTiles);
        var tiles = rig.Host.Tiles.Find(rig.Weather.Batch)!;
        await Assert.That(tiles.Tiles.Policy).IsEqualTo(SwapPolicy.Freshness);
        await Assert.That(tiles.Tiles.Chart.MaxNativeZoom).IsEqualTo(WeatherLayer.MaxNativeZoom);
        await Assert.That(tiles.Tiles.Chart.MaxZoom).IsEqualTo(WeatherLayer.MaxZoom);
        // Zoom 15 is drawn from zoom 12 tiles, stretched.
        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Bridge.Batches[rig.Weather.Batch.Value].Records[QuadRecord.W]).IsEqualTo((float)(1.0 / (1 << 12)));
        await Assert.That(rig.Tint).IsEqualTo(Rgba.White.WithOpacity(WeatherLayer.MaxOpacity));
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(WeatherLayer.Attribution);
    }

    [Test]
    public async Task The_Opacity_Slider_Retints_The_Layer_And_A_Bad_Value_Keeps_The_Last()
    {
        var rig = new Rig();
        rig.Weather.SetWeatherOverlay(Frame1, 0.5);
        rig.Bridge.Settle();
        int requests = rig.Bridge.Sources.Count;

        rig.Weather.SetWeatherOverlayOpacity(0.01);
        rig.Bridge.Settle();
        await Assert.That(rig.Tint).IsEqualTo(Rgba.White.WithOpacity(WeatherLayer.MinOpacity));
        rig.Weather.SetWeatherOverlayOpacity(double.NaN);
        await Assert.That(rig.Weather.Opacity).IsEqualTo(WeatherLayer.MinOpacity);
        // The same frame again changes only the opacity: nothing fetched.
        rig.Weather.SetWeatherOverlay(Frame1, 0.7);
        rig.Bridge.Settle();
        await Assert.That(rig.Tint).IsEqualTo(Rgba.White.WithOpacity(0.7));
        await Assert.That(rig.Bridge.Sources.Count).IsEqualTo(requests);
        await Assert.That(rig.Host.Tiles.IsSwapPending(rig.Weather.Batch)).IsFalse();
    }

    [Test]
    public async Task A_Credit_That_Cannot_Be_Shown_Leaves_The_Layer_Working()
    {
        var rig = new Rig();
        rig.Bridge.ThrowOnAttribution = true;
        await Assert.That(() => rig.Weather.SetWeatherOverlay(Frame1, 0.5)).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnAttribution = false;
        rig.Bridge.Settle();

        // The frame it draws is known: the same one again fetches nothing.
        rig.Weather.SetWeatherOverlay(Frame1, 0.5);
        rig.Bridge.Settle();
        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Bridge.Sources.Count).IsEqualTo(1);

        rig.Weather.ClearWeatherOverlay();
        rig.Weather.SetWeatherOverlay(Frame2, 0.5);
        rig.Bridge.Settle();
        rig.Bridge.ThrowOnAttribution = true;
        await Assert.That(() => rig.Weather.ClearWeatherOverlay()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnAttribution = false;

        // Gone all the same, and it can come back.
        await Assert.That(rig.Weather.Coverage).IsNull();
        rig.Weather.SetWeatherOverlay(Frame1, 0.5);
        rig.Bridge.Settle();
        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(WeatherLayer.Attribution);
    }

    [Test]
    public async Task A_New_Frame_Is_Staged_Behind_The_Drawn_One_And_Swaps_Without_A_Blank()
    {
        var rig = new Rig();
        rig.Weather.SetWeatherOverlay(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.Weather.Batch;

        rig.Weather.SetWeatherOverlay(Frame2, 0.5);
        rig.Bridge.Frame();

        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Bridge.Sources.Values).Contains(Frame2);
        await Assert.That(rig.Weather.Coverage).IsEqualTo(0.0);
        // Where there is no rain the server answers 404: that is "no data", in.
        rig.Bridge.FailAll(404);
        rig.Bridge.Settle();

        await Assert.That(rig.Weather.Batch).IsEqualTo(batch);
        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo([Frame2]);
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
    }

    [Test]
    public async Task A_Frame_With_Holes_Never_Takes_Over_And_The_Previous_One_Stays()
    {
        var rig = new Rig();
        rig.Weather.SetWeatherOverlay(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.Weather.Batch;

        rig.Weather.SetWeatherOverlay(Frame2, 0.5);
        rig.Bridge.Frame();
        // The link drops halfway: half the tiles load, the rest fail with
        // no answer (status 0, a hole; a 404 would be "no rain", in) every
        // time they are asked again, until the frame's deadline is past
        // and nothing is left to try.
        var ids = rig.Bridge.Pending.Keys.Order().ToArray();
        foreach (var id in ids.Take(ids.Length / 2))
        {
            rig.Bridge.Pending.Remove(id);
            rig.Bridge.Textures.Add(id);
            rig.Host.OnTileLoaded(id, 256, 256, rig.Bridge.Clock);
        }
        rig.Bridge.FailAll(0);
        for (int i = 0; i < 100 && !rig.Host.Tiles.IsSwapStalled(batch); i++)
        {
            if (rig.Bridge.FrameRequested) rig.Bridge.Frame();
            else rig.Bridge.FireWake();
            rig.Bridge.FailAll(0);
            await Assert.That(rig.Drawn).IsTrue();
        }
        await Assert.That(rig.Host.Tiles.IsSwapStalled(batch)).IsTrue();
        // The host runs the frame that sees it, with nothing else asking.
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo([Frame1]);
        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Information)).IsEqualTo(1);
        // The same frame asked for again is staged again.
        rig.Weather.SetWeatherOverlay(Frame2, 0.5);
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
    }

    [Test]
    public async Task Clearing_Takes_The_Layer_And_Its_Credit_Off_And_An_Empty_Url_Clears()
    {
        var rig = new Rig();
        rig.Weather.SetWeatherOverlay(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.Weather.Batch;

        rig.Weather.SetWeatherOverlay("", 0.5);
        rig.Bridge.Settle();

        await Assert.That(rig.Weather.Batch.IsNone).IsTrue();
        await Assert.That(rig.Bridge.Batches.ContainsKey(batch.Value)).IsFalse();
        await Assert.That(rig.Bridge.Sources).IsEmpty();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
        await Assert.That(rig.Weather.Coverage).IsNull();
        rig.Weather.ClearWeatherOverlay();

        // Back on: a new layer at the opacity kept.
        rig.Weather.SetWeatherOverlay(Frame2, double.NaN);
        rig.Bridge.Settle();
        await Assert.That(rig.Tint).IsEqualTo(Rgba.White.WithOpacity(0.5));
    }

    [Test]
    public async Task A_Frame_That_Comes_While_One_Is_Staged_Waits_And_The_Newest_Goes_Next()
    {
        var rig = new Rig();
        rig.Weather.SetWeatherOverlay(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.Weather.Batch;

        rig.Weather.SetWeatherOverlay(Frame2, 0.5);
        rig.Weather.SetWeatherOverlay("rain/2200/{z}/{x}/{y}", 0.5);
        rig.Weather.SetWeatherOverlay(Frame3, 0.5);
        // Only frame 2 is staged; the others are held.
        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo([Frame1, Frame2]);

        rig.Bridge.Settle();

        // Frame 2 took over, then the newest held one, frame 3, staged and took over.
        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo([Frame3]);
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
        await Assert.That(rig.Weather.Batch).IsEqualTo(batch);
    }

    private const string Frame3 = "rain/2800/{z}/{x}/{y}";

    [Test]
    public async Task The_Drawn_Frame_Is_Fetched_Again_Every_Ten_Minutes_Without_A_Blank()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var rig = new Rig(clock: clock);
        rig.Weather.SetWeatherOverlay(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.Weather.Batch;
        int source = rig.Host.Tiles.SourceOf(batch)!.Value;

        clock.Advance(WeatherLayer.RefreshInterval - TimeSpan.FromSeconds(1));
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
        clock.Advance(TimeSpan.FromSeconds(1));

        // The same URL, a new source, staged behind the drawn one.
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
        await Assert.That(rig.Drawn).IsTrue();
        rig.Bridge.Settle();
        await Assert.That(rig.Host.Tiles.SourceOf(batch)!.Value).IsNotEqualTo(source);
        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo([Frame1]);

        // Cleared: no more refreshes.
        rig.Weather.ClearWeatherOverlay();
        clock.Advance(WeatherLayer.RefreshInterval * 2);
        await Assert.That(rig.Bridge.Sources).IsEmpty();
    }

    [Test]
    public async Task An_Empty_Url_Clears_Without_Reading_The_Opacity()
    {
        var rig = new Rig();
        rig.Weather.SetWeatherOverlay(Frame1, 0.3);
        rig.Weather.SetWeatherOverlay("", 0.9);
        await Assert.That(rig.Weather.Opacity).IsEqualTo(0.3);
    }
}

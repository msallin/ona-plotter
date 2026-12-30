using OnaPlotter.Utilities;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="RainRadarLayer"/> through the engine host and
/// <see cref="FakeGlBridge"/>: RainViewer's zooms, the helm's opacity as a
/// clamped whole-layer tint, a new frame staged behind the drawn one without
/// a blank, a frame with holes that never takes over (the previous one
/// stays), whether the view is covered by the drawn one, and the credit while
/// it shows.
/// </summary>
public class RainRadarLayerTests
{
    private static readonly RainRadarFrame Frame1 = Frame(0);
    private static readonly RainRadarFrame Frame2 = Frame(10);
    private static readonly RainRadarFrame Frame3 = Frame(20);

    private static RainRadarFrame Frame(int minutes) =>
        new($"rain/{minutes}/{{z}}/{{x}}/{{y}}", TestClock.FixedUtcNow.AddMinutes(minutes));

    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<RainRadarLayerTests> Log { get; } = new();
        public GlEngineHost Host { get; }
        public RainRadarLayer RainRadar { get; }

        public Rig(double zoom = 8)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                Log, 0, 22, gridPhaseMs: 0);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(54.3, 10.1), zoom, 0);
            RainRadar = new RainRadarLayer(Host, new MapAttribution(Bridge), Log);
            RainRadar.DrawnChanged += () => Changes++;
            Bridge.Settle();
        }

        /// <summary>How often the layer said that what is drawn changed.</summary>
        public int Changes { get; private set; }

        public string[] Urls => [.. Bridge.Sources.Values];

        public bool Drawn => Bridge.Batches.TryGetValue(RainRadar.Batch.Value, out var b) && b.Records.Length > 0;

        public void PanTo(double lat, double lon, double zoom = 8)
        {
            Host.Camera.JumpTo(Projection.ToWorld(lat, lon), zoom, 0);
            Host.RequestFrame();
            Bridge.Frame();
        }

        /// <summary>Runs what the engine asks for at once, with no reply from the
        /// service.</summary>
        public void Rest()
        {
            while (Bridge.FrameRequested || Host.NextStageWakeMs(Bridge.Clock) is not null)
            {
                if (Bridge.FrameRequested) Bridge.Frame();
                else Bridge.FireWake();
            }
        }

        public Rgba Tint => Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Bridge.Batches[RainRadar.Batch.Value].Records)[QuadRecord.Color]);
    }

    [Test]
    public async Task A_Frame_Draws_In_The_Rain_Radar_Slot_Native_To_Zoom_7_At_The_Clamped_Opacity()
    {
        var rig = new Rig(zoom: 15);
        rig.RainRadar.SetRainRadar(Frame1, 0.99);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Batches[rig.RainRadar.Batch.Value].Slot).IsEqualTo(SceneSlot.RainRadar);
        var tiles = rig.Host.Tiles.Find(rig.RainRadar.Batch)!;
        await Assert.That(tiles.Tiles.Policy).IsEqualTo(SwapPolicy.Freshness);
        await Assert.That(tiles.Tiles.Chart.MaxNativeZoom).IsEqualTo(7);
        await Assert.That(tiles.Tiles.Chart.MaxZoom).IsEqualTo(RainRadarLayer.MaxZoom);
        // Zoom 15 is drawn from zoom 7 tiles, stretched.
        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Bridge.Batches[rig.RainRadar.Batch.Value].Records[QuadRecord.W]).IsEqualTo((float)(1.0 / (1 << 7)));
        await Assert.That(rig.Tint).IsEqualTo(Rgba.White.WithOpacity(RainRadarOpacity.MaxFraction));
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(RainRadarLayer.Attribution);
    }

    [Test]
    public async Task The_Opacity_Slider_Retints_The_Layer_And_A_Bad_Value_Keeps_The_Last()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        int requests = rig.Bridge.Sources.Count;

        rig.RainRadar.SetRainRadarOpacity(0.01);
        rig.Bridge.Settle();
        await Assert.That(rig.Tint).IsEqualTo(Rgba.White.WithOpacity(RainRadarOpacity.MinFraction));
        rig.RainRadar.SetRainRadarOpacity(double.NaN);
        await Assert.That(rig.RainRadar.Opacity).IsEqualTo(RainRadarOpacity.MinFraction);
        // The same frame again changes only the opacity: nothing fetched.
        rig.RainRadar.SetRainRadar(Frame1, 0.7);
        rig.Bridge.Settle();
        await Assert.That(rig.Tint).IsEqualTo(Rgba.White.WithOpacity(0.7));
        await Assert.That(rig.Bridge.Sources.Count).IsEqualTo(requests);
        await Assert.That(rig.Host.Tiles.IsSwapPending(rig.RainRadar.Batch)).IsFalse();
    }

    [Test]
    public async Task A_Credit_That_Cannot_Be_Shown_Leaves_The_Layer_Working()
    {
        var rig = new Rig();
        rig.Bridge.ThrowOnAttribution = true;
        await Assert.That(() => rig.RainRadar.SetRainRadar(Frame1, 0.5)).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnAttribution = false;
        rig.Bridge.Settle();

        // The frame it draws is known: the same one again fetches nothing.
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Bridge.Sources.Count).IsEqualTo(1);

        rig.RainRadar.ClearRainRadar();
        rig.RainRadar.SetRainRadar(Frame2, 0.5);
        rig.Bridge.Settle();
        rig.Bridge.ThrowOnAttribution = true;
        await Assert.That(() => rig.RainRadar.ClearRainRadar()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnAttribution = false;

        // Gone all the same, and it can come back.
        await Assert.That(rig.RainRadar.Coverage).IsNull();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(RainRadarLayer.Attribution);
    }

    [Test]
    public async Task A_New_Frame_Is_Staged_Behind_The_Drawn_One_And_Swaps_Without_A_Blank()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.RainRadar.Batch;

        rig.RainRadar.SetRainRadar(Frame2, 0.5);
        rig.Bridge.Frame();

        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Bridge.Sources.Values).Contains(Frame2.TileUrl);
        await Assert.That(rig.RainRadar.Coverage).IsEqualTo(0.0);
        rig.Bridge.Settle();

        await Assert.That(rig.RainRadar.Batch).IsEqualTo(batch);
        await Assert.That(rig.Urls).IsEquivalentTo([Frame2.TileUrl]);
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
    }

    [Test]
    public async Task A_Frame_With_Holes_Never_Takes_Over_And_The_Previous_One_Stays()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.RainRadar.Batch;

        rig.RainRadar.SetRainRadar(Frame2, 0.5);
        rig.Bridge.Frame();
        // The link drops halfway: half the tiles load, the rest fail with
        // no answer (status 0) every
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
        await Assert.That(rig.Urls).IsEquivalentTo([Frame1.TileUrl]);
        await Assert.That(rig.Drawn).IsTrue();
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Information)).IsEqualTo(1);
        // The same frame asked for again is staged again.
        rig.RainRadar.SetRainRadar(Frame2, 0.5);
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
    }

    [Test]
    public async Task Clearing_Takes_The_Layer_And_Its_Credit_Off()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.RainRadar.Batch;

        rig.RainRadar.ClearRainRadar();
        rig.Bridge.Settle();

        await Assert.That(rig.RainRadar.Batch.IsNone).IsTrue();
        await Assert.That(rig.Bridge.Batches.ContainsKey(batch.Value)).IsFalse();
        await Assert.That(rig.Bridge.Sources).IsEmpty();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
        await Assert.That(rig.RainRadar.Coverage).IsNull();
        rig.RainRadar.ClearRainRadar();

        // Back on: a new layer at the opacity kept.
        rig.RainRadar.SetRainRadar(Frame2, double.NaN);
        rig.Bridge.Settle();
        await Assert.That(rig.Tint).IsEqualTo(Rgba.White.WithOpacity(0.5));
    }

    [Test]
    public async Task A_Frame_That_Comes_While_One_Is_Staged_Waits_And_The_Newest_Goes_Next()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        var batch = rig.RainRadar.Batch;

        rig.RainRadar.SetRainRadar(Frame2, 0.5);
        rig.RainRadar.SetRainRadar(Frame(15), 0.5);
        rig.RainRadar.SetRainRadar(Frame3, 0.5);
        // Only frame 2 is staged; the others are held.
        await Assert.That(rig.Urls).IsEquivalentTo([Frame1.TileUrl, Frame2.TileUrl]);

        rig.Bridge.Settle();

        // Frame 2 took over, then the newest held one, frame 3, staged and took over.
        await Assert.That(rig.Urls).IsEquivalentTo([Frame3.TileUrl]);
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
        await Assert.That(rig.RainRadar.Batch).IsEqualTo(batch);
    }

    [Test]
    public async Task What_Is_Drawn_Changes_Only_Once_The_Staged_Frame_Took_Over()
    {
        var rig = new Rig();
        await Assert.That(rig.RainRadar.Drawn).IsNull();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull)).IsEqualTo((Frame1, false));
        rig.Bridge.Settle();
        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo((Frame1, true, 1));

        rig.RainRadar.SetRainRadar(Frame2, 0.5);
        rig.Bridge.Frame();
        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo((Frame1, true, 1));

        rig.Bridge.Settle();
        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo((Frame2, true, 2));

        rig.RainRadar.ClearRainRadar();
        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo(((RainRadarFrame?)null, false, 2));
    }

    // The service has a tile for dry places too: no tile is not "no rain".
    [Test]
    [Arguments(0)]
    [Arguments(404)]
    public async Task A_Frame_Whose_Tiles_Are_Missing_Is_Not_There_In_Full(int status)
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Frame();
        rig.Bridge.FailAll(status);
        rig.Bridge.Frame();

        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo((Frame1, false, 0));
    }

    [Test]
    public async Task A_Frame_That_Took_Over_Without_Its_Tiles_Is_Not_There_In_Full()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        rig.RainRadar.SetRainRadar(Frame2, 0.5);
        rig.Bridge.Frame();
        rig.Bridge.FailAll(404);
        rig.Bridge.Settle();

        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo((Frame2, false, 2));
    }

    [Test]
    public async Task A_Chart_That_Moves_In_Every_Frame_Has_The_Frame_In_Full_Too()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        for (int i = 1; i <= 10; i++)
        {
            rig.Host.Camera.JumpTo(Projection.ToWorld(54.3, 10.1 + i * 1e-4), 8, 0);
            rig.Host.RequestFrame();
            rig.Bridge.Frame();
            rig.Bridge.LoadAll();
        }

        await Assert.That(rig.RainRadar.DrawnInFull).IsTrue();
    }

    // The chart comes to rest after each step: what ran last must have seen it.
    [Test]
    [Arguments(0)]
    [Arguments(404)]
    public async Task A_Pan_To_Where_No_Tile_Comes_Is_Not_There_In_Full_Until_They_Are_In(int status)
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();

        rig.PanTo(40, -30);
        rig.Bridge.FailAll(status);
        rig.Rest();
        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo((Frame1, false, 1));

        for (int i = 0; i < 100 && !rig.RainRadar.DrawnInFull; i++)
        {
            rig.Bridge.LoadAll();
            if (rig.Bridge.FrameRequested) rig.Bridge.Frame();
            else rig.Bridge.FireWake();
        }
        await Assert.That((rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo((true, 2));
    }

    [Test]
    public async Task A_Zoom_Out_And_Back_To_The_Tiles_That_Are_In_Has_The_Frame_In_Full_Again()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        rig.PanTo(54.3, 10.1, zoom: 6);
        rig.Rest();
        await Assert.That(rig.RainRadar.DrawnInFull).IsFalse();

        rig.PanTo(54.3, 10.1);
        rig.Rest();
        await Assert.That((rig.RainRadar.DrawnInFull, rig.Changes)).IsEqualTo((true, 2));
    }

    [Test]
    public async Task A_Staged_Frame_Does_Not_Hide_The_Holes_Of_The_Drawn_One()
    {
        var rig = new Rig();
        rig.RainRadar.SetRainRadar(Frame1, 0.5);
        rig.Bridge.Settle();
        rig.RainRadar.SetRainRadar(Frame2, 0.5);
        rig.Bridge.Frame();
        await Assert.That(rig.RainRadar.DrawnInFull).IsTrue();

        rig.PanTo(40, -30);
        rig.Rest();
        await Assert.That((rig.RainRadar.Drawn, rig.RainRadar.DrawnInFull)).IsEqualTo((Frame1, false));
    }
}

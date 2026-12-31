using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Models;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Tests.Engine.Radar;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Radar.RadarStreamStateMachineTests;

namespace OnaPlotter.Tests.Engine.Layers.Radar;

/// <summary>
/// <see cref="RadarLayer"/> through <see cref="FakeGlBridge"/> and a fake
/// spoke transport on fake time: a radar overlay opens its socket, its
/// spokes reach the GPU as R8 rows (straight from the picture, each frame
/// only the rows that changed) under a premultiplied colour table, the
/// picture sits on its square about the antenna and turns with the
/// chart, NO FIX takes it off the chart, the stream's closes keep or clear
/// it, a GPU under 8192 px splits an 8192-spoke picture, a context restore
/// brings it back, and two radars draw side by side.
/// </summary>
public class RadarLayerTests
{
    private const double Lat = 54.3233, Lon = 10.1394;
    private const int Spokes = 512, SpokeLength = 256, Cells = 64, Range = 1852;
    private static readonly string Url = "ws://boat.local/signalk/v2/api/vessels/self/radars/r1/spokes";

    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; } = new();
        public GlEngineHost Host { get; }
        public RadarLayer Layer { get; }
        public FakeTransport Transport { get; } = new();
        public FakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public List<string> States { get; } = [];

        public Rig(int maxTextureSize = 4096, double bearing = 0, IPageVisibility? visibility = null)
        {
            var log = new RecordingLogger<RadarLayerTests>();
            Bridge.MaxTextureSizePx = maxTextureSize;
            var glyphs = new GlyphAtlas(Bridge, log);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                log, 0, 20, gridPhaseMs: 0, labelMetrics: glyphs,
                labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
            glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 14, bearing);
            Layer = new RadarLayer(Host, glyphs, log, Time, Transport, visibility);
            Layer.SpokeStreamStateChanged += (id, state) => States.Add($"{id} {state}");
            Bridge.Settle();
        }

        public RadarPicture Picture => Layer.Pictures[0];

        public FakeConnection Socket => Transport.Last;

        public async Task<RadarPicture> Start(string id = "r1", int spokes = Spokes, int length = SpokeLength,
            bool fix = true, double opacity = 0.75, int range = Range)
        {
            if (fix) Layer.SetBoat(Lat, Lon, 0);
            bool started = await Layer.StartOverlayAsync(new RadarOverlayStartConfig(id, Url.Replace("r1", id), spokes, length, range,
                null, opacity));
            if (!started) throw new InvalidOperationException("not started");
            Transport.Last.Open();
            return Layer.Pictures[^1];
        }

        public FakeGlBridge.Texture Texture(GpuTexture t) => Bridge.CreatedTextures[t.Id];

        public float[] Record(RadarPicture p) => Bridge.Batches[p.Picture.Value].Records;

        public int Int(RadarPicture p, int slot) => MemoryMarshal.Cast<float, int>(Record(p).AsSpan())[slot];

        /// <summary>Where the shader takes a place in the world to be, in cells
        /// east and south of the antenna; null off the picture's square.</summary>
        public (double X, double Y)? CellsFromAntenna(RadarPicture p, WorldPoint at)
        {
            var batch = Bridge.Batches[p.Picture.Value];
            var r = batch.Records;
            double u = (at.X - batch.Origin.X - r[RadarRecord.X0]) / (r[RadarRecord.X1] - r[RadarRecord.X0]);
            double v = (at.Y - batch.Origin.Y - r[RadarRecord.Y0]) / (r[RadarRecord.Y1] - r[RadarRecord.Y0]);
            if (u is < 0 or > 1 || v is < 0 or > 1) return null;
            double extent = r[RadarRecord.Extent];
            return RadarPolarSampler.FromAntenna(u * 2 * extent - extent, v * 2 * extent - extent,
                r[RadarRecord.CentreY], (int)r[RadarRecord.Cells]);
        }

        /// <summary>The cell byte the chart shows at a place in the world, by the
        /// shader's steps over the record and the textures the GPU holds.</summary>
        public byte EchoAt(RadarPicture p, WorldPoint at)
        {
            if (CellsFromAntenna(p, at) is not var (x, y)) return 0;
            var r = Record(p);
            int cells = (int)r[RadarRecord.Cells], partCells = (int)r[RadarRecord.RowsPerPart] * cells;
            int cell = RadarPolarSampler.CellAt(Bridge.CreatedTextures[Int(p, RadarRecord.Origins)].Bytes,
                (int)r[RadarRecord.Spokes], cells, (int)r[RadarRecord.TrimSpokes],
                x, y);
            return cell < 0 ? (byte)0
                : Bridge.CreatedTextures[Int(p, RadarRecord.Part0 + cell / partCells)].Bytes[cell % partCells];
        }

        public bool Has(BatchHandle batch) => Bridge.Batches.ContainsKey(batch.Value);
    }

    /// <summary>One spoke frame: spoke <paramref name="angle"/> with an echo
    /// of byte <paramref name="value"/> at cell <paramref name="cell"/>.</summary>
    private static byte[] Spoke(uint angle, int cell = 100, byte value = 10, uint range = Range, int length = SpokeLength,
        double? lat = null, double? lon = null) =>
        RadarFrames.Encode(new TestSpoke(angle, range, RadarFrames.Cells(length, (cell, value)), Latitude: lat, Longitude: lon));

    // --- Opening, painting, uploading --------------------------------------------------------

    [Test]
    public async Task A_Started_Overlay_Opens_Its_Socket_And_Its_Spokes_Reach_The_Gpu_As_Rows_Under_A_Colour_Table()
    {
        var rig = new Rig();
        var p = await rig.Start();
        await Assert.That(rig.Socket.Url.AbsoluteUri).IsEqualTo(Url);
        await Assert.That(rig.States).Contains("r1 Connecting");

        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");
        // One R8 part (512 rows of 64 cells) and the 256 x 1 RGBA8 table.
        await Assert.That(p.Textures.Parts.Length).IsEqualTo(1);
        var cells = rig.Texture(p.Textures.Parts[0]);
        await Assert.That((cells.Width, cells.Height, cells.Format)).IsEqualTo((Cells, Spokes, TextureFormat.R8));
        var lut = rig.Texture(p.Textures.Lut!);
        await Assert.That((lut.Width, lut.Height, lut.Format)).IsEqualTo((256, 1, TextureFormat.Rgba8));
        // The fallback palette's byte 10 (red, opaque) and 0 (clear).
        await Assert.That(lut.Bytes.AsSpan(40, 4).ToArray()).IsEquivalentTo(new byte[] { 0xc8, 0, 0, 0xff });
        await Assert.That(lut.Bytes.AsSpan(0, 4).ToArray()).IsEquivalentTo(new byte[] { 0, 0, 0, 0 });
        // Cell 100 of 256 lands on picture cell 25 of row 0 (north).
        await Assert.That(cells.Bytes[25]).IsEqualTo((byte)10);
        await Assert.That(cells.Bytes.Count(b => b != 0)).IsEqualTo(1);
        // The record names them.
        var b = rig.Bridge.Batches[p.Picture.Value];
        await Assert.That((b.Kind, b.Slot)).IsEqualTo((BatchKind.RadarPolar, SceneSlot.RadarSweep));
        await Assert.That(rig.Int(p, RadarRecord.Lut)).IsEqualTo(p.Textures.Lut!.Id);
        await Assert.That(rig.Int(p, RadarRecord.Part0)).IsEqualTo(p.Textures.Parts[0].Id);
        await Assert.That(rig.Int(p, RadarRecord.Part0 + 1)).IsEqualTo(0);
        var r = rig.Record(p);
        await Assert.That((r[RadarRecord.Spokes], r[RadarRecord.Cells], r[RadarRecord.RowsPerPart])).IsEqualTo((Spokes, Cells, Spokes));
        await Assert.That(r[RadarRecord.Opacity]).IsEqualTo(0.75f);
    }

    [Test]
    public async Task The_Picture_Is_A_Square_About_The_Boat_And_Turns_With_The_Chart()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        // The square: lat +- range over the length of a degree, lon +- that
        // over cos(lat), projected.
        double dLat = Range / MetresPerDegree, dLon = dLat / Math.Cos(Lat * Math.PI / 180);
        var nw = Projection.ToWorld(Lat + dLat, Lon - dLon);
        var se = Projection.ToWorld(Lat - dLat, Lon + dLon);
        var b = rig.Bridge.Batches[p.Picture.Value];
        var r = b.Records;
        await Assert.That(b.Origin.X + r[RadarRecord.X0]).IsEqualTo(nw.X).Within(1e-9);
        await Assert.That(b.Origin.Y + r[RadarRecord.Y0]).IsEqualTo(nw.Y).Within(1e-9);
        await Assert.That(b.Origin.X + r[RadarRecord.X1]).IsEqualTo(se.X).Within(1e-9);
        await Assert.That(b.Origin.Y + r[RadarRecord.Y1]).IsEqualTo(se.Y).Within(1e-9);
        var before = r.ToArray();

        // Head-up / course-up turn the chart: the picture is in the world and
        // turns with it (the camera matrix), so nothing is written again.
        rig.Bridge.ClearLog();
        rig.Host.MoveCamera(static (cam, _) => cam.SetBearing(73), 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Record(p)).IsEquivalentTo(before);
        await Assert.That(rig.Bridge.Log).DoesNotContain($"upload {p.Picture.Value}");
    }

    [Test]
    [MatrixDataSource]
    public async Task At_Long_Range_Every_Place_Is_Sampled_At_Its_True_Bearing_And_Distance(
        [Matrix(12, 24, 48)] int miles, [Matrix(-54.0, 0.0, 54.0, 70.0)] double lat)
    {
        int range = miles * 1852;
        var rig = new Rig();
        rig.Layer.SetBoat(lat, Lon, 0);
        var p = await rig.Start(length: 1024, fix: false, range: range);
        rig.Bridge.Settle();
        int cells = p.Image.CellsPerSpoke;
        double tolerance = miles < 48 ? 0.1 : 0.2;

        // Beside the boat, half way and at the rim.
        foreach (double distance in (double[])[0.5, cells / 2.0, cells - 1])
        {
            for (int eighth = 0; eighth < 8; eighth++)
            {
                double bearing = eighth * Math.PI / 4;
                var place = GeoMath.DestPoint(lat, Lon, bearing, distance / cells * range);
                var at = rig.CellsFromAntenna(p, Projection.ToWorld(place.Lat, place.Lon));

                var (sin, cos) = Math.SinCos(bearing);
                await Assert.That(at!.Value.X).IsEqualTo(distance * sin).Within(tolerance);
                await Assert.That(at.Value.Y).IsEqualTo(-distance * cos).Within(tolerance);
            }
        }
    }

    [Test]
    public async Task Past_The_Edge_Of_The_Projection_The_Picture_Is_A_Flat_Square_Of_Numbers()
    {
        var rig = new Rig();
        rig.Layer.SetBoat(89, Lon, 0);
        var p = await rig.Start(fix: false);
        rig.Bridge.Settle();

        var r = rig.Record(p);
        await Assert.That(r[RadarRecord.Y1]).IsEqualTo(r[RadarRecord.Y0]);
        await Assert.That(r[RadarRecord.CentreY]).IsEqualTo(0f);
    }

    [Test]
    public async Task Each_Frame_Uploads_Only_The_Rows_That_Changed_Straight_From_The_Picture()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        var cells = rig.Texture(p.Textures.Parts[0]);
        await Assert.That(cells.Uploads).IsEquivalentTo(new[] { (0, Spokes) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        long drawn = rig.Host.DrawCount;

        // Two spokes painted in one socket burst: one run of two rows, one
        // frame, drawn once though no record changed.
        rig.Socket.Frame(RadarFrames.Encode(
            new TestSpoke(7, Range, RadarFrames.Cells(SpokeLength, (40, 12))),
            new TestSpoke(8, Range, RadarFrames.Cells(SpokeLength, (44, 12)))));
        rig.Bridge.Settle();
        await Assert.That(cells.Uploads[^1]).IsEqualTo((7, 2));
        await Assert.That(cells.Bytes[7 * Cells + 10]).IsEqualTo((byte)12);
        await Assert.That(rig.Host.DrawCount).IsEqualTo(drawn + 1);

        // Open water over open water: nothing uploads, nothing draws.
        int uploads = cells.Uploads.Count;
        long draws = rig.Host.DrawCount;
        rig.Socket.Frame(RadarFrames.Encode(new TestSpoke(20, Range, new byte[SpokeLength])));
        rig.Bridge.Settle();
        await Assert.That(cells.Uploads.Count).IsEqualTo(uploads);
        await Assert.That(rig.Host.DrawCount).IsEqualTo(draws);
    }

    // --- Out of view ------------------------------------------------------------------------

    [Test]
    [Arguments(Lon)]
    [Arguments(179.99)]    // the square reaches over the antimeridian
    public async Task Panned_Away_It_Sends_And_Draws_Nothing_And_Panned_Back_Shows_All_At_Once(double lon)
    {
        var rig = new Rig();
        var boat = Projection.ToWorld(Lat, lon);
        rig.Host.Camera.JumpTo(boat, 14, 0);
        rig.Layer.SetBoat(Lat, lon, 0);
        var p = await rig.Start(fix: false);
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        var cells = rig.Texture(p.Textures.Parts[0]);
        var lut = rig.Texture(p.Textures.Lut!);

        // Half a world away, where the camera has the picture's other copy nearest.
        rig.Host.MoveCamera((cam, _) => cam.JumpTo(new WorldPoint(boat.X + 0.6, boat.Y)), 0);
        rig.Bridge.Settle();
        int rows = cells.Uploads.Count;
        long drawn = rig.Host.DrawCount;
        rig.Socket.Frame(Spoke(7));
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(9, value: 2));
        rig.Layer.SetRadarClutterFilter(true);
        rig.Bridge.Settle();
        await Assert.That((cells.Uploads.Count, rig.Host.DrawCount)).IsEqualTo((rows, drawn));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");

        // The square's east edge a hair inside the view, the next world on.
        var r = rig.Record(p);
        double half = rig.Host.Camera.ViewportWidth / rig.Host.Camera.Scale / 2;
        rig.Host.MoveCamera((cam, _) => cam.JumpTo(new WorldPoint(boat.X + 1 + r[RadarRecord.X1] + half * 0.999, boat.Y)), 0);
        rig.Bridge.Frame();
        await Assert.That((cells.Bytes[7 * Cells + 25], cells.Bytes[9 * Cells + 25])).IsEqualTo(((byte)10, (byte)2));
        await Assert.That(lut.Bytes[2 * 4 + 3]).IsEqualTo((byte)0);
        await Assert.That(rig.Host.DrawCount).IsEqualTo(drawn + 1);
    }

    [Test]
    public async Task A_Gpu_Without_Room_Is_Reported_And_Made_Good_Out_Of_View_Too()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(new WorldPoint(cam.Center.X + 0.1, cam.Center.Y)), 0);
        rig.Bridge.Settle();

        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Bridge.RefuseR8Textures = true;
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(1));
        rig.Bridge.Settle();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoGpu");

        rig.Bridge.RefuseR8Textures = false;
        rig.Socket.Frame(Spoke(2));
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(3));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");

        // The textures made anew out of view get the whole picture with it in view.
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(Lat, Lon)), 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Texture(p.Textures.Parts[0]).Uploads).IsEquivalentTo(new[] { (0, Spokes) });
        await Assert.That(rig.Texture(p.Textures.Parts[0]).Bytes[3 * Cells + 25]).IsEqualTo((byte)10);
    }

    // --- Ring labels, and frames only for a change ------------------------------------------

    private static string[] RingLabels(Rig rig) =>
        [.. ((ILabelSource)rig.Layer).LabelCandidates.ToArray().Select(c => c.Text)];

    [Test]
    public async Task A_Radar_Opened_After_Another_Closed_Has_Its_Labels()
    {
        var rig = new Rig();
        await rig.Start("r1");
        await rig.Start("r2");
        rig.Bridge.Settle();
        await rig.Layer.StopOverlayAsync("r2");
        rig.Bridge.Settle();

        await rig.Start("r3");
        rig.Bridge.Settle();

        await Assert.That(RingLabels(rig).Length).IsEqualTo(8);
    }

    [Test]
    public async Task A_Frame_With_Nothing_New_Offers_No_Labels_And_Without_A_Radar_Nothing_Asks_For_One()
    {
        var rig = new Rig();
        int asked = rig.Bridge.FrameRequests;
        rig.Layer.SetBoat(Lat, Lon, 0);
        rig.Layer.SetRadarRangeRings(true, 2);
        rig.Layer.SetRadarClutterFilter(true);
        rig.Layer.SetRadarBearingCorrection(3);
        await Assert.That(rig.Bridge.FrameRequests).IsEqualTo(asked);

        await rig.Start();
        rig.Bridge.Settle();
        long offered = ((ILabelSource)rig.Layer).LabelVersion;
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        await Assert.That(((ILabelSource)rig.Layer).LabelVersion).IsEqualTo(offered);

        rig.Layer.Dispose();
        await Assert.That(rig.Layer.Pictures.Count).IsEqualTo(0);
    }

    [Test]
    public async Task The_Own_Boat_Is_Taken_From_The_Pages_Frame_And_A_Stale_Fix_Is_None()
    {
        var rig = new Rig();
        FramePayload Frame(bool stale) => new(new FramePos(Lat, Lon, null, null, null, 0, default, PositionStale: stale),
            null, null, null, null, default, default);

        rig.Layer.ApplyFrame(Frame(stale: false));
        await Assert.That((rig.Layer.BoatLatitude, rig.Layer.BoatLongitude)).IsEqualTo(((double?)Lat, (double?)Lon));

        rig.Layer.ApplyFrame(Frame(stale: true));
        await Assert.That((rig.Layer.BoatLatitude, rig.Layer.BoatLongitude)).IsEqualTo(((double?)null, (double?)null));
    }

    [Test]
    public async Task A_Range_The_Server_Sets_Or_A_Spoke_Carries_Resizes_The_Picture_And_A_Spoke_In_Place_Rewrites_Nothing()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        double Width() => rig.Record(p)[RadarRecord.X1] - rig.Record(p)[RadarRecord.X0];
        double width = Width();

        rig.Bridge.ClearLog();
        rig.Socket.Frame(Spoke(1));
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Log).DoesNotContain($"upload {p.Picture.Value}");

        rig.Socket.Frame(Spoke(2, range: 2 * Range));
        rig.Bridge.Settle();
        await Assert.That(Width()).IsEqualTo(2 * width).Within(width * 1e-3);

        var silent = new Rig();
        var q = await silent.Start();
        silent.Bridge.Settle();
        await silent.Layer.UpdateRangeAsync("r1", 2 * Range);
        await Assert.That(silent.Bridge.FrameRequested).IsTrue();
        silent.Bridge.Settle();
        await Assert.That(silent.Record(q)[RadarRecord.X1] - silent.Record(q)[RadarRecord.X0]).IsEqualTo((float)(2 * width)).Within((float)(width * 1e-3));
    }

    [Test]
    public async Task An_Echo_Seen_Again_From_The_New_Place_Is_Drawn_Again_There()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        rig.Layer.SetBoat(Lat + 8 * DegreesPerCell, Lon, 0);
        rig.Bridge.Settle();
        long drawn = rig.Host.DrawCount;

        // The same bytes: only where the spoke was sent from is news.
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        await Assert.That(rig.Host.DrawCount).IsGreaterThan(drawn);
        await Assert.That(rig.EchoAt(p, EchoPlace(Lat + 8 * DegreesPerCell, Lon, 0, 1))).IsEqualTo((byte)10);
    }

    [Test]
    public async Task A_Picture_Lost_After_A_Move_Is_The_Ranges_Square_Again()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        rig.Layer.SetBoat(Lat + 8 * DegreesPerCell, Lon, 0);
        rig.Bridge.Settle();

        rig.Socket.CloseFromServer(1011);
        rig.Bridge.Settle();

        await Assert.That(rig.Record(p)[RadarRecord.Extent]).IsEqualTo((float)Cells);
    }

    [Test]
    public async Task Near_The_Pole_The_Echoes_Still_Move_With_The_Boat()
    {
        // Both ends of the square clamp to the Mercator edge: it has no height.
        const double lat = 89;
        var rig = new Rig();
        rig.Layer.SetBoat(lat, Lon, 0);
        var p = await rig.Start(fix: false);
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        // Four cells east.
        rig.Layer.SetBoat(lat, Lon + 4 * DegreesPerCell / Math.Cos(Projection.MaxLatitude * Math.PI / 180), 0);
        rig.Bridge.Settle();

        await Assert.That(p.Image.Row(0)[25]).IsEqualTo((byte)10);
        await Assert.That(p.Image.Origins.MaxOffsetCells).IsBetween(4, 5);
    }

    // --- Where it sits ----------------------------------------------------------------------

    [Test]
    public async Task Without_A_Fix_It_Reports_No_Fix_And_Leaves_The_Chart_And_Comes_Back_With_The_Fix()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsTrue();

        // A frame without a position changes nothing.
        rig.Layer.ApplyFrame(default);
        rig.Socket.Frame(Spoke(0));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");

        // The fix goes stale. The next spoke
        // cannot be placed: off the chart, the old echoes cleared (they were
        // placed where the boat was), and the stream says NO FIX. The
        // picture keeps painting.
        rig.Layer.ApplyFrame(new FramePayload(new FramePos(Lat, Lon, null, null, null, 0, default, PositionStale: true),
            null, null, null, null, default, default));
        rig.Socket.Frame(Spoke(3));
        rig.Bridge.Settle();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoFix");
        await Assert.That(rig.Has(p.Picture)).IsFalse();
        await Assert.That(rig.Has(p.Rings)).IsFalse();
        await Assert.That(p.Image.Row(0).ContainsAnyExcept((byte)0)).IsFalse();
        await Assert.That(p.Image.Row(3)[25]).IsEqualTo((byte)10);

        // The fix returns: placed with what it painted meanwhile, live on
        // the next spoke.
        rig.Layer.SetBoat(Lat, Lon, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsTrue();
        await Assert.That(rig.Texture(p.Textures.Parts[0]).Bytes[3 * Cells + 25]).IsEqualTo((byte)10);
        rig.Socket.Frame(Spoke(4));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");
    }

    [Test]
    public async Task A_Radar_Gone_Silent_Leaves_No_Rings_Where_The_Boat_Was_When_The_Fix_Goes_Too()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        rig.Bridge.Settle();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Stale");
        await Assert.That(rig.Has(p.Rings)).IsTrue();

        rig.Layer.SetBoat(null, null, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Rings)).IsFalse();
        await Assert.That(rig.Has(p.Picture)).IsFalse();
    }

    [Test]
    public async Task An_Echo_Painted_Under_A_Fix_That_Goes_Before_A_Frame_Drew_It_Is_Not_Placed_At_The_Next_One()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Layer.SetBoat(null, null, 0);
        rig.Socket.Frame(Spoke(3));
        rig.Layer.SetBoat(Lat + 0.01, Lon, 0);
        rig.Bridge.Settle();

        byte Echo(int row) => rig.Texture(p.Textures.Parts[0]).Bytes[row * Cells + 25];
        await Assert.That((Echo(0), Echo(3))).IsEqualTo(((byte)0, (byte)10));
    }

    [Test]
    public async Task The_Picture_Is_On_The_Boat_Whatever_Position_The_Spokes_Carry()
    {
        // The server's copy of the position hangs some 40 m behind the fix.
        var rig = new Rig();
        var p = await rig.Start();
        byte[] behind = Spoke(0, lat: Lat - 0.0003, lon: Lon - 0.0004);
        foreach (double lat in new[] { Lat, Lat + 0.0002 })
        {
            rig.Layer.SetBoat(lat, Lon, 0);
            rig.Socket.Frame(behind);
            rig.Bridge.Settle();
            var boat = Projection.ToWorld(lat, Lon);
            var origin = rig.Bridge.Batches[p.Picture.Value].Origin;
            await Assert.That(origin.X).IsEqualTo(boat.X).Within(1e-12);
            await Assert.That(origin.Y).IsEqualTo(boat.Y).Within(1e-12);
        }

        // Nor does it stand in for a missing fix.
        rig.Layer.SetBoat(null, null, 0);
        rig.Socket.Frame(behind);
        rig.Bridge.Settle();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoFix");
        await Assert.That(rig.Has(p.Picture)).IsFalse();
    }

    [Test]
    [Arguments(0.0, 30, 10)]
    [Arguments(90.0, -10, 30)]
    [Arguments(180.0, -30, -10)]
    [Arguments(270.0, 10, -30)]
    public async Task The_Picture_Is_On_The_Antenna_Turned_With_The_Boat(double headingDeg, double north, double east)
    {
        // 30 m forward of the GPS and 10 m to starboard.
        var rig = new Rig();
        var p = await rig.Start();
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(30, 10));
        rig.Layer.SetBoat(Lat, Lon, headingDeg * Math.PI / 180);
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        await AssertCentre(rig, p, north, east);
    }

    [Test]
    public async Task An_Offset_Known_Before_The_First_Fix_Places_The_Picture_With_It()
    {
        var rig = new Rig();
        var p = await rig.Start(fix: false);
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(30, 10));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsFalse();

        rig.Layer.SetBoat(Lat, Lon, 0);
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        await AssertCentre(rig, p, 30, 10);
    }

    [Test]
    public async Task An_Offset_Learnt_As_The_First_Heading_Arrives_Is_Turned_By_It()
    {
        var rig = new Rig();
        rig.Layer.SetBoat(Lat, Lon, null);
        var p = await rig.Start(fix: false);
        rig.Bridge.Settle();

        // Both before the next frame.
        rig.Layer.SetBoat(Lat, Lon, Math.PI / 2);
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(30, 0));
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        await AssertCentre(rig, p, 0, 30);
    }

    [Test]
    public async Task The_Antenna_Swings_With_The_Heading_Alone_And_Keeps_The_Last_One()
    {
        var rig = new Rig();
        rig.Layer.SetBoat(Lat, Lon, 0);
        await rig.Layer.StartOverlayAsync(new RadarOverlayStartConfig("r1", Url, Spokes, SpokeLength, Range, null, 0.75,
            AntennaOffset: new(30, 0)));
        rig.Socket.Open();
        var p = rig.Picture;
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        await AssertCentre(rig, p, 30, 0);

        // No spoke and no new fix: the heading alone asks for the frame.
        rig.Layer.SetBoat(Lat, Lon, Math.PI / 2);
        rig.Bridge.Settle();
        await AssertCentre(rig, p, 0, 30);

        rig.Layer.SetBoat(Lat, Lon, null);
        rig.Bridge.Settle();
        await AssertCentre(rig, p, 0, 30);
    }

    [Test]
    public async Task Without_An_Own_Heading_The_Spokes_Bearings_Turn_The_Antenna()
    {
        var rig = new Rig();
        rig.Layer.SetBoat(Lat, Lon, null);
        var p = await rig.Start(fix: false);
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(30, 0));
        // Dead ahead, bearing a quarter turn: the boat heads east.
        rig.Socket.Frame(RadarFrames.Encode(
            new TestSpoke(0, Range, RadarFrames.Cells(SpokeLength, (100, 10)), Bearing: Spokes / 4)));
        rig.Bridge.Settle();

        await AssertCentre(rig, p, 0, 30);
        // The echoes of the spokes that told are about the antenna too.
        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon + MetresEast(30), 1, 0))).IsEqualTo((byte)10);
    }

    [Test]
    public async Task A_Frame_That_Does_Not_Decode_Does_Not_Turn_The_Antenna_Back()
    {
        var rig = new Rig();
        rig.Layer.SetBoat(Lat, Lon, null);
        var p = await rig.Start(fix: false);
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(30, 0));
        rig.Socket.Frame(RadarFrames.Encode(
            new TestSpoke(0, Range, RadarFrames.Cells(SpokeLength, (100, 10)), Bearing: Spokes / 4)));
        // The own heading is back: north. Then half a spoke arrives.
        rig.Layer.SetBoat(Lat, Lon, 0);
        rig.Socket.Frame(Spoke(0)[..20]);
        rig.Bridge.Settle();

        await AssertCentre(rig, p, 30, 0);
    }

    [Test]
    [Arguments(4)]
    [Arguments(1)]    // under two cells, still more than the half a zoom-in would show
    public async Task A_Swing_Unseen_When_Zoomed_Out_Still_Puts_New_Echoes_In_Their_Place(int cells)
    {
        double forward = (double)cells * Range / Cells;
        var rig = new Rig();
        var p = await rig.Start();
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(forward, 0));
        rig.Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 3, 0);
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        rig.Layer.SetBoat(Lat, Lon, Math.PI / 2);
        rig.Socket.Frame(Spoke(0, value: 12));
        rig.Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 14, 0);
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon + cells * LonPerCell, 1, 0))).IsEqualTo((byte)12);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task While_The_Antenna_Swings_The_Echoes_Stay_And_The_New_Ones_Are_About_Its_New_Place(bool ownHeading)
    {
        // By the own heading, whatever the bearings say, or without one by theirs.
        byte[] Ahead(byte value, uint heading) => RadarFrames.Encode(
            new TestSpoke(0, Range, RadarFrames.Cells(SpokeLength, (100, value)), Bearing: ownHeading ? Spokes / 2 : heading));
        // Four cells forward of the GPS.
        double forward = 4.0 * Range / Cells;
        var rig = new Rig();
        var p = await rig.Start();
        if (!ownHeading) rig.Layer.SetBoat(Lat, Lon, null);
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(forward, 0));
        rig.Socket.Frame(Ahead(10, 0));
        rig.Bridge.Settle();
        var north = EchoPlace(Lat + 4 * DegreesPerCell, Lon, 0, 1);
        await Assert.That(rig.EchoAt(p, north)).IsEqualTo((byte)10);

        // The boat turns east on the spot; dead ahead is east now.
        if (ownHeading) rig.Layer.SetBoat(Lat, Lon, Math.PI / 2);
        rig.Socket.Frame(Ahead(12, Spokes / 4));
        rig.Bridge.Settle();

        await Assert.That(rig.EchoAt(p, north)).IsEqualTo((byte)10);
        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon + 4 * LonPerCell, 1, 0))).IsEqualTo((byte)12);
    }

    [Test]
    public async Task A_Corrected_Offset_Takes_The_Painted_Echoes_Along_Without_A_New_Spoke()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(0, 4.0 * Range / Cells));
        rig.Bridge.Settle();

        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon + 4 * LonPerCell, 0, 1))).IsEqualTo((byte)10);
        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon, 0, 1))).IsEqualTo((byte)0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]    // the fix went before the swing
    public async Task A_Correction_Right_After_A_Swing_Does_Not_Drag_The_Echoes_Along_With_It(bool fix)
    {
        double cell = (double)Range / Cells;
        var rig = new Rig();
        var p = await rig.Start();
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(8 * cell, 0));
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        // A quarter turn and a hair of a correction, before the same frame.
        rig.Layer.SetBoat(fix ? Lat : null, fix ? Lon : null, Math.PI / 2);
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(8.01 * cell, 0));
        rig.Bridge.Settle();

        await Assert.That(rig.EchoAt(p, EchoPlace(Lat + 8 * DegreesPerCell, Lon, 0, 1))).IsEqualTo((byte)10);
    }

    [Test]
    public async Task A_Correction_Right_After_A_Move_Does_Not_Drag_The_Echoes_Along_With_The_Boat()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        // Eight cells north and an offset of four east, before the same frame.
        rig.Layer.SetBoat(Lat + 8 * DegreesPerCell, Lon, 0);
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(0, 4.0 * Range / Cells));
        rig.Bridge.Settle();

        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon + 4 * LonPerCell, 0, 1))).IsEqualTo((byte)10);
    }

    [Test]
    public async Task An_Offset_Learnt_Late_Is_Turned_By_The_Heading_The_Echoes_Were_Painted_At()
    {
        var rig = new Rig();
        var p = await rig.Start();
        // Placed heading north, then turned east before the echo.
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        rig.Layer.SetBoat(Lat, Lon, Math.PI / 2);
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(4.0 * Range / Cells, 0));
        rig.Bridge.Settle();

        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon + 4 * LonPerCell, 1, 0))).IsEqualTo((byte)10);
    }

    [Test]
    public async Task A_Correction_After_A_Swing_Too_Small_To_See_Is_Turned_By_It()
    {
        // A metre off the GPS: a quarter turn stays under the tolerance.
        var rig = new Rig();
        var p = await rig.Start();
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(1, 0));
        rig.Bridge.Settle();
        rig.Layer.SetBoat(Lat, Lon, Math.PI / 2);
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(4.0 * Range / Cells, 0));
        rig.Bridge.Settle();

        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon + 4 * LonPerCell, 1, 0))).IsEqualTo((byte)10);
    }

    [Test]
    public async Task A_Compass_That_Is_Never_Still_Re_Places_Nothing_Until_The_Swing_Shows()
    {
        var rig = new Rig();
        var p = await rig.Start();
        await rig.Layer.UpdateAntennaOffsetAsync("r1", new(3, 0));
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        int labels = p.LabelVersion;

        for (int k = 1; k <= 10; k++)
        {
            rig.Layer.SetBoat(Lat, Lon, k % 2 * 0.0005);
            rig.Bridge.Settle();
        }
        await Assert.That(p.LabelVersion).IsEqualTo(labels);
        // A spoke during a swing nobody sees is painted as ever.
        rig.Layer.SetBoat(Lat, Lon, 0.0005);
        rig.Socket.Frame(Spoke(1));
        await Assert.That((rig.States[^1], p.Image.Row(0)[25])).IsEqualTo(("r1 Live", (byte)10));
        rig.Bridge.Settle();

        // Steps as small, all one way: about 3 m, some half a pixel, by the end.
        for (int k = 1; k <= 3142; k++)
        {
            rig.Layer.SetBoat(Lat, Lon, k * 0.0005);
            if (k % 50 == 0) rig.Bridge.Settle();
        }
        rig.Bridge.Settle();
        await Assert.That(p.LabelVersion).IsGreaterThan(labels);
    }

    // A degree on the sphere of 6 371 km.
    private const double MetresPerDegree = 6_371_000.0 * Math.PI / 180;

    private static double MetresEast(double metres) => metres / (MetresPerDegree * Math.Cos(Lat * Math.PI / 180));

    // The picture's centre lies so many metres north and east of the fix.
    private static async Task AssertCentre(Rig rig, RadarPicture p, double north, double east)
    {
        var want = Projection.ToWorld(Lat + north / MetresPerDegree, Lon + east / (MetresPerDegree * Math.Cos(Lat * Math.PI / 180)));
        var origin = rig.Bridge.Batches[p.Picture.Value].Origin;
        await Assert.That(origin.X).IsEqualTo(want.X).Within(1e-12);
        await Assert.That(origin.Y).IsEqualTo(want.Y).Within(1e-12);
        await Assert.That(rig.Bridge.Batches[p.Rings.Value].Origin).IsEqualTo(origin);
    }

    // --- True motion: an echo stays where it was when its spoke came in -------------------------

    private const double DegreesPerCell = Range / MetresPerDegree / Cells;
    private static readonly double LonPerCell = DegreesPerCell / Math.Cos(Lat * Math.PI / 180);

    // Where a 64-cell picture painted at (lat, lon) has the middle of its
    // cell 25 in a direction: where Spoke()'s echo lies.
    private static WorldPoint EchoPlace(double lat, double lon, int east, int north) =>
        Projection.ToWorld(lat + north * 25.5 * DegreesPerCell, lon + east * 25.5 * LonPerCell);

    [Test]
    public async Task Under_Way_The_Echoes_Stay_Over_The_Ground_And_The_New_Ones_Are_About_The_New_Place()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Socket.Frame(Spoke(128, value: 12));
        rig.Bridge.Settle();
        var north = EchoPlace(Lat, Lon, 0, 1);
        var east = EchoPlace(Lat, Lon, 1, 0);

        // 12 cells to the north-west in steps far below a cell.
        const int steps = 400;
        double lat = Lat, lon = Lon;
        for (int k = 1; k <= steps; k++)
        {
            lat = Lat + 12 * DegreesPerCell * k / steps;
            lon = Lon - 12 * LonPerCell * k / steps;
            rig.Layer.SetBoat(lat, lon, 0);
            if (k % 7 == 0) rig.Bridge.Settle();
        }
        rig.Bridge.Settle();
        await Assert.That((rig.EchoAt(p, north), rig.EchoAt(p, east))).IsEqualTo(((byte)10, (byte)12));
        await Assert.That(rig.EchoAt(p, EchoPlace(lat, lon, 0, 1))).IsEqualTo((byte)0);
        await Assert.That(rig.EchoAt(p, EchoPlace(lat, lon, 1, 0))).IsEqualTo((byte)0);

        // The next sweep's spoke replaces its last one, from where the boat is.
        rig.Socket.Frame(Spoke(0, value: 14));
        rig.Bridge.Settle();
        await Assert.That(rig.EchoAt(p, EchoPlace(lat, lon, 0, 1))).IsEqualTo((byte)14);
        await Assert.That(rig.EchoAt(p, north)).IsEqualTo((byte)0);
        await Assert.That(rig.EchoAt(p, east)).IsEqualTo((byte)12);
    }

    [Test]
    public async Task Left_Behind_Echoes_Are_Trimmed_And_Read_From_Their_Part_As_The_Others()
    {
        // Four parts, a quarter turn of trim: spoke 0's echo lies east.
        var rig = new Rig(maxTextureSize: 2048);
        var p = await rig.Start(spokes: 8192);
        rig.Layer.SetRadarBearingCorrection(90);
        // Five spokes an echo: one is thinner here than the origins' steps.
        for (uint k = 0; k < 5; k++)
        {
            rig.Socket.Frame(Spoke((8190 + k) % 8192));
            rig.Socket.Frame(Spoke(6142 + k, value: 12));
        }
        double cell = Range / MetresPerDegree / p.Image.CellsPerSpoke;
        WorldPoint At(double eastCells, double northCells) => Projection.ToWorld(Lat + northCells * cell,
            Lon + eastCells * cell / Math.Cos(Lat * Math.PI / 180));
        double echo = 100 * p.Image.CellsPerSpoke / SpokeLength + 0.5;

        rig.Layer.SetBoat(Lat + 9 * cell, Lon, 0);
        rig.Bridge.Settle();
        await Assert.That((rig.EchoAt(p, At(echo, 0)), rig.EchoAt(p, At(0, echo)))).IsEqualTo(((byte)10, (byte)12));
    }

    [Test]
    public async Task A_Spoke_Left_A_Whole_Range_Behind_Is_Gone_And_The_Square_Is_The_Ranges_Again()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(256));
        rig.Layer.SetBoat(Lat + 63 * DegreesPerCell, Lon, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon, 0, -1))).IsEqualTo((byte)10);

        rig.Layer.SetBoat(Lat + 65 * DegreesPerCell, Lon, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Texture(p.Textures.Parts[0]).Bytes.AsSpan().ContainsAnyExcept((byte)0)).IsFalse();
        await Assert.That(rig.Record(p)[RadarRecord.Extent]).IsEqualTo((float)Cells);
    }

    [Test]
    public async Task A_New_Range_Under_Way_Starts_About_The_Boat()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        double lat = Lat + 10 * DegreesPerCell;
        rig.Layer.SetBoat(lat, Lon, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Record(p)[RadarRecord.Extent]).IsGreaterThan(Cells);

        rig.Socket.Frame(Spoke(128, range: 2 * Range));
        rig.Bridge.Settle();

        await Assert.That(rig.Record(p)[RadarRecord.Extent]).IsEqualTo((float)Cells);
        await Assert.That(rig.EchoAt(p, Projection.ToWorld(lat, Lon + 2 * 25.5 * LonPerCell))).IsEqualTo((byte)10);
        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon, 0, 1))).IsEqualTo((byte)0);
    }

    [Test]
    public async Task Echoes_Kept_Through_A_Missing_Fix_Are_Still_In_Their_Place_When_It_Is_Back_Elsewhere()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Layer.SetBoat(null, null, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon, 0, 1))).IsEqualTo((byte)10);

        rig.Layer.SetBoat(Lat + 10 * DegreesPerCell, Lon, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.EchoAt(p, EchoPlace(Lat, Lon, 0, 1))).IsEqualTo((byte)10);
    }

    [Test]
    public async Task Over_The_Antimeridian_The_Echoes_Stay_Too()
    {
        var rig = new Rig();
        rig.Host.Camera.JumpTo(Projection.ToWorld(Lat, 180), 14, 0);
        rig.Layer.SetBoat(Lat, 180 - 3 * LonPerCell, 0);
        var p = await rig.Start(fix: false);
        rig.Socket.Frame(Spoke(0));
        rig.Layer.SetBoat(Lat, -180 + 3 * LonPerCell, 0);
        rig.Bridge.Settle();

        // Six cells west of the boat, in the copy of the world it is drawn in.
        var batch = rig.Bridge.Batches[p.Picture.Value];
        var place = EchoPlace(Lat, 0, 0, 1);
        double sixCells = Projection.ToWorld(Lat, 6 * LonPerCell).X - Projection.ToWorld(Lat, 0).X;
        await Assert.That(rig.EchoAt(p, new WorldPoint(batch.Origin.X - sixCells, place.Y))).IsEqualTo((byte)10);
    }

    // --- The stream's closes ----------------------------------------------------------------

    [Test]
    public async Task A_1008_After_Spokes_Keeps_The_Picture_And_Reopens_At_Once_A_1011_Clears_It_And_Retries_In_3_s()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        rig.Socket.CloseFromServer(1008, "Client cannot keep up with data rate");
        rig.Bridge.Settle();
        await Assert.That(p.Image.Row(0)[25]).IsEqualTo((byte)10);
        await Assert.That(rig.Has(p.Picture)).IsTrue();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");
        rig.Time.Advance(TimeSpan.FromMilliseconds(499));
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        rig.Socket.Open();
        rig.Socket.Frame(Spoke(1));

        rig.Socket.CloseFromServer(1011, "server error");
        rig.Bridge.Settle();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Closed");
        await Assert.That(p.Image.Cells.ContainsAnyExcept((byte)0)).IsFalse();
        await Assert.That(rig.Texture(p.Textures.Parts[0]).Bytes.Any(x => x != 0)).IsFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(2999));
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(3);
        // The reconnect reports connecting (the manager keeps NO DATA up
        // until spokes flow again).
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Connecting");
    }

    [Test]
    public async Task A_Handshake_The_Server_Refuses_Reports_Closed_And_Retries_In_3_s()
    {
        // A 401 on the upgrade (or a dead link) is a 1006 before any open.
        var rig = new Rig();
        rig.Layer.SetBoat(Lat, Lon, 0);
        await rig.Layer.StartOverlayAsync(new RadarOverlayStartConfig("r1", Url, Spokes, SpokeLength, Range, null, 0.75));
        rig.Socket.CloseFromServer(1006);
        await Assert.That(rig.States).IsEquivalentTo(new[] { "r1 Connecting", "r1 Closed" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        rig.Time.Advance(TimeSpan.FromMilliseconds(3000));
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Silent_Stream_Goes_Stale_In_5_s_And_Its_Picture_Leaves_The_Gpu()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        rig.Time.Advance(TimeSpan.FromMilliseconds(5000));
        rig.Bridge.Settle();

        await Assert.That(rig.States[^1]).IsEqualTo("r1 Stale");
        await Assert.That(rig.Texture(p.Textures.Parts[0]).Bytes.Any(x => x != 0)).IsFalse();
    }

    // --- The GPU's limits and its context -----------------------------------------------------

    [Test]
    public async Task On_A_2048_Px_Gpu_An_8192_Spoke_Picture_Is_Four_Parts_Each_Row_In_Its_Part()
    {
        var rig = new Rig(maxTextureSize: 2048);
        var p = await rig.Start(spokes: 8192, length: 64);
        rig.Socket.Frame(Spoke(5000, cell: 40, length: 64));
        rig.Bridge.Settle();

        await Assert.That(p.Textures.Parts.Length).IsEqualTo(4);
        foreach (var part in p.Textures.Parts.ToArray()) await Assert.That(rig.Texture(part).Height).IsEqualTo(2048);
        // Row 5000 is row 904 of part 2; cell 40 of 64 is picture cell 10 of 16.
        var third = rig.Texture(p.Textures.Parts[2]);
        await Assert.That(third.Bytes[904 * 16 + 10]).IsEqualTo((byte)10);
        for (int k = 0; k < 4; k++) await Assert.That(rig.Int(p, RadarRecord.Part0 + k)).IsEqualTo(p.Textures.Parts[k].Id);
        await Assert.That(rig.Record(p)[RadarRecord.RowsPerPart]).IsEqualTo(2048f);

        // A run across a part's edge goes as two uploads, each in its part.
        rig.Socket.Frame(RadarFrames.Encode(
            new TestSpoke(2047, Range, RadarFrames.Cells(64, (8, 10))),
            new TestSpoke(2048, Range, RadarFrames.Cells(64, (8, 10)))));
        rig.Bridge.Settle();
        await Assert.That(rig.Texture(p.Textures.Parts[0]).Uploads[^1]).IsEqualTo((2047, 1));
        await Assert.That(rig.Texture(p.Textures.Parts[1]).Uploads[^1]).IsEqualTo((0, 1));
    }

    [Test]
    public async Task On_A_4096_Px_Gpu_It_Is_Two_Parts_And_A_Gpu_That_Cannot_Hold_It_Is_A_Start_Failure()
    {
        var two = new Rig(maxTextureSize: 4096);
        var p = await two.Start(spokes: 8192, length: 64);
        two.Socket.Frame(Spoke(10, cell: 20, length: 64));
        two.Bridge.Settle();
        await Assert.That(p.Textures.Parts.Length).IsEqualTo(2);

        // Below WebGL2's own minimum: the manager's start failure (one
        // toast), never TRANSMIT over an empty chart.
        var none = new Rig(maxTextureSize: 1024);
        none.Layer.SetBoat(Lat, Lon, 0);
        await Assert.That(async () => await none.Layer.StartOverlayAsync(new RadarOverlayStartConfig("r1", Url, 8192, 64, Range, null, 0.75)))
            .Throws<RadarOverlayException>();
        await Assert.That(none.Layer.Pictures.Count).IsEqualTo(0);
        await Assert.That(none.Transport.Opened.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Textures_The_Gpu_Will_Not_Make_Take_The_Picture_Off_The_Chart_And_Report_No_Gpu_Until_It_Does()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsTrue();

        // A restore on a GPU with no room for the cells (out of memory).
        rig.Bridge.LoseContext();
        rig.Bridge.MaxTextureSizePx = 4096;
        rig.Bridge.RestoreContext();
        rig.Bridge.RefuseR8Textures = true;
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsFalse();
        await Assert.That(rig.Has(p.Rings)).IsFalse();
        await Assert.That(((ILabelSource)rig.Layer).LabelCandidates.Length).IsEqualTo(0);
        rig.Socket.Frame(Spoke(1));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoGpu");

        // Room again: the whole current picture, then live.
        rig.Bridge.RefuseR8Textures = false;
        rig.Socket.Frame(Spoke(2));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsTrue();
        var cells = rig.Texture(p.Textures.Parts[0]);
        await Assert.That(cells.Bytes[1 * Cells + 25]).IsEqualTo((byte)10);
        rig.Socket.Frame(Spoke(3));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");
    }

    [Test]
    public async Task A_Context_Restore_Makes_The_Textures_Again_And_Uploads_The_Picture_Kept_In_CSharp()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        int lutId = p.Textures.Lut!.Id, partId = p.Textures.Parts[0].Id;
        int states = rig.States.Count;

        // The layer brings the picture back itself.
        rig.Bridge.LoseContext();
        // Spokes while lost still paint the C# picture.
        rig.Socket.Frame(Spoke(9));
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.CreatedTextures.ContainsKey(lutId)).IsTrue();
        var cells = rig.Bridge.CreatedTextures[partId];
        await Assert.That(cells.Uploads[^1]).IsEqualTo((0, Spokes));
        await Assert.That(cells.Bytes[25]).IsEqualTo((byte)10);
        await Assert.That(cells.Bytes[9 * Cells + 25]).IsEqualTo((byte)10);
        await Assert.That(rig.Bridge.CreatedTextures[lutId].Bytes[43]).IsEqualTo((byte)0xff);
        await Assert.That(rig.Has(p.Picture)).IsTrue();
        // The stream ran on through it: the same socket, no state change.
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        await Assert.That(rig.Socket.Closed).IsFalse();
        await Assert.That(rig.States.Count).IsEqualTo(states);
    }

    [Test]
    public async Task A_Restore_Under_Another_Texture_Limit_Splits_The_Picture_For_It_And_Back()
    {
        var rig = new Rig(maxTextureSize: 8192);
        var p = await rig.Start(spokes: 8192, length: 64);
        rig.Socket.Frame(Spoke(5000, cell: 20, length: 64));
        rig.Bridge.Settle();
        await Assert.That(p.Textures.Parts.Length).IsEqualTo(1);

        foreach (var (limit, parts) in new[] { (2048, 4), (4096, 2), (8192, 1) })
        {
            rig.Bridge.LoseContext();
            rig.Bridge.MaxTextureSizePx = limit;
            rig.Bridge.RestoreContext();
            rig.Bridge.Settle();

            await Assert.That(p.Textures.Parts.Length).IsEqualTo(parts);
            // Nothing of the split before is left (the parts, the colour table
            // and the origins are this one's), and the record names this one.
            await Assert.That(rig.Bridge.CreatedTextures.Count).IsEqualTo(parts + 2);
            for (int k = 0; k < RadarRecord.MaxParts; k++)
                await Assert.That(rig.Int(p, RadarRecord.Part0 + k)).IsEqualTo(k < parts ? p.Textures.Parts[k].Id : 0);
            int rows = 8192 / parts;
            await Assert.That(rig.Record(p)[RadarRecord.RowsPerPart]).IsEqualTo((float)rows);
            var cells = rig.Texture(p.Textures.Parts[5000 / rows]);
            await Assert.That(cells.Bytes[5000 % rows * p.Image.CellsPerSpoke + 20 * p.Image.CellsPerSpoke / 64]).IsEqualTo((byte)10);
        }

        rig.Socket.Frame(Spoke(5001, cell: 20, length: 64));
        await Assert.That(rig.States).DoesNotContain("r1 NoGpu");
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");
    }

    [Test]
    public async Task A_Restore_On_A_Gpu_The_Picture_Does_Not_Fit_Takes_It_Off_And_Says_No_Gpu_Until_One_It_Fits()
    {
        var rig = new Rig();
        var p = await rig.Start(spokes: 8192, length: 64);
        rig.Socket.Frame(Spoke(10, cell: 20, length: 64));
        rig.Bridge.Settle();

        rig.Bridge.LoseContext();
        rig.Bridge.MaxTextureSizePx = 1024;
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsFalse();
        await Assert.That(rig.Has(p.Rings)).IsFalse();
        rig.Socket.Frame(Spoke(11, cell: 20, length: 64));
        rig.Bridge.Settle();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoGpu");

        rig.Bridge.LoseContext();
        rig.Bridge.MaxTextureSizePx = 4096;
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsTrue();
        rig.Socket.Frame(Spoke(12, cell: 20, length: 64));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");
    }

    // --- Settings ----------------------------------------------------------------------------

    [Test]
    public async Task The_Trim_Turns_The_Whole_Picture_By_Whole_Spokes_And_The_Filter_Is_A_New_Table()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0, value: 2));
        rig.Bridge.Settle();
        int cellUploads = rig.Texture(p.Textures.Parts[0]).Uploads.Count;

        rig.Layer.SetRadarBearingCorrection(-1.3);
        rig.Bridge.Settle();
        await Assert.That(rig.Record(p)[RadarRecord.TrimSpokes]).IsEqualTo((float)RadarSpokeMath.BearingTrimSpokes(-1.3, Spokes));
        await Assert.That(rig.Texture(p.Textures.Parts[0]).Uploads.Count).IsEqualTo(cellUploads);

        // Byte 2 is a weak return: the filter hides it through the table at
        // once; the stored cell stays.
        var lut = rig.Texture(p.Textures.Lut!);
        await Assert.That(lut.Bytes[2 * 4 + 3]).IsEqualTo((byte)0xff);
        long drawn = rig.Host.DrawCount;
        rig.Layer.SetRadarClutterFilter(true);
        rig.Bridge.Settle();
        await Assert.That(lut.Bytes[2 * 4 + 3]).IsEqualTo((byte)0);
        // No record changed: the new table alone has the chart drawn again.
        await Assert.That(rig.Host.DrawCount).IsGreaterThan(drawn);
        await Assert.That(p.Image.Row(0)[25]).IsEqualTo((byte)2);
    }

    [Test]
    public async Task The_Picture_Reaches_As_Far_North_As_The_Outer_Ring()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        var picture = rig.Bridge.Batches[p.Picture.Value];
        var rings = rig.Bridge.Batches[p.Rings.Value];
        double outerTop = rings.Origin.Y + rings.Records[^LineRecord.Floats..][LineRecord.Y1];
        await Assert.That(picture.Origin.Y + picture.Records[RadarRecord.Y0]).IsEqualTo(outerTop).Within(1e-9);
    }

    [Test]
    public async Task The_Rings_Have_A_Label_On_Each_North_Edge_And_The_Settings_Redraw_Them()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        var rings = rig.Bridge.Batches[p.Rings.Value];
        await Assert.That((rings.Kind, rings.Slot)).IsEqualTo((BatchKind.Lines, SceneSlot.Routes));
        await Assert.That(rings.Records.Length).IsEqualTo(4 * RadarRings.Segments * LineRecord.Floats);
        // Inner: 1 px dashed 4 5 at 0.4; outer: 2 px solid at 0.9.
        var first = rings.Records.AsSpan(0, LineRecord.Floats).ToArray();
        var last = rings.Records.AsSpan(rings.Records.Length - LineRecord.Floats).ToArray();
        await Assert.That((first[LineRecord.Width], first[LineRecord.Dash], first[LineRecord.Gap])).IsEqualTo((1f, 4f, 5f));
        await Assert.That((last[LineRecord.Width], last[LineRecord.Dash])).IsEqualTo((2f, 0f));
        // A ring's shape: the outer ring's top is the projected point the
        // range due north on the sphere (R 6 371 km), its bottom due
        // south, its middle half way between.
        double latR = Range / 6_371_000.0 * 180 / Math.PI;
        var centre = Projection.ToWorld(Lat, Lon);
        double top = Projection.ToWorld(Lat + latR, Lon).Y, bottom = Projection.ToWorld(Lat - latR, Lon).Y;
        await Assert.That(rings.Origin.Y + last[LineRecord.Y1]).IsEqualTo(top).Within(1e-9);
        var half = rings.Records.AsSpan((4 * RadarRings.Segments - RadarRings.Segments / 2) * LineRecord.Floats).ToArray();
        await Assert.That(rings.Origin.Y + half[LineRecord.Y0]).IsEqualTo(bottom).Within(1e-9);
        await Assert.That(rings.Origin.X).IsEqualTo(centre.X).Within(1e-12);

        ILabelSource source = rig.Layer;
        var labels = source.LabelCandidates.ToArray();
        await Assert.That(labels.Select(l => l.Text)).IsEquivalentTo(new[] { "0.25 nm", "0.5 nm", "0.75 nm", "1 nm" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(labels[^1].Look).IsEqualTo(LabelLook.RadarRingActive);
        await Assert.That(labels[0].Look).IsEqualTo(LabelLook.RadarRing);
        await Assert.That(labels[0].Align).IsEqualTo(LabelAlign.Above);
        await Assert.That(source.DangerCount).IsEqualTo(0);
        // Each label sits on its ring's top.
        await Assert.That(labels[^1].Anchor.Y).IsEqualTo(top).Within(1e-9);
        await Assert.That(labels[^1].Anchor.X).IsEqualTo(centre.X).Within(1e-12);
        // And they are drawn.
        await Assert.That(rig.Bridge.LabelSlots.Select(l => l.Text)).Contains("1 nm");
        await Assert.That(rig.Bridge.Batches.Values.Any(b => b.Slot == SceneSlot.Labels && b.Records.Length > 0)).IsTrue();

        rig.Layer.SetUnits(OnaPlotter.Utilities.UnitSystem.Metric);
        rig.Bridge.Settle();
        await Assert.That(source.LabelCandidates.ToArray().Select(l => l.Text)).IsEquivalentTo(new[] { "0.46 km", "0.93 km", "1.4 km", "1.9 km" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);

        rig.Layer.SetRadarRangeRings(true, 2);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Batches[p.Rings.Value].Records.Length).IsEqualTo(2 * RadarRings.Segments * LineRecord.Floats);
        rig.Layer.SetRadarRangeRings(true, 8);
        rig.Bridge.Settle();
        await Assert.That(RingLabels(rig).Length).IsEqualTo(8);
        await Assert.That(RingLabels(rig)[^1]).IsEqualTo("1.9 km");

        rig.Layer.SetRadarRangeRings(false, 8);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsTrue();
        await Assert.That(rig.Has(p.Rings)).IsFalse();
        await Assert.That(source.LabelCandidates.Length).IsEqualTo(0);
    }

    // --- Two radars, stopping, starting twice -------------------------------------------------

    [Test]
    public async Task Dual_Range_Is_Two_Pictures_Each_With_Its_Own_Range_Textures_And_Batches()
    {
        var rig = new Rig();
        var a = await rig.Start("r1A");
        rig.Socket.Frame(Spoke(0, range: 926));
        var b = await rig.Start("r1B");
        rig.Socket.Frame(Spoke(0, range: 5556));
        rig.Bridge.Settle();

        await Assert.That(rig.Layer.Pictures.Count).IsEqualTo(2);
        await Assert.That(a.Textures.Lut!.Id).IsNotEqualTo(b.Textures.Lut!.Id);
        double Width(RadarPicture p) => rig.Record(p)[RadarRecord.X1] - rig.Record(p)[RadarRecord.X0];
        await Assert.That(Width(b) / Width(a)).IsEqualTo(6).Within(1e-4);
        await Assert.That(((ILabelSource)rig.Layer).LabelCandidates.Length).IsEqualTo(8);

        var bKeys = ((ILabelSource)rig.Layer).LabelCandidates.ToArray()[4..].Select(l => l.Key).ToArray();
        int aLut = a.Textures.Lut.Id;

        await rig.Layer.StopOverlayAsync("r1A");
        rig.Bridge.Settle();
        await Assert.That(rig.Has(a.Picture)).IsFalse();
        await Assert.That(rig.Bridge.CreatedTextures.ContainsKey(aLut)).IsFalse();
        await Assert.That(rig.Transport.Opened[0].Closed).IsTrue();
        await Assert.That(rig.Has(b.Picture)).IsTrue();
        // The other picture's labels keep their keys.
        await Assert.That(((ILabelSource)rig.Layer).LabelCandidates.ToArray().Select(l => l.Key)).IsEquivalentTo(bKeys,
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Second_Start_Says_Where_It_Stands_And_A_Bad_Url_Or_Geometry_Is_A_Start_Failure()
    {
        var rig = new Rig();
        await rig.Start();
        rig.Socket.Frame(Spoke(0));
        int states = rig.States.Count;

        await Assert.That(await rig.Layer.StartOverlayAsync(new RadarOverlayStartConfig("r1", Url, Spokes, SpokeLength, Range, null, 0.75))).IsTrue();
        await Assert.That(rig.States.Count).IsEqualTo(states + 1);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        foreach (string url in (string[])["https://boat.local/x", "radars/r2/spokes"])
            await Assert.That(async () => await rig.Layer.StartOverlayAsync(
                new RadarOverlayStartConfig("r2", url, Spokes, SpokeLength, Range, null, 0.75))).Throws<RadarOverlayException>();
        await Assert.That(async () => await rig.Layer.StartOverlayAsync(
            new RadarOverlayStartConfig("r3", Url, 0, SpokeLength, Range, null, 0.75))).Throws<RadarOverlayException>();
        await Assert.That(async () => await rig.Layer.StartOverlayAsync(
            new RadarOverlayStartConfig("r4", Url, 16384, SpokeLength, Range, null, 0.75))).Throws<RadarOverlayException>();
    }

    [Test]
    public async Task Disposed_It_Closes_Every_Socket_And_Frees_Everything()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        rig.Layer.Dispose();
        rig.Bridge.Settle();

        await Assert.That(rig.Socket.Closed).IsTrue();
        await Assert.That(rig.Bridge.CreatedTextures.Count).IsEqualTo(0);
        await Assert.That(rig.Has(p.Picture)).IsFalse();
    }

    // --- Range, settings, the page --------------------------------------------------------------

    [Test]
    public async Task A_Radar_Behind_Https_Sends_Its_Spokes_Over_Wss()
    {
        var rig = new Rig();
        const string url = "wss://boat.local/spokes";

        await Assert.That(await rig.Layer.StartOverlayAsync(new RadarOverlayStartConfig("r1", url, Spokes, SpokeLength, Range, null, 0.75))).IsTrue();
        await Assert.That(rig.Socket.Url.AbsoluteUri).IsEqualTo(url);
    }

    [Test]
    public async Task A_Range_And_An_Offset_For_A_Radar_Not_Shown_Are_Taken_And_Change_Nothing()
    {
        var rig = new Rig();
        await rig.Start();
        rig.Bridge.Settle();

        await Assert.That(await rig.Layer.UpdateRangeAsync("r2", 926)).IsTrue();
        await Assert.That(await rig.Layer.UpdateAntennaOffsetAsync("r2", new(30, 10))).IsTrue();
        // Nor does the offset an antenna has already.
        await Assert.That(await rig.Layer.UpdateAntennaOffsetAsync("r1", default)).IsTrue();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task A_New_Range_Relabels_The_Rings_At_Once_With_The_Boat_Still()
    {
        var rig = new Rig();
        await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        ILabelSource source = rig.Layer;
        long version = source.LabelVersion;

        rig.Socket.Frame(Spoke(0, range: 5556));
        rig.Bridge.Settle();

        await Assert.That(source.LabelVersion).IsNotEqualTo(version);
        await Assert.That(source.LabelCandidates.ToArray().Select(l => l.Text)).IsEquivalentTo(
            new[] { "0.75 nm", "1.5 nm", "2.3 nm", "3 nm" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        double latR = 5556 / 6_371_000.0 * 180 / Math.PI;
        await Assert.That(source.LabelCandidates[^1].Anchor.Y).IsEqualTo(Projection.ToWorld(Lat + latR, Lon).Y).Within(1e-9);

        // The control range alone, before any wire range, too.
        var other = new Rig();
        await other.Start();
        long before = ((ILabelSource)other.Layer).LabelVersion;
        await other.Layer.UpdateRangeAsync("r1", 926);
        other.Bridge.Settle();
        await Assert.That(((ILabelSource)other.Layer).LabelCandidates[^1].Text).IsEqualTo("0.5 nm");
        await Assert.That(((ILabelSource)other.Layer).LabelVersion).IsNotEqualTo(before);
    }

    [Test]
    public async Task An_Overlay_Starts_With_Its_Configs_Wire_Bearing_And_A_Flip_Reaches_Every_Picture()
    {
        var rig = new Rig();
        rig.Layer.SetBoat(Lat, Lon, 0);
        await rig.Layer.StartOverlayAsync(new RadarOverlayStartConfig("r1", Url, Spokes, SpokeLength, Range, null, 0.75,
            UseWireBearing: true));
        var p = rig.Picture;
        await Assert.That(p.Processor.UseWireBearing).IsTrue();
        rig.Layer.SetRadarUseWireBearing(false);
        await Assert.That(p.Processor.UseWireBearing).IsFalse();
    }

    [Test]
    public async Task The_Page_Hidden_Closes_Every_Socket_And_Shown_Reopens()
    {
        var visibility = new FakePageVisibility();
        var rig = new Rig(visibility: visibility);
        await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        var first = rig.Socket;

        visibility.OnHidden!(true);
        await Assert.That(first.Closed).IsTrue();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Closed");
        // Started while hidden: no socket until shown.
        int opened = rig.Transport.Opened.Count;
        await rig.Layer.StartOverlayAsync(new RadarOverlayStartConfig("r2", Url, Spokes, SpokeLength, Range, null, 0.75));
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(opened);

        visibility.OnHidden(false);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(opened + 2);
        rig.Layer.Dispose();
        await Assert.That(visibility.Stopped).IsTrue();
    }

    [Test]
    [Arguments(4, true)]
    [Arguments(5, false)]
    public async Task Shown_Again_The_Last_Picture_Is_On_The_Chart_While_Fresh_But_Never_Live(int hiddenSeconds, bool kept)
    {
        var visibility = new FakePageVisibility();
        var rig = new Rig(visibility: visibility);
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        visibility.OnHidden!(true);
        rig.Time.Advance(TimeSpan.FromSeconds(hiddenSeconds));
        visibility.OnHidden(false);
        // Every reading is stale until fresh data arrives, the fix too.
        rig.Layer.SetBoat(null, null, null);
        rig.Bridge.Settle();

        // What the first frame after the show draws.
        await Assert.That(EchoesOnChart()).IsEqualTo(kept);
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Connecting");

        // No spoke by its fifth second: blank.
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsFalse();
        await Assert.That(rig.Has(p.Rings)).IsFalse();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Stale");

        bool EchoesOnChart() => rig.Has(p.Picture)
            && rig.Texture(p.Textures.Parts[0]).Bytes.AsSpan().ContainsAnyExcept((byte)0);
    }

    [Test]
    public async Task Shown_Again_The_Kept_Picture_Asks_For_Its_Frame_At_Once()
    {
        var visibility = new FakePageVisibility();
        var rig = new Rig(visibility: visibility);
        await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        visibility.OnHidden!(true);
        rig.Bridge.Settle();

        visibility.OnHidden(false);

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task Shown_Again_And_Live_The_Old_Echoes_Go_At_Their_Fifth_Second_And_The_New_Stay()
    {
        var visibility = new FakePageVisibility();
        var rig = new Rig(visibility: visibility);
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Socket.Frame(Spoke(100));
        rig.Bridge.Settle();
        visibility.OnHidden!(true);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        visibility.OnHidden(false);
        rig.Time.Advance(TimeSpan.FromSeconds(2));
        rig.Socket.Frame(Spoke(100));
        rig.Bridge.Settle();
        byte Echo(int row) => rig.Texture(p.Textures.Parts[0]).Bytes[row * Cells + 25];
        await Assert.That((Echo(0), Echo(100))).IsEqualTo(((byte)10, (byte)10));

        rig.Time.Advance(TimeSpan.FromSeconds(2));
        rig.Bridge.Settle();

        await Assert.That((Echo(0), Echo(100))).IsEqualTo(((byte)0, (byte)10));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");
    }

    [Test]
    public async Task Shown_Again_A_Radar_Whose_Socket_Fails_Leaves_No_Other_Ones_Old_Picture()
    {
        var visibility = new FakePageVisibility();
        var rig = new Rig(visibility: visibility);
        await rig.Start("r1");
        var second = await rig.Start("r2");
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        visibility.OnHidden!(true);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        rig.Transport.Broken = new Uri(Url);

        visibility.OnHidden(false);
        rig.Bridge.Settle();

        await Assert.That(rig.Texture(second.Textures.Parts[0]).Bytes.AsSpan().ContainsAnyExcept((byte)0)).IsFalse();
        await Assert.That(rig.States[^1]).IsEqualTo("r2 Connecting");
    }

    [Test]
    public async Task Panning_Writes_Nothing_Of_The_Radar_And_A_Turn_Neither()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        rig.Bridge.ClearLog();

        rig.Host.MoveCamera(static (cam, _) => cam.PanByScreen(40, -25), 0);
        rig.Bridge.Settle();
        rig.Host.MoveCamera(static (cam, _) => cam.SetBearing(120), 0);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Log).DoesNotContain($"upload {p.Picture.Value}");
        await Assert.That(rig.Bridge.Log).DoesNotContain($"upload {p.Rings.Value}");
    }

    // --- The textures, sampled as the shader samples them ---------------------------------------

    [Test]
    [Arguments(4096, 512)]     // one part
    [Arguments(2048, 8192)]    // four parts
    public async Task Sampled_From_The_Gpus_Textures_With_The_Records_Uniforms_The_Picture_Is_The_Images(int maxTexture, int spokes)
    {
        var rig = new Rig(maxTextureSize: maxTexture);
        var p = await rig.Start(spokes: spokes, length: 256);
        rig.Layer.SetRadarBearingCorrection(-3);
        var random = new Random(12);
        const int frames = 40;
        int perFrame = Math.Max(8, spokes / 64);
        for (int f = 0; f < frames; f++)
        {
            var batch = new List<TestSpoke>();
            for (int k = 0; k < perFrame; k++)
            {
                // One sweep round, so no echo ages out.
                uint angle = (uint)((f * perFrame + k) * spokes / (frames * perFrame));
                batch.Add(new TestSpoke(angle, Range, RadarFrames.Cells(256, (random.Next(256), (byte)random.Next(1, 16)),
                    (random.Next(256), (byte)random.Next(1, 16)))));
            }
            rig.Socket.Frame(RadarFrames.Encode([.. batch]));
            if (f % 3 == 0) rig.Bridge.Settle();
        }
        rig.Bridge.Settle();

        // The shader's steps over the uploaded bytes: the part and its row,
        // the table texel (premultiplied), times the opacity.
        var r = rig.Record(p);
        int n = (int)r[RadarRecord.Spokes], cells = (int)r[RadarRecord.Cells], rows = (int)r[RadarRecord.RowsPerPart];
        int trim = (int)r[RadarRecord.TrimSpokes];
        var lut = rig.Bridge.CreatedTextures[rig.Int(p, RadarRecord.Lut)].Bytes;
        var parts = Enumerable.Range(0, RadarRecord.MaxParts).Select(k => rig.Int(p, RadarRecord.Part0 + k))
            .TakeWhile(id => id != 0).Select(id => rig.Bridge.CreatedTextures[id].Bytes).ToArray();
        await Assert.That(parts.Length).IsEqualTo((spokes + maxTexture - 1) / maxTexture);
        var origins = rig.Bridge.CreatedTextures[rig.Int(p, RadarRecord.Origins)].Bytes;
        await Assert.That(r[RadarRecord.Extent]).IsEqualTo((float)cells);
        var expected = new uint[4 * cells * cells];
        new RadarPolarSampler(p.Image, trim).Sample(expected);
        int side = 2 * cells, compared = 0;
        for (int y = 0; y < side; y++)
        {
            for (int x = 0; x < side; x++)
            {
                int cell = RadarPolarSampler.CellAt(origins, n, cells, trim, x + 0.5 - cells, y + 0.5 - cells);
                if (cell < 0) continue;
                byte b = parts[cell / (rows * cells)][cell % (rows * cells)];
                uint word = expected[y * side + x];
                uint a = word >> 24;
                // The image's colour, premultiplied as the table holds it.
                var want = new[] { (byte)(((word & 0xFF) * a + 127) / 255), (byte)((((word >> 8) & 0xFF) * a + 127) / 255),
                    (byte)((((word >> 16) & 0xFF) * a + 127) / 255), (byte)a };
                var got = lut.AsSpan(b * 4, 4).ToArray();
                if (!got.SequenceEqual(want)) throw new InvalidOperationException($"pixel {x},{y}: {string.Join(",", got)} not {string.Join(",", want)}");
                if (a != 0) compared++;
            }
        }
        await Assert.That(compared).IsGreaterThan(100);
        await Assert.That(r[RadarRecord.Opacity]).IsEqualTo(0.75f);
    }

    // --- The GPU's refusals, failures and world copies -----------------------------------------

    [Test]
    public async Task Without_A_Fix_It_Says_No_Fix_Even_While_The_Gpu_Has_No_Room()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Bridge.RefuseR8Textures = true;
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(1));
        rig.Bridge.Settle();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoGpu");

        rig.Layer.SetBoat(null, null, 0);
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(2));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoFix");
    }

    [Test]
    public async Task One_Refused_Frame_Is_Not_No_Room_The_Next_Made_Draws_And_Nothing_Spins()
    {
        // The renderer refuses textures as soon as its context goes, a frame
        // before the loss reaches C#: no NO OVERLAY for that.
        var rig = new Rig();
        var p = await rig.Start();
        rig.Bridge.RefuseR8Textures = true;
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.RefuseR8Textures = false;
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(1));
        await Assert.That(rig.States).DoesNotContain("r1 NoGpu");
        await Assert.That(rig.Has(p.Picture)).IsTrue();

        // Refused for good: noGpu, and no frame loop of its own.
        rig.Bridge.RefuseR8Textures = true;
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        // Settle throws for an engine that never comes to rest.
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Socket.Frame(Spoke(2));
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoGpu");
    }

    [Test]
    public async Task Refused_In_Two_Frames_Running_The_Next_Spoke_Says_No_Gpu()
    {
        var rig = new Rig();
        await rig.Start();
        rig.Bridge.RefuseR8Textures = true;
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Frame();
        rig.Bridge.Frame();

        rig.Socket.Frame(Spoke(1));

        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoGpu");
    }

    [Test]
    public async Task Cells_The_Gpu_Makes_Without_The_Colour_Table_Are_No_Picture()
    {
        var rig = new Rig();
        rig.Bridge.RefuseOneRowTextures = true;
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(1));

        await Assert.That(rig.Has(p.Picture)).IsFalse();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoGpu");
    }

    [Test]
    public async Task A_Spoke_Exactly_As_Long_As_The_Gpus_Limit_Fits()
    {
        // 2048 samples a spoke are 512 cells.
        var rig = new Rig(maxTextureSize: 512);
        var p = await rig.Start(length: 2048);
        rig.Socket.Frame(Spoke(0, length: 2048));
        rig.Bridge.Settle();

        await Assert.That((p.Image.CellsPerSpoke, rig.Has(p.Picture))).IsEqualTo((512, true));
    }

    [Test]
    public async Task Started_Before_The_Gpus_Limit_Is_Known_A_Picture_Too_Big_Says_No_Gpu()
    {
        var rig = new Rig();
        rig.Bridge.MaxTextureSizePx = 0;
        var p = await rig.Start(spokes: 8192, length: 64);
        rig.Bridge.MaxTextureSizePx = 1024;
        rig.Socket.Frame(Spoke(10, cell: 20, length: 64));
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(11, cell: 20, length: 64));
        rig.Bridge.Settle();

        await Assert.That(rig.States[^1]).IsEqualTo("r1 NoGpu");
        await Assert.That(rig.Has(p.Picture)).IsFalse();
        await Assert.That(rig.Bridge.CreatedTextures.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Picture_Waits_For_The_Gpus_Limit_Without_Saying_No_Room()
    {
        var rig = new Rig();
        rig.Bridge.MaxTextureSizePx = 0;
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(10));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsFalse();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");

        rig.Bridge.MaxTextureSizePx = 4096;
        rig.Socket.Frame(Spoke(11));
        rig.Bridge.Settle();
        await Assert.That(rig.Has(p.Picture)).IsTrue();
        await Assert.That(rig.States).DoesNotContain("r1 NoGpu");
    }

    [Test]
    public async Task Started_While_The_Context_Is_Lost_The_Restored_Gpus_Limit_Decides()
    {
        var rig = new Rig(maxTextureSize: 1024);
        rig.Bridge.LoseContext();
        var p = await rig.Start(spokes: 8192, length: 64);
        rig.Bridge.MaxTextureSizePx = 4096;
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();
        rig.Socket.Frame(Spoke(10, cell: 20, length: 64));
        rig.Bridge.Settle();

        await Assert.That(rig.Has(p.Picture)).IsTrue();
        await Assert.That(rig.States[^1]).IsEqualTo("r1 Live");
    }

    [Test]
    public async Task An_Upload_That_Throws_Sends_The_Whole_Picture_Next_Frame()
    {
        var rig = new Rig();
        var p = await rig.Start();
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();

        rig.Socket.Frame(Spoke(30));
        rig.Bridge.ThrowOnNextTextureRows = true;
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        var cells = rig.Texture(p.Textures.Parts[0]);
        await Assert.That(cells.Uploads[^1]).IsEqualTo((0, Spokes));
        await Assert.That(cells.Bytes[30 * Cells + 25]).IsEqualTo((byte)10);
    }

    [Test]
    public async Task Across_The_Antimeridian_The_Picture_Rings_And_Labels_Follow_The_World_Copy_On_Screen()
    {
        var rig = new Rig();
        var p = await rig.Start(fix: false);
        rig.Layer.SetBoat(10, 179.99, 0);
        rig.Host.Camera.JumpTo(Projection.ToWorld(10, 179.99), 14, 0);
        rig.Socket.Frame(Spoke(0));
        rig.Bridge.Settle();
        double before = rig.Bridge.Batches[p.Picture.Value].Origin.X;

        // The camera east of the line: the copy one world east.
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(new WorldPoint(Projection.ToWorld(10, -179.99).X + 1,
            Projection.ToWorld(10, -179.99).Y)), 0);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Batches[p.Picture.Value].Origin.X - before).IsEqualTo(0).Within(1e-9);
        var copy = rig.Host.Camera.Center.X;
        await Assert.That(Math.Abs(rig.Bridge.Batches[p.Picture.Value].Origin.X - copy)).IsLessThan(0.01);
        await Assert.That(Math.Abs(rig.Bridge.Batches[p.Rings.Value].Origin.X - copy)).IsLessThan(0.01);
        await Assert.That(Math.Abs(((ILabelSource)rig.Layer).LabelCandidates[0].Anchor.X - copy)).IsLessThan(0.01);

        // Panned a world west: the picture takes the copy there.
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(new WorldPoint(cam.Center.X - 1, cam.Center.Y)), 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Batches[p.Picture.Value].Origin.X - before).IsEqualTo(-1).Within(1e-9);
        await Assert.That(rig.Bridge.Batches[p.Rings.Value].Origin.X - before).IsEqualTo(-1).Within(1e-9);
    }
}

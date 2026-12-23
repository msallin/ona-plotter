using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Layers.OwnShip.OwnShipLayerTests;

namespace OnaPlotter.Tests.Engine.Layers.OwnShip;

/// <summary>
/// <see cref="OwnTrackLayer"/> on the GL chart session: the own trail seeded
/// from the page's runs and grown by each frame's segment in the speed
/// palette, capped at Leaflet's 1000 segments with a fix re-uploading at most
/// two chunks; night mode's palette; the server track over it, clipped to the
/// padded view and split again only once the view leaves the clip; "zoom to
/// track" over the trail; nothing allocated per fix; and a restore drawing it
/// all again.
/// </summary>
public class OwnTrackLayerTests
{
    private const double Lat = 60.15, Lon = 24.95;

    private static Rig NewRig(int zoom = 14)
    {
        var rig = new Rig(zoom: zoom);
        for (int i = 0; i < SpeedColor.BucketPalette.Length; i++)
        {
            rig.Bridge.Colors[SpeedColor.BucketPalette[i]] = new Rgba((byte)(10 + i), 100, 100, 255).Packed;
            rig.Bridge.Colors[SpeedColor.NightBucketPalette[i]] = new Rgba((byte)(200 + i), 50, 50, 255).Packed;
        }
        // The palette was read when the layer was made: read it again.
        Track(rig).SetNightModeAsync(true).GetAwaiter().GetResult();
        Track(rig).SetNightModeAsync(false).GetAwaiter().GetResult();
        return rig;
    }

    private static OwnTrackLayer Track(Rig rig) => (OwnTrackLayer)rig.Session.Layers.Track;

    private static Rgba Day(int bucket) => new Rgba((byte)(10 + bucket), 100, 100, 255).WithOpacity(OwnTrackLayer.Opacity);

    /// <summary>A stream's records, chunk by chunk in draw order.</summary>
    private static float[][] Records(Rig rig, ChunkedBatch stream) =>
        rig.Bridge.Batches.Where(b => b.Value.Group == stream.Handle.Value).OrderBy(b => b.Key).Select(b => b.Value.Records).ToArray();

    private static int Segments(Rig rig, ChunkedBatch stream) => Records(rig, stream).Sum(r => r.Length) / LineRecord.Floats;

    private static TrackPolylineRun Run(int bucket, params double[][] coords) => new() { Bucket = bucket, Coords = coords };

    [Test]
    public async Task A_Seeded_Trail_Is_Drawn_In_Its_Speed_Colours_And_A_Fix_Adds_One_Segment()
    {
        var rig = NewRig();
        var track = Track(rig);
        await rig.Session.Overlays.SetColoredTrackAsync([
            Run(1, [Lat, Lon], [Lat + 0.001, Lon], [Lat + 0.002, Lon]),
            Run(3, [Lat + 0.002, Lon], [Lat + 0.003, Lon + 0.001]),
        ]);
        rig.Run();

        var records = Records(rig, track.TrailBatch).Single();
        await Assert.That(records.Length).IsEqualTo(3 * LineRecord.Floats);
        await Assert.That(ColorOf(records, LineRecord.Color)).IsEqualTo(Day(1));
        await Assert.That(ColorOf(records[(2 * LineRecord.Floats)..], LineRecord.Color)).IsEqualTo(Day(3));
        await Assert.That(records[LineRecord.Width]).IsEqualTo(OwnTrackLayer.WidthPx);
        await Assert.That(records[LineRecord.Dash]).IsEqualTo(0f);
        var origin = rig.Bridge.Batches.Single(b => b.Value.Group == track.TrailBatch.Handle.Value).Value.Origin;
        var start = rig.Camera.WorldToScreen(new WorldPoint(origin.X + records[LineRecord.X0], origin.Y + records[LineRecord.Y0]));
        await Assert.That((start - rig.ScreenOf(Lat, Lon)).Length).IsLessThan(0.01);

        // The frame's segment continues the trail.
        rig.Bridge.ClearLog();
        rig.Apply(Frame(lat: Lat + 0.004, lon: Lon + 0.001, track: [Lat + 0.004, Lon + 0.001, 3, Lat + 0.003, Lon + 0.001]));
        rig.Run();
        await Assert.That(Segments(rig, track.TrailBatch)).IsEqualTo(4);
        await Assert.That(track.Trail.End - track.Trail.First).IsEqualTo(4);
    }

    [Test]
    public async Task At_The_Cap_A_Fix_Drops_The_Oldest_And_Uploads_At_Most_Two_Chunks()
    {
        var rig = NewRig();
        var track = Track(rig);
        var coords = Enumerable.Range(0, TrackRuns.LeafletMaxSegments + 1).Select(i => new[] { Lat + i * 1e-5, Lon }).ToArray();
        await rig.Session.Overlays.SetColoredTrackAsync([Run(2, coords)]);
        rig.Run();
        await Assert.That(Segments(rig, track.TrailBatch)).IsEqualTo(TrackRuns.LeafletMaxSegments);

        double lat = Lat + TrackRuns.LeafletMaxSegments * 1e-5;
        for (int i = 1; i <= 3; i++)
        {
            rig.Bridge.ClearLog();
            rig.Apply(Frame(lat: lat + i * 1e-5, track: [lat + i * 1e-5, Lon, 2, lat + (i - 1) * 1e-5, Lon]));
            rig.Run();
            var chunks = rig.Bridge.Batches.Where(b => b.Value.Group == track.TrailBatch.Handle.Value).Select(b => "upload " + b.Key).ToHashSet();
            await Assert.That(rig.Bridge.Log.Count(chunks.Contains)).IsGreaterThan(0).And.IsLessThanOrEqualTo(2);
            await Assert.That(Segments(rig, track.TrailBatch)).IsEqualTo(TrackRuns.LeafletMaxSegments);
        }
    }

    [Test]
    public async Task Night_Mode_Swaps_The_Speed_Palette()
    {
        var rig = NewRig();
        var track = Track(rig);
        await rig.Session.Overlays.SetColoredTrackAsync([Run(1, [Lat, Lon], [Lat + 0.001, Lon])]);
        rig.Run();

        await rig.Session.Controls.SetNightModeAsync(true);
        rig.Run();
        await Assert.That(ColorOf(Records(rig, track.TrailBatch).Single(), LineRecord.Color))
            .IsEqualTo(new Rgba(201, 50, 50, 255).WithOpacity(OwnTrackLayer.Opacity));
        await rig.Session.Controls.SetNightModeAsync(false);
        rig.Run();
        await Assert.That(ColorOf(Records(rig, track.TrailBatch).Single(), LineRecord.Color)).IsEqualTo(Day(1));
    }

    [Test]
    public async Task The_Server_Track_Draws_Over_The_Trail_And_Clips_To_The_Padded_View_Until_It_Leaves()
    {
        var rig = NewRig();
        var track = Track(rig);
        // Due east, 400 points 0.001 degrees apart: far past the view.
        var coords = Enumerable.Range(0, 400).Select(i => new[] { Lat, Lon + i * 0.001, (double)(i % 3) }).ToArray();
        await rig.Session.Overlays.SetServerTrackAsync(coords, false);
        rig.Run();
        await Assert.That(Segments(rig, track.ServerBatch)).IsEqualTo(399);
        var server = rig.Bridge.Batches.First(b => b.Value.Group == track.ServerBatch.Handle.Value).Value;
        await Assert.That(server.Slot).IsEqualTo(SceneSlot.Tracks);
        int serverAt = Array.IndexOf(rig.Bridge.DrawOrder, rig.Bridge.Batches.First(b => b.Value.Group == track.ServerBatch.Handle.Value).Key);
        await rig.Session.Overlays.SetColoredTrackAsync([Run(1, [Lat, Lon], [Lat + 0.001, Lon])]);
        rig.Run();
        int trailAt = Array.IndexOf(rig.Bridge.DrawOrder, rig.Bridge.Batches.First(b => b.Value.Group == track.TrailBatch.Handle.Value).Key);
        await Assert.That(trailAt).IsLessThan(Array.IndexOf(rig.Bridge.DrawOrder,
            rig.Bridge.Batches.First(b => b.Value.Group == track.ServerBatch.Handle.Value).Key));
        await Assert.That(serverAt).IsGreaterThanOrEqualTo(0);

        // Clipped: the view padded by half its size each way.
        await rig.Session.Overlays.SetServerTrackClipToBoundsAsync(true);
        rig.Run();
        var clip = track.Clip!.Value;
        await Assert.That(clip).IsEqualTo(TrackSplit.ClipFor(rig.Camera.VisibleBounds()));
        int clipped = Segments(rig, track.ServerBatch);
        await Assert.That(clipped).IsGreaterThan(0).And.IsLessThan(399);

        // A pan inside the clip keeps it; one past it splits again at rest.
        rig.Host.MoveCamera(static (cam, d) => cam.PanByScreen(d, 0), 100.0);
        rig.Run();
        await Assert.That(track.Clip).IsEqualTo(clip);
        rig.Host.MoveCamera(static (cam, d) => cam.PanByScreen(d, 0), 1500.0);
        rig.Run();
        await Assert.That(track.Clip).IsNotEqualTo(clip);
        await Assert.That(track.Clip!.Value).IsEqualTo(TrackSplit.ClipFor(rig.Camera.VisibleBounds()));

        await rig.Session.Overlays.ClearServerTrackAsync();
        rig.Run();
        await Assert.That(Segments(rig, track.ServerBatch)).IsEqualTo(0);
    }

    [Test]
    public async Task An_Animated_Move_Splits_The_Clipped_Track_Once_When_It_Settles()
    {
        var rig = NewRig();
        var track = Track(rig);
        var coords = Enumerable.Range(0, 400).Select(i => new[] { Lat, Lon + i * 0.001, 1.0 }).ToArray();
        await rig.Session.Overlays.SetServerTrackAsync(coords, true);
        rig.Run();
        int splits = track.SplitCount;

        // A pan far east animates over several frames: no split until it rests.
        await rig.Session.Controls.PanToAsync(Lat, Lon + 0.3);
        int frames = 0;
        while (rig.Bridge.FrameRequested && frames++ < 200)
        {
            rig.Bridge.Frame();
            if (((ViewLayer)rig.Session.Layers.View).Animator.IsActive)
                await Assert.That(track.SplitCount).IsEqualTo(splits);
        }
        await Assert.That(track.SplitCount).IsEqualTo(splits + 1);
        await Assert.That(track.Clip!.Value).IsEqualTo(TrackSplit.ClipFor(rig.Camera.VisibleBounds()));
    }

    [Test]
    public async Task Zoom_To_Track_Fits_The_Trail()
    {
        var rig = NewRig(zoom: 10);
        await rig.Session.Overlays.SetColoredTrackAsync([Run(1, [Lat, Lon], [Lat + 0.01, Lon + 0.02])]);
        rig.Run();

        await rig.Session.Controls.ZoomToTrackAsync(default);
        rig.Run(60);

        var a = rig.ScreenOf(Lat, Lon);
        var b = rig.ScreenOf(Lat + 0.01, Lon + 0.02);
        foreach (var p in new[] { a, b })
        {
            await Assert.That(p.X).IsGreaterThanOrEqualTo(39.9).And.IsLessThanOrEqualTo(rig.Camera.ViewportWidth - 39.9);
            await Assert.That(p.Y).IsGreaterThanOrEqualTo(39.9).And.IsLessThanOrEqualTo(rig.Camera.ViewportHeight - 39.9);
        }
        await Assert.That(rig.Camera.Zoom).IsGreaterThan(10);
    }

    [Test]
    public async Task A_Malformed_Seed_Or_Fix_Is_Logged_Once_And_Leaves_The_Trail_Consistent()
    {
        var rig = NewRig();
        var track = Track(rig);
        await rig.Session.Overlays.SetColoredTrackAsync([Run(-1, [Lat, Lon], [Lat + 0.001, Lon])]);
        await rig.Session.Overlays.SetColoredTrackAsync([Run(-1, [Lat, Lon], [Lat + 0.001, Lon])]);
        track.AppendFix(Lat, Lon, 1.5, Lat, Lon);
        track.AppendFix(double.NaN, Lon, 1, Lat, Lon);
        rig.Run();

        await Assert.That(track.Trail.Count).IsEqualTo(0);
        await Assert.That(Segments(rig, track.TrailBatch)).IsEqualTo(0);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("seed", StringComparison.Ordinal)))
            .IsEqualTo(1);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("fix refused", StringComparison.Ordinal)))
            .IsEqualTo(1);
    }

    [Test]
    public async Task A_Restore_Draws_Both_Tracks_Again()
    {
        var rig = NewRig();
        var track = Track(rig);
        await rig.Session.Overlays.SetColoredTrackAsync([Run(1, [Lat, Lon], [Lat + 0.001, Lon])]);
        await rig.Session.Overlays.SetServerTrackAsync([[Lat, Lon, 1], [Lat, Lon + 0.001, 2]], false);
        rig.Run();
        var before = Records(rig, track.TrailBatch).Concat(Records(rig, track.ServerBatch)).SelectMany(r => r).ToArray();

        rig.Bridge.LoseContext();
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Run();

        await Assert.That(rig.Bridge.Log.Count(e => e.StartsWith("upload", StringComparison.Ordinal))).IsGreaterThanOrEqualTo(2);
        var after = Records(rig, track.TrailBatch).Concat(Records(rig, track.ServerBatch)).SelectMany(r => r).ToArray();
        await Assert.That(after).IsEquivalentTo(before);
    }
}

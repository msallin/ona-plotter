using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Layers.OwnShip.OwnShipLayerTests;

namespace OnaPlotter.Tests.Engine.Layers.OwnShip;

/// <summary>
/// <see cref="OwnTrackLayer"/> on the chart session: the own trail seeded
/// from the page's fixes and grown by each frame's segment in the speed
/// palette, capped at 1000 segments with a fix re-uploading at most
/// two chunks; night mode's palette; the server track over it, clipped to the
/// padded view and split again only once the view leaves the clip; "zoom to
/// track" over the trail; and a restore drawing it all again.
/// </summary>
public class OwnTrackLayerTests
{
    private const double Lat = 60.15, Lon = 24.95;

    private static Rig NewRig(int zoom = 14)
    {
        var rig = new Rig(zoom: zoom);
        SetRamp(rig, 10, 100);
        // The palette was read when the layer was made: read it again.
        rig.Host.Theme.Refresh();
        return rig;
    }

    private static OwnTrackLayer Track(Rig rig) => (OwnTrackLayer)rig.Session.Layers.Track;

    /// <summary>The chart's three speed colours, told apart by red (slow, mid, fast) with one green.</summary>
    private static void SetRamp(Rig rig, byte red, byte green)
    {
        rig.Bridge.Colors[SpeedColor.SlowToken] = new Rgba(red, green, 100, 255).Packed;
        rig.Bridge.Colors[SpeedColor.MidToken] = new Rgba((byte)(red + 40), green, 100, 255).Packed;
        rig.Bridge.Colors[SpeedColor.FastToken] = new Rgba((byte)(red + 80), green, 100, 255).Packed;
    }

    /// <summary>A bucket's line colour: its ramp leg, blended, at the track's opacity.</summary>
    private static Rgba Ramp(int bucket, byte red = 10, byte green = 100)
    {
        double sog = SpeedBuckets.Buckets[bucket];
        var (upper, fraction) = SpeedColor.RampAt(sog);
        double from = red + (upper ? 40 : 0);
        return new Rgba((byte)Math.Round(from + 40 * fraction), green, 100, 255).WithOpacity(OwnTrackLayer.Opacity);
    }

    /// <summary>A stream's records, chunk by chunk in draw order.</summary>
    private static float[][] Records(Rig rig, ChunkedBatch stream) =>
        rig.Bridge.Batches.Where(b => b.Value.Group == stream.Handle.Value).OrderBy(b => b.Key).Select(b => b.Value.Records).ToArray();

    private static int Segments(Rig rig, ChunkedBatch stream) => Records(rig, stream).Sum(r => r.Length) / LineRecord.Floats;

    // A short trail in one speed.
    private static readonly TrackFix[] Short = [new(Lat, Lon, 1), new(Lat + 0.001, Lon, 1)];

    [Test]
    public async Task A_Seeded_Trail_Is_Drawn_In_Its_Speed_Colours_And_A_Fix_Adds_One_Segment()
    {
        var rig = NewRig();
        var track = Track(rig);
        rig.Session.Layers.Track.SetColoredTrack(
            [new(Lat, Lon, 1), new(Lat + 0.001, Lon, 1), new(Lat + 0.002, Lon, 1), new(Lat + 0.003, Lon + 0.001, 3)]);
        rig.Run();

        var records = Records(rig, track.TrailBatch).Single();
        await Assert.That(records.Length).IsEqualTo(3 * LineRecord.Floats);
        await Assert.That(ColorOf(records, LineRecord.Color)).IsEqualTo(Ramp(1));
        await Assert.That(ColorOf(records[(2 * LineRecord.Floats)..], LineRecord.Color)).IsEqualTo(Ramp(3));
        await Assert.That(records[LineRecord.Width]).IsEqualTo(OwnTrackLayer.WidthPx);
        await Assert.That(records[LineRecord.Dash]).IsEqualTo(0f);
        var origin = rig.Bridge.Batches.Single(b => b.Value.Group == track.TrailBatch.Handle.Value).Value.Origin;
        var start = rig.Camera.WorldToScreen(new WorldPoint(origin.X + records[LineRecord.X0], origin.Y + records[LineRecord.Y0]));
        await Assert.That((start - rig.ScreenOf(Lat, Lon)).Length).IsLessThan(0.01);

        // The frame's segment continues the trail.
        rig.Bridge.ClearLog();
        rig.Apply(Frame(lat: Lat + 0.004, lon: Lon + 0.001, track: new(new(Lat + 0.004, Lon + 0.001, 3), Lat + 0.003, Lon + 0.001)));
        rig.Run();
        await Assert.That(Segments(rig, track.TrailBatch)).IsEqualTo(4);
        await Assert.That(track.Trail.End - track.Trail.First).IsEqualTo(4);
    }

    [Test]
    public async Task A_Trail_Drawn_Anew_Keeps_The_Colours_It_Grew_With()
    {
        var rig = NewRig();
        var track = Track(rig);
        TrackPoint[] sailed = [.. new[] { 1.5, 1.5, 3.5, 3.5, 5.5 }.Select((sog, i) =>
            new TrackPoint(TestClock.FixedUtcNow.AddSeconds(5 * i), Lat + i * 0.001, Lon, sog, null, null, null, null, null))];
        for (int i = 1; i < sailed.Length; i++)
            track.AppendFix(new(sailed[i].Latitude, Lon, SpeedBuckets.Bucket(sailed[i].SpeedOverGround)), sailed[i - 1].Latitude, Lon);
        rig.Run();
        var grown = Records(rig, track.TrailBatch).Single();

        track.SetColoredTrack(TrackFix.Of(sailed, TimeSpan.FromSeconds(15)));
        rig.Run();

        await Assert.That(Records(rig, track.TrailBatch).Single()).IsEquivalentTo(grown, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task At_The_Cap_A_Fix_Drops_The_Oldest_And_Uploads_At_Most_Two_Chunks()
    {
        var rig = NewRig();
        var track = Track(rig);
        TrackFix[] fixes = [.. Enumerable.Range(0, TrackRuns.SegmentCap + 1).Select(i => new TrackFix(Lat + i * 1e-5, Lon, 2))];
        rig.Session.Layers.Track.SetColoredTrack(fixes);
        rig.Run();
        await Assert.That(Segments(rig, track.TrailBatch)).IsEqualTo(TrackRuns.SegmentCap);

        double lat = Lat + TrackRuns.SegmentCap * 1e-5;
        for (int i = 1; i <= 3; i++)
        {
            rig.Bridge.ClearLog();
            rig.Apply(Frame(lat: lat + i * 1e-5, track: new(new(lat + i * 1e-5, Lon, 2), lat + (i - 1) * 1e-5, Lon)));
            rig.Run();
            var chunks = rig.Bridge.Batches.Where(b => b.Value.Group == track.TrailBatch.Handle.Value).Select(b => "upload " + b.Key).ToHashSet();
            await Assert.That(rig.Bridge.Log.Count(chunks.Contains)).IsGreaterThan(0).And.IsLessThanOrEqualTo(2);
            await Assert.That(Segments(rig, track.TrailBatch)).IsEqualTo(TrackRuns.SegmentCap);
        }
    }

    [Test]
    public async Task Night_Mode_Swaps_The_Speed_Palette()
    {
        var rig = NewRig();
        var track = Track(rig);
        rig.Session.Layers.Track.SetColoredTrack(Short);
        rig.Run();

        // Night's stylesheet gives the three tokens other colours.
        SetRamp(rig, 150, 50);
        rig.Session.Layers.Style.SetNightMode(true);
        rig.Run();
        await Assert.That(ColorOf(Records(rig, track.TrailBatch).Single(), LineRecord.Color)).IsEqualTo(Ramp(1, 150, 50));
        SetRamp(rig, 10, 100);
        rig.Session.Layers.Style.SetNightMode(false);
        rig.Run();
        await Assert.That(ColorOf(Records(rig, track.TrailBatch).Single(), LineRecord.Color)).IsEqualTo(Ramp(1));
    }

    [Test]
    public async Task The_Server_Track_Draws_Over_The_Trail_And_Clips_To_The_Padded_View_Until_It_Leaves()
    {
        var rig = NewRig();
        var track = Track(rig);
        // Due east, 400 points 0.001 degrees apart: far past the view.
        TrackFix[] fixes = [.. Enumerable.Range(0, 400).Select(i => new TrackFix(Lat, Lon + i * 0.001, i % 3))];
        rig.Session.Layers.Track.SetServerTrack(fixes, false);
        rig.Run();
        await Assert.That(Segments(rig, track.ServerBatch)).IsEqualTo(399);
        var server = rig.Bridge.Batches.First(b => b.Value.Group == track.ServerBatch.Handle.Value).Value;
        await Assert.That(server.Slot).IsEqualTo(SceneSlot.Tracks);
        int serverAt = Array.IndexOf(rig.Bridge.DrawOrder, rig.Bridge.Batches.First(b => b.Value.Group == track.ServerBatch.Handle.Value).Key);
        rig.Session.Layers.Track.SetColoredTrack(Short);
        rig.Run();
        int trailAt = Array.IndexOf(rig.Bridge.DrawOrder, rig.Bridge.Batches.First(b => b.Value.Group == track.TrailBatch.Handle.Value).Key);
        await Assert.That(trailAt).IsLessThan(Array.IndexOf(rig.Bridge.DrawOrder,
            rig.Bridge.Batches.First(b => b.Value.Group == track.ServerBatch.Handle.Value).Key));
        await Assert.That(serverAt).IsGreaterThanOrEqualTo(0);

        // Clipped: the view padded by half its size each way.
        rig.Session.Layers.Track.SetServerTrackClipToBounds(true);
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

        rig.Session.Layers.Track.ClearServerTrack();
        rig.Run();
        await Assert.That(Segments(rig, track.ServerBatch)).IsEqualTo(0);
    }

    [Test]
    public async Task A_Server_With_No_Track_Any_More_Takes_The_Drawn_One_Off()
    {
        var rig = NewRig();
        rig.Session.Layers.Track.SetServerTrack(Short, true);
        rig.Run();
        await Assert.That(Segments(rig, Track(rig).ServerBatch)).IsGreaterThan(0);

        rig.Session.Layers.Track.SetServerTrack([], true);
        rig.Run();

        await Assert.That(Segments(rig, Track(rig).ServerBatch)).IsEqualTo(0);
        await Assert.That(Track(rig).ServerFixes).IsNull();
    }

    [Test]
    public async Task An_Animated_Move_Splits_The_Clipped_Track_Once_When_It_Settles()
    {
        var rig = NewRig();
        var track = Track(rig);
        TrackFix[] fixes = [.. Enumerable.Range(0, 400).Select(i => new TrackFix(Lat, Lon + i * 0.001, 1))];
        rig.Session.Layers.Track.SetServerTrack(fixes, true);
        rig.Run();
        int splits = track.SplitCount;

        // A flight far east leaves the clip on its way: no split until it rests.
        rig.Session.Layers.View.FlyToSearchResult(Lat, Lon + 0.3, 14);
        int frames = 0, outside = 0;
        while (rig.Bridge.FrameRequested && frames++ < 200)
        {
            rig.Bridge.Frame();
            if (!((ViewLayer)rig.Session.Layers.View).Animator.IsActive) continue;
            if (!TrackSplit.Covers(track.Clip!.Value, rig.Camera.VisibleBounds())) outside++;
            await Assert.That(track.SplitCount).IsEqualTo(splits);
        }
        await Assert.That(outside).IsGreaterThan(1);
        await Assert.That(track.SplitCount).IsEqualTo(splits + 1);
        await Assert.That(track.Clip!.Value).IsEqualTo(TrackSplit.ClipFor(rig.Camera.VisibleBounds()));
    }

    [Test]
    public async Task A_Malformed_Seed_Or_Fix_Is_Logged_Once_And_Leaves_The_Trail_Consistent()
    {
        var rig = NewRig();
        var track = Track(rig);
        rig.Session.Layers.Track.SetColoredTrack([new(Lat, Lon, 1), new(double.NaN, Lon, 1)]);
        rig.Session.Layers.Track.SetColoredTrack([new(Lat, Lon, 1), new(double.NaN, Lon, 1)]);
        track.AppendFix(new(double.NaN, Lon, 1), Lat, Lon);
        track.AppendFix(new(Lat, Lon, 1), double.NaN, Lon);
        rig.Run();

        await Assert.That(track.Trail.Count).IsEqualTo(0);
        await Assert.That(Segments(rig, track.TrailBatch)).IsEqualTo(0);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("seed", StringComparison.Ordinal)))
            .IsEqualTo(1);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("fix refused", StringComparison.Ordinal)))
            .IsEqualTo(1);
    }

    [Test]
    public async Task A_Seed_Or_Fix_Refused_After_A_Good_One_Is_Logged_Again()
    {
        var rig = NewRig();
        var track = Track(rig);
        TrackFix[] bad = [new(Lat, Lon, 1), new(double.NaN, Lon, 1)];

        track.SetColoredTrack(bad);
        track.SetColoredTrack(Short);
        track.SetColoredTrack(bad);
        track.AppendFix(bad[1], Lat, Lon);
        track.AppendFix(Short[1], Lat, Lon);
        track.AppendFix(bad[1], Lat, Lon);

        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(4);
    }

    [Test]
    public async Task A_Speed_Past_The_Ramp_Takes_The_Last_Colour()
    {
        var rig = NewRig();

        Track(rig).SetColoredTrack([new(Lat, Lon, 99), new(Lat + 0.001, Lon, 99)]);
        rig.Run();

        await Assert.That(ColorOf(Records(rig, Track(rig).TrailBatch).Single(), LineRecord.Color))
            .IsEqualTo(Ramp(SpeedBuckets.Buckets.Length - 1));
    }

    [Test]
    public async Task A_Trail_Across_The_Date_Line_Is_Drawn_The_Short_Way_Next_To_The_Camera()
    {
        var rig = NewRig();
        rig.Host.MoveCamera(static (cam, to) => cam.JumpTo(to, 14), Projection.ToWorld(Lat, -179.99));

        Track(rig).SetColoredTrack([new(Lat, 179.99, 1), new(Lat, -179.99, 1)]);
        rig.Run();

        var records = Records(rig, Track(rig).TrailBatch).Single();
        double step = Projection.ToWorld(Lat, -179.99).X - Projection.ToWorld(Lat, 179.99).X + 1;
        await Assert.That((double)(records[LineRecord.X1] - records[LineRecord.X0])).IsEqualTo(step).Within(1e-9);
    }

    [Test]
    public async Task Far_From_Where_They_Were_Drawn_Both_Tracks_Are_Drawn_Anew_Around_The_Camera()
    {
        var rig = NewRig();
        var track = Track(rig);
        track.SetColoredTrack(Short);
        track.SetServerTrack(Short, false);
        rig.Run();
        var first = Origin(rig, track.TrailBatch);

        rig.Host.MoveCamera(static (cam, to) => cam.JumpTo(to, 18), Projection.ToWorld(Lat, Lon + 30));
        rig.Run();

        var origin = Origin(rig, track.TrailBatch);
        await Assert.That(origin).IsNotEqualTo(first);
        await Assert.That(Origin(rig, track.ServerBatch)).IsEqualTo(origin);
        var records = Records(rig, track.TrailBatch).Single();
        await Assert.That(origin.X + records[LineRecord.X0]).IsEqualTo(Projection.ToWorld(Lat, Lon).X).Within(1e-6);
    }

    private static WorldPoint Origin(Rig rig, ChunkedBatch stream) =>
        rig.Bridge.Batches.Single(b => b.Value.Group == stream.Handle.Value).Value.Origin;

    [Test]
    public async Task A_Dragged_Map_Splits_The_Clipped_Track_Only_Once_It_Rests()
    {
        var rig = NewRig();
        var track = Track(rig);
        track.SetServerTrack([.. Enumerable.Range(0, 400).Select(i => new TrackFix(Lat, Lon + i * 0.001, 1))], true);
        rig.Run();
        int splits = track.SplitCount;

        // Held down well past the clip.
        rig.Bridge.Pointer(PointerEventType.Down, 1, 900, 400);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 50, 400, atMs: 16);
        rig.Run();
        await Assert.That(TrackSplit.Covers(track.Clip!.Value, rig.Camera.VisibleBounds())).IsFalse();
        await Assert.That(track.SplitCount).IsEqualTo(splits);

        rig.Bridge.Pointer(PointerEventType.Up, 1, 50, 400, buttons: 0, atMs: 2000);
        rig.Run();

        await Assert.That(track.SplitCount).IsEqualTo(splits + 1);
    }

    [Test]
    public async Task A_Disposed_Layer_Asks_For_A_Frame_Without_Its_Tracks()
    {
        var rig = NewRig();
        var track = Track(rig);
        track.SetColoredTrack(Short);
        rig.Run();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        track.Dispose();

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        await Assert.That(Records(rig, track.TrailBatch)).IsEmpty();
    }

    [Test]
    public async Task A_Restore_Draws_Both_Tracks_Again()
    {
        var rig = NewRig();
        var track = Track(rig);
        rig.Session.Layers.Track.SetColoredTrack(Short);
        rig.Session.Layers.Track.SetServerTrack([new(Lat, Lon, 1), new(Lat, Lon + 0.001, 2)], false);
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

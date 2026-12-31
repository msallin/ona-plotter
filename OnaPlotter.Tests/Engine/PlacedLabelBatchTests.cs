using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="PlacedLabelBatch"/>: a camera change rewrites the leaders of
/// moved Danger labels and leaves the label quads alone, and an alarm is drawn
/// whether or not the atlas has its text.
/// </summary>
public class PlacedLabelBatchTests
{
    private sealed class CountingStyle : IPlacedLabelStyle
    {
        public int Calls;
        public bool Fails;

        public void Style(in PlacedLabel label, ref WorldPoint anchor, ref Rgba tint)
        {
            if (Fails) throw new InvalidOperationException("style failed");
            Calls++;
        }
    }

    /// <summary>One source's labels in an engine at rest, drawn by a batch.</summary>
    private sealed class Rig
    {
        public Rig()
        {
            var log = new RecordingLogger<PlacedLabelBatchTests>();
            Glyphs = new GlyphAtlas(Bridge, log);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                log, 0, 20, gridPhaseMs: 0, labelMetrics: Glyphs,
                labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
            Glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(50.8, -1.3), 14, 0);
            Bridge.Settle();
            Host.AddLabelSource(Source);
            Batch = new PlacedLabelBatch(Host, Glyphs, Source, 0, 1.5f, new Rgba(240, 60, 60, 255), Style);
            // A fixed origin near the camera, as a layer's CameraOrigin keeps it.
            var origin = Origin = Host.Camera.Center;
            Host.AddStage(FramePhase.Labels, new ActionStage(_ => Batch.Write(origin)));
        }

        public WorldPoint Origin { get; }
        public FakeGlBridge Bridge { get; } = new();
        public GlyphAtlas Glyphs { get; }
        public GlEngineHost Host { get; }
        public FakeLabelSource Source { get; } = new();
        public CountingStyle Style { get; } = new();
        public PlacedLabelBatch Batch { get; }

        public void Offer(params LabelCandidate[] labels)
        {
            Source.Set(labels);
            Host.RequestFrame();
        }

        public LabelCandidate Chip(long key, string text) =>
            new(key, Host.Camera.ScreenToWorld(new ScreenPoint(500, 400)), 0, -12, LabelAlign.Above, LabelPriority.Danger,
                LabelLook.CpaDanger, text, 20);

        public AtlasRect RectOf(string text) =>
            Glyphs.TryGetRect(text, LabelLook.CpaDanger, out var rect) ? rect : throw new InvalidOperationException($"'{text}' is not in the atlas");

        /// <summary>The batch's records; none while it draws nothing.</summary>
        public float[] Records(BatchHandle batch) =>
            Bridge.Batches.TryGetValue(batch.Value, out var held) ? held.Records : [];

        /// <summary>What the batch draws: per label its place in the texture
        /// and its size.</summary>
        public AtlasRect[] Drawn() =>
            Records(Batch.Labels).Chunk(QuadRecord.Floats)
                .Select(r => new AtlasRect(r[QuadRecord.U0], r[QuadRecord.V0], r[QuadRecord.U1], r[QuadRecord.V1],
                    r[QuadRecord.OffsetW], r[QuadRecord.OffsetH])).ToArray();

        /// <summary><paramref name="rect"/> stretched to the one placed label's box.</summary>
        public AtlasRect InPlacedBox(AtlasRect rect)
        {
            var placed = Host.Labels!.Placed.ToArray().Single();
            return rect with { WidthPx = placed.Width, HeightPx = placed.Height };
        }
    }

    [Test]
    public async Task A_Camera_Change_Rewrites_The_Leaders_Alone()
    {
        var rig = new Rig();
        var (bridge, host, batch) = (rig.Bridge, rig.Host, rig.Batch);
        // Two alarms on one spot: the second chip moves clear of the first
        // and draws a leader. Names beside them draw quads only.
        rig.Offer(
        [
            rig.Chip(1, "Freya\n0.2nm  T -9′"),
            rig.Chip(2, "Tern\n0.3nm  T -7′"),
            .. Enumerable.Range(0, 20).Select(i => new LabelCandidate(100 + i,
                host.Camera.ScreenToWorld(new ScreenPoint(20 + (i % 4) * 200, 40 + (i / 4) * 30)), 4, 0, LabelAlign.Right,
                LabelPriority.Aton, LabelLook.Name, "Buoy " + i.ToString(CultureInfo.InvariantCulture), 0)),
        ]);
        bridge.Settle(stepMs: 250);
        await Assert.That(host.Labels!.Placed.ToArray().Count(p => p.HasLeader)).IsEqualTo(1);
        float[] quads = bridge.Batches[batch.Labels.Value].Records;
        float[] leader = bridge.Batches[batch.Leaders.Value].Records;

        // A slight zoom moves the camera, not the placement: a leader's far
        // end, a screen offset from its anchor, is somewhere else in the world.
        bridge.ClearLog();
        rig.Style.Calls = 0;
        double zoom = host.Camera.Zoom;
        host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), zoom + 0.01);
        bridge.Frame();
        string labelUpload = "upload " + batch.Labels.Value.ToString(CultureInfo.InvariantCulture);
        string leaderUpload = "upload " + batch.Leaders.Value.ToString(CultureInfo.InvariantCulture);
        await Assert.That(bridge.Log).Contains(leaderUpload);
        await Assert.That(bridge.Log).DoesNotContain(labelUpload);
        // No label was styled again: the leader keeps the anchor it was drawn from.
        await Assert.That(rig.Style.Calls).IsEqualTo(0);
        await Assert.That(bridge.Batches[batch.Labels.Value].Records).IsEquivalentTo(quads);
        await Assert.That(bridge.Batches[batch.Leaders.Value].Records).IsNotEquivalentTo(leader);
    }

    [Test]
    public async Task An_Alarm_Whose_New_Text_Is_Not_In_The_Atlas_Draws_Its_Last_One()
    {
        var rig = new Rig();
        rig.Offer(rig.Chip(1, "Freya\n0.2nm  T -9′"));
        rig.Bridge.Settle(stepMs: 250);
        var last = rig.RectOf("Freya\n0.2nm  T -9′");
        await Assert.That(rig.Drawn()).IsEquivalentTo([last]);

        rig.Bridge.MeasuresAsNothing = _ => true;
        rig.Offer(rig.Chip(1, "Freya\n0.15nm  T -8′ crossing"));
        rig.Bridge.Frame();

        await Assert.That(rig.Drawn()).IsEquivalentTo([rig.InPlacedBox(last)]);

        // The renderer measures again: the chip draws what it says.
        rig.Bridge.MeasuresAsNothing = null;
        rig.Bridge.Frame();

        await Assert.That(rig.Drawn()).IsEquivalentTo([rig.RectOf("Freya\n0.15nm  T -8′ crossing")]);
    }

    [Test]
    public async Task An_Alarm_Never_Drawn_Whose_Text_Is_Not_In_The_Atlas_Draws_The_Empty_Pill()
    {
        var rig = new Rig();
        // The pills' own texts, without a letter, are measured.
        rig.Bridge.MeasuresAsNothing = text => !string.IsNullOrWhiteSpace(text);

        rig.Offer(rig.Chip(1, "Freya\n0.2nm  T -9′"));
        rig.Bridge.Frame();

        var pill = rig.Glyphs.EmptyPill(LabelLook.CpaDanger);
        await Assert.That(pill.IsEmpty).IsFalse();
        await Assert.That(rig.InPlacedBox(pill)).IsNotEqualTo(pill);
        await Assert.That(rig.Drawn()).IsEquivalentTo([rig.InPlacedBox(pill)]);
    }

    [Test]
    public async Task Each_Quad_Lies_On_Its_Box_And_Each_Leader_Runs_From_Its_Anchor_To_It()
    {
        var rig = new Rig();
        rig.Offer(rig.Chip(1, "Freya\n0.2nm"), rig.Chip(2, "Tern\n0.3nm"), rig.Chip(3, "Skua\n0.4nm"));
        rig.Bridge.Settle(stepMs: 250);
        var (camera, origin) = (rig.Host.Camera, rig.Origin);
        var placed = rig.Host.Labels!.Placed.ToArray();

        await Assert.That(rig.Records(rig.Batch.Labels).Chunk(QuadRecord.Floats).Select(r => (r[QuadRecord.OffsetX], r[QuadRecord.OffsetY])))
            .IsEquivalentTo(placed.Select(p => (p.OffsetX, p.OffsetY)), CollectionOrdering.Matching);
        var leaders = placed.Where(p => p.HasLeader).Select(p =>
        {
            var end = camera.ScreenToWorld(camera.WorldToScreen(p.Anchor) + p.LeaderEnd);
            return ((float)(p.Anchor.X - origin.X), (float)(p.Anchor.Y - origin.Y),
                (float)(end.X - origin.X), (float)(end.Y - origin.Y));
        }).ToArray();
        await Assert.That(leaders.Length).IsEqualTo(2);
        await Assert.That(rig.Records(rig.Batch.Leaders).Chunk(LineRecord.Floats)
                .Select(r => (r[LineRecord.X0], r[LineRecord.Y0], r[LineRecord.X1], r[LineRecord.Y1])))
            .IsEquivalentTo(leaders, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Invalidate_Writes_The_Labels_Again()
    {
        var rig = new Rig();
        rig.Offer(rig.Chip(1, "Freya\n0.2nm"));
        rig.Bridge.Settle(stepMs: 250);
        rig.Style.Calls = 0;

        rig.Batch.Invalidate();
        rig.Bridge.Frame();

        await Assert.That(rig.Style.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task An_Alarm_Back_After_Two_Writes_Without_It_Does_Not_Draw_Its_Old_Text()
    {
        var rig = new Rig();
        rig.Offer(rig.Chip(1, "Freya\n0.2nm"));
        rig.Bridge.Settle(stepMs: 250);
        rig.Offer();
        rig.Bridge.Frame();
        rig.Batch.Invalidate();
        rig.Bridge.Frame();
        rig.Bridge.MeasuresAsNothing = text => !string.IsNullOrWhiteSpace(text);

        rig.Offer(rig.Chip(1, "Freya\n0.1nm"));
        rig.Bridge.Frame();

        await Assert.That(rig.Drawn()).IsEquivalentTo([rig.InPlacedBox(rig.Glyphs.EmptyPill(LabelLook.CpaDanger))]);
    }

    [Test]
    public async Task With_No_Text_And_No_Pill_In_The_Atlas_Nothing_Is_Drawn()
    {
        var rig = new Rig();
        rig.Bridge.MeasuresAsNothing = _ => true;

        rig.Offer(rig.Chip(1, "Freya\n0.2nm"));
        rig.Bridge.Frame();

        await Assert.That(rig.Drawn()).IsEmpty();
    }

    [Test]
    public async Task Without_A_Leader_Width_There_Is_No_Leader_Batch()
    {
        var rig = new Rig();
        using var batch = new PlacedLabelBatch(rig.Host, rig.Glyphs, rig.Source, 0, 0, Rgba.White);

        await Assert.That(batch.Leaders).IsEqualTo(BatchHandle.None);
    }

    [Test]
    public async Task A_Write_That_Failed_Is_Made_Again_In_The_Next_Frame()
    {
        var rig = new Rig();
        rig.Offer(rig.Chip(1, "Freya\n0.2nm"));
        rig.Style.Fails = true;
        await Assert.That(() => rig.Bridge.Settle(stepMs: 250)).Throws<InvalidOperationException>();
        rig.Style.Fails = false;

        rig.Bridge.Settle(stepMs: 250);

        await Assert.That(rig.Drawn().Length).IsEqualTo(1);
    }
}

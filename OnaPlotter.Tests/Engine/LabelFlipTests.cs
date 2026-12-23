using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The shared label core (<see cref="LabelPlacer"/>, <see cref="GlyphAtlas"/>,
/// <see cref="PlacedLabelBatch"/>) through the transitions a chart goes
/// through: a source flipping between offering its labels and withdrawing
/// them (a zoom across the name zoom, the labels toggle, harbour mode),
/// labels whose texts change, and sources added and removed. Labels that
/// come back cross nothing to the renderer.
/// </summary>
public class LabelFlipTests
{
    private const int Names = 100;

    // The labels before the names: a chip, a vector label and a ring label.
    private const int Extra = 3;

    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; } = new();
        public GlEngineHost Host { get; }
        public GlyphAtlas Glyphs { get; }

        /// <param name="placesLabels">False: no placer, the atlas alone
        /// rasterises its direct sources.</param>
        public Rig(bool placesLabels = true)
        {
            var log = new RecordingLogger<LabelFlipTests>();
            Glyphs = new GlyphAtlas(Bridge, log);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                log, 0, 20, gridPhaseMs: 0, labelMetrics: placesLabels ? Glyphs : null,
                labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
            Glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(50.8, -1.3), 14, 0);
            Bridge.Settle();
        }

        /// <summary>Names on a grid that fits the screen without a collision,
        /// after a CPA alarm chip (the Danger prefix) and the own ship's
        /// vector and range ring labels: one of every look.</summary>
        public LabelCandidate[] Labels(int count, int keyBase = 1000, string suffix = "")
        {
            var labels = new LabelCandidate[count + Extra];
            labels[0] = new LabelCandidate(1, Host.Camera.ScreenToWorld(new ScreenPoint(700, 700)), 0, -12, LabelAlign.Above,
                LabelPriority.Danger, LabelLook.CpaDanger, "Freya\n0.2nm  T -9′", 20);
            labels[1] = new LabelCandidate(2, Host.Camera.ScreenToWorld(new ScreenPoint(300, 680)), 8, 0, LabelAlign.Right,
                LabelPriority.OwnShip, LabelLook.Vector, "6.2 kn" + suffix, 0);
            labels[2] = new LabelCandidate(3, Host.Camera.ScreenToWorld(new ScreenPoint(900, 720)), 0, 0, LabelAlign.Center,
                LabelPriority.Poi, LabelLook.RangeRing, "0.5 nm" + suffix, 0);
            for (int i = 0; i < count; i++)
            {
                labels[i + Extra] = new LabelCandidate(keyBase + i,
                    Host.Camera.ScreenToWorld(new ScreenPoint(10 + (i % 5) * 200, 20 + (i / 5) * 30)), 4, 0,
                    LabelAlign.Right, LabelPriority.Aton, LabelLook.Name,
                    "Mark " + i.ToString(CultureInfo.InvariantCulture) + suffix, 0);
            }
            return labels;
        }

        /// <summary>A batch drawing <paramref name="source"/>'s placed labels
        /// from a Labels stage, as a labelling layer does.</summary>
        public PlacedLabelBatch Draw(ILabelSource source)
        {
            var batch = new PlacedLabelBatch(Host, Glyphs, source, 0, 1.5f, new Rgba(240, 60, 60, 255));
            Host.AddStage(FramePhase.Labels, new ActionStage(_ => batch.Write(Host.Camera.Center)));
            return batch;
        }


        /// <summary>Frames <paramref name="stepMs"/> apart (past the pass
        /// interval by default) until the engine asks for no more.</summary>
        public void Settle(double stepMs = 250)
        {
            Host.RequestFrame();
            Bridge.Settle(max: 200, stepMs: stepMs);
        }
    }

    [Test]
    public async Task A_Source_Flipping_Its_Labels_Off_And_On_Crosses_Nothing()
    {
        var rig = new Rig();
        var labels = rig.Labels(Names);
        var source = new FakeLabelSource(labels);
        rig.Host.AddLabelSource(source);
        var batch = rig.Draw(source);
        rig.Settle();
        int measures = rig.Bridge.MeasureCalls, draws = rig.Bridge.LabelDrawCalls;

        for (int i = 0; i < 2; i++)
        {
            source.Set([]);
            rig.Settle();
            await Assert.That(rig.Bridge.Batches.ContainsKey(batch.Labels.Value)).IsFalse();
            source.Set(labels);
            rig.Settle();
            await Assert.That(rig.Bridge.Batches.ContainsKey(batch.Labels.Value)).IsTrue();
        }

        await Assert.That(rig.Host.Labels!.Placed.Length).IsEqualTo(Names + Extra);
        await Assert.That(rig.Bridge.MeasureCalls).IsEqualTo(measures);
        await Assert.That(rig.Bridge.LabelDrawCalls).IsEqualTo(draws);
    }

    [Test]
    public async Task The_Placer_Alone_Places_The_Labels_That_Come_Back_Where_They_Were()
    {
        var camera = LabelTestSupport.Camera();
        var placer = LabelTestSupport.Placer(camera, new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
        LabelCandidate[] labels =
        [
            LabelTestSupport.At(camera, 1, LabelPriority.Danger, 700, 700, symbol: 20),
            .. LabelTestSupport.Grid(camera, Names, LabelPriority.Aton, keyBase: 1000),
        ];
        var source = new FakeLabelSource(labels);
        placer.AddSource(source);
        LabelTestSupport.RunToCompletion(placer);
        var before = placer.Placed.ToArray();
        await Assert.That(before.Length).IsGreaterThan(Names / 2);

        source.Set([]);
        LabelTestSupport.RunToCompletion(placer);
        await Assert.That(placer.Placed.Length).IsEqualTo(0);
        source.Set(labels);
        LabelTestSupport.RunToCompletion(placer);

        await Assert.That(placer.Placed.ToArray().Select(p => (p.Key, p.OffsetX, p.OffsetY)))
            .IsEquivalentTo(before.Select(p => (p.Key, p.OffsetX, p.OffsetY)));
    }

    [Test]
    public async Task The_Atlas_Alone_Keeps_Its_Texture_Through_A_Short_Gap_And_Rebuilds_After_A_Long_One_Or_A_Theme_Change()
    {
        // A direct source, no placer: flips inside EmptyKeepMs keep the
        // texture; flips past it free and rebuild it; a theme change rebuilds.
        var rig = new Rig(placesLabels: false);
        var labels = rig.Labels(Names);
        var source = new FakeLabelSource(labels);
        rig.Glyphs.AddSource(source);
        rig.Settle();
        int resets = rig.Bridge.LabelResets;

        source.Set([]);
        rig.Settle();
        source.Set(labels);
        rig.Settle();
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);

        source.Set([]);
        rig.Settle();
        rig.Host.RequestFrame();
        rig.Bridge.Frame(GlyphAtlas.EmptyKeepMs);
        source.Set(labels);
        rig.Settle();
        int rebuilt = rig.Bridge.LabelResets;
        await Assert.That(rebuilt).IsGreaterThan(resets);
        rig.Glyphs.ThemeChanged();
        rig.Settle();
        await Assert.That(rig.Bridge.LabelResets).IsGreaterThan(rebuilt);
        await Assert.That(rig.Glyphs.TryMeasure(labels[Extra].Text, LabelLook.Name, out _, out _)).IsTrue();
    }

    [Test]
    public async Task Texts_That_Change_Keep_The_Atlas_Bounded()
    {
        // Every name cycles through twelve texts (a status that changes) in
        // an atlas of at most 512 x 512 px (the GPU's limit, both sides),
        // which the longest set overflows: each new text takes a stale slot
        // or compacts the atlas when none fits, and the atlas never outgrows
        // its largest size. The names it has no room for wait; the alarm
        // chip never does.
        var rig = new Rig();
        rig.Bridge.MaxAtlasSizePx = 2 * GlyphAtlas.MinHeightPx;
        var variants = Enumerable.Range(0, 12)
            .Select(v => rig.Labels(Names, suffix: " (" + new string('x', v) + ")"))
            .ToArray();
        var source = new FakeLabelSource(variants[0]);
        rig.Host.AddLabelSource(source);
        rig.Draw(source);
        rig.Settle();
        int next = 0;
        int tallest = 0;
        void Cycle()
        {
            source.Set(variants[++next % variants.Length]);
            rig.Settle();
            tallest = Math.Max(tallest, rig.Glyphs.HeightPx);
        }
        for (int i = 0; i < variants.Length; i++) Cycle();
        int resets = rig.Bridge.LabelResets;
        for (int i = 0; i < 2 * variants.Length; i++) Cycle();

        // The later rounds compacted.
        await Assert.That(rig.Bridge.LabelResets).IsGreaterThan(resets);
        await Assert.That(tallest).IsLessThanOrEqualTo(2 * GlyphAtlas.MinHeightPx);
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(0);
        var chip = rig.Host.Labels!.Placed.ToArray().Single(p => p.Priority == LabelPriority.Danger);
        await Assert.That(chip.IsPending).IsFalse();
    }

    [Test]
    public async Task A_Name_Growing_At_The_Largest_Size_Takes_Free_Or_Stale_Room_And_Is_Never_Left_Out()
    {
        // A 512 x 512 atlas (the GPU's limit) at its largest, about half
        // full of live names: one name at a time grows wider (a status that
        // lengthens), so its new text fits no stale slot. It takes free
        // room, then the stale room by a compaction; no name is left out.
        // The near-full edge is
        // GlyphAtlasRoomTests'.
        const int Count = 60, Widths = 6;
        var rig = new Rig();
        rig.Bridge.MaxAtlasSizePx = 2 * GlyphAtlas.MinHeightPx;
        var labels = rig.Labels(Count);
        var texts = new string[Count, Widths];
        for (int k = 0; k < Count; k++)
            for (int w = 0; w < Widths; w++)
                texts[k, w] = labels[k + Extra].Text + " " + new string('+', 1 + w);
        var source = new FakeLabelSource(labels);
        rig.Host.AddLabelSource(source);
        rig.Draw(source);
        rig.Settle();
        int step = 0, mostLeftOut = 0, fewestPlaced = int.MaxValue;
        void Grow()
        {
            int k = step % Count, w = step / Count % Widths;
            step++;
            labels[k + Extra] = labels[k + Extra] with { Text = texts[k, w] };
            source.Set(labels);
            rig.Settle();
            mostLeftOut = Math.Max(mostLeftOut, rig.Glyphs.LeftOutCount);
            fewestPlaced = Math.Min(fewestPlaced, rig.Host.Labels!.Placed.Length);
        }
        for (int i = 0; i < 2 * Count; i++) Grow();
        int resets = rig.Bridge.LabelResets;
        mostLeftOut = 0;
        fewestPlaced = int.MaxValue;

        for (int i = 0; i < 100; i++) Grow();

        await Assert.That(rig.Glyphs.HeightPx).IsEqualTo(2 * GlyphAtlas.MinHeightPx);
        await Assert.That(rig.Bridge.LabelResets).IsGreaterThan(resets);
        await Assert.That(mostLeftOut).IsEqualTo(0);
        await Assert.That(fewestPlaced).IsEqualTo(Count + Extra);
    }

    [Test]
    public async Task An_Atlas_Full_Of_Live_Labels_Does_Not_Compact_For_Each_Change()
    {
        // More names than a 256 x 256 atlas holds, their texts changing: a
        // compaction cannot make room (a repack would not fit them), so the
        // lowest stay out and the atlas rebuilds no more often than its
        // stale share asks, never per change or per frame.
        var rig = new Rig();
        rig.Bridge.MaxAtlasSizePx = GlyphAtlas.MinHeightPx;
        var variants = Enumerable.Range(0, 4)
            .Select(v => rig.Labels(Names, suffix: " (" + new string('x', v + 4) + ")"))
            .ToArray();
        var source = new FakeLabelSource(variants[0]);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int next = 0;
        for (int i = 0; i < 8; i++)
        {
            source.Set(variants[++next % variants.Length]);
            rig.Settle(stepMs: 16);
        }
        int resets = rig.Bridge.LabelResets, frames = 0;
        for (int i = 0; i < 20; i++)
        {
            source.Set(variants[++next % variants.Length]);
            rig.Host.RequestFrame();
            frames += rig.Bridge.Settle(max: 200, stepMs: 16);
        }

        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(0);
        // A repack cannot fit them, so the changes compact only by the stale
        // share, not once per change.
        await Assert.That(rig.Bridge.LabelResets - resets).IsLessThanOrEqualTo(2);
        await Assert.That(frames).IsLessThan(20 * 20);
    }

    [Test]
    public async Task A_Source_Added_And_Removed_Leaves_The_Others_Labels()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Labels(Names));
        rig.Host.AddLabelSource(source);
        rig.Draw(source);
        var other = new FakeLabelSource(rig.Labels(20, keyBase: 5000, suffix: " POI"));
        rig.Settle();

        rig.Host.AddLabelSource(other);
        rig.Settle();
        await Assert.That(rig.Host.Labels!.SourceCount).IsEqualTo(2);
        rig.Host.RemoveLabelSource(other);
        rig.Settle();

        await Assert.That(rig.Host.Labels!.SourceCount).IsEqualTo(1);
        await Assert.That(rig.Host.Labels!.Placed.Length).IsEqualTo(Names + Extra);
    }
}

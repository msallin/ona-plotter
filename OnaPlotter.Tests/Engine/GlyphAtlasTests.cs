using System.Globalization;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlyphAtlas"/>: the label atlas and the placer's metrics. New
/// (text, look) pairs are rasterised in the Glyphs phase of the frame that
/// first offers them, one entry each into its own slot; Distress and Danger
/// labels are measured first and never lost to a full atlas or a rebuild.
/// The fake renderer measures 6 CSS px per character and checks that every
/// slot it is told to draw lies inside the texture.
/// </summary>
public class GlyphAtlasTests
{
    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; }
        public GlEngineHost Host { get; }
        public GlyphAtlas Glyphs { get; }
        public RecordingLogger<GlyphAtlasTests> Logger { get; } = new();
        public LabelPlacer Placer => Host.Labels!;

        public Rig(int maxAtlasSize = 4096, double dpr = 2)
        {
            Bridge = new FakeGlBridge { MaxAtlasSizePx = maxAtlasSize, Dpr = dpr };
            Glyphs = new GlyphAtlas(Bridge, Logger);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                Logger, 0, 20, gridPhaseMs: 0, labelMetrics: Glyphs,
                labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
            Glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(50.8, -1.3), 14, 0);
            Bridge.Settle();
        }

        public LabelCandidate Label(long key, string text, LabelPriority priority = LabelPriority.NamedVessel,
            LabelLook look = LabelLook.Name, double x = 400, double y = 300) =>
            new(key, Host.Camera.ScreenToWorld(new ScreenPoint(x, y)), 0, 0, LabelAlign.Center, priority, look, text, 0);

        /// <summary>Names "Vessel 0" .. spread over the screen, keys from 1000.</summary>
        public LabelCandidate[] Names(int count, int first = 0) =>
            Enumerable.Range(first, count)
                .Select(i => Label(1000 + i, "Vessel " + i.ToString(CultureInfo.InvariantCulture), x: 40 + (i % 20) * 60, y: 40 + (i / 20) * 60))
                .ToArray();

        public void Frame()
        {
            Host.RequestFrame();
            Bridge.Frame();
        }

        public void Settle() => Bridge.Settle(max: 200);

        /// <summary>
        /// The atlas and the texture agree: every candidate the atlas has a
        /// rect for sits in the texture where its rect says, holding its own
        /// text and look, and no two of those rects overlap. Throws with the
        /// first disagreement (a plain throw: it runs inside loops).
        /// </summary>
        public void CheckSlots(ReadOnlySpan<LabelCandidate> candidates)
        {
            int w = Glyphs.WidthPx, h = Glyphs.HeightPx;
            var seen = new HashSet<(string, LabelLook)>();
            var rects = new List<(int X, int Y, int W, int H, string Text)>();
            foreach (var c in candidates)
            {
                if (!seen.Add((c.Text, c.Look)) || !Glyphs.TryGetRect(c.Text, c.Look, out var r)) continue;
                int x = (int)Math.Round(r.U0 * w), y = (int)Math.Round(r.V0 * h);
                int rw = (int)Math.Round((r.U1 - r.U0) * w), rh = (int)Math.Round((r.V1 - r.V0) * h);
                if (!Bridge.LabelSlots.Contains((c.Text, (int)c.Look, x, y, rw, rh)))
                    throw new InvalidOperationException($"'{c.Text}' at {x},{y} {rw}x{rh} is not what the texture holds there");
                foreach (var o in rects)
                    if (x < o.X + o.W && o.X < x + rw && y < o.Y + o.H && o.Y < y + rh)
                        throw new InvalidOperationException($"'{c.Text}' overlaps '{o.Text}'");
                rects.Add((x, y, rw, rh, c.Text));
            }
        }
    }

    // Every look keeps its pending pill resident from the first label on, so
    // each look takes room a small atlas would give to names. The crowded
    // rigs were sized with three looks; they grow with each further look so
    // they stay as crowded as sized (still too small for every name), and
    // the next look cannot quietly starve them.
    private static int CrowdedAtlasPx(int threeLooksPx, int perLookPx = 32) =>
        threeLooksPx + perLookPx * (LabelLookSet.FirstOfMap - 3);

    private static string Chip(string name, int tick) =>
        string.Create(CultureInfo.InvariantCulture, $"{name}\n{0.5 - tick % 40 * 0.01:F2}nm  T -{9 + tick % 13}′");

    // --- Measuring in the frame --------------------------------------------------------

    [Test]
    public async Task A_New_Pair_Is_Measured_Before_The_Placer_Runs_In_The_Frame_That_Offers_It()
    {
        // A MOB is raised: its label is measured and placed in the same
        // frame, not one later.
        var rig = new Rig(dpr: 2);
        var source = new FakeLabelSource(rig.Label(1, "Freya", LabelPriority.Danger));
        rig.Host.AddLabelSource(source);

        rig.Bridge.Frame();

        await Assert.That(rig.Glyphs.TryMeasure("Freya", LabelLook.Name, out float w, out float h)).IsTrue();
        // 5 x 6 + 2 x 6 padding = 42 CSS px wide; 11 x 1.5 + 2 x 2 = 20.5 tall,
        // rounded up to whole device px at 2.
        await Assert.That(w).IsEqualTo(42f);
        await Assert.That(h).IsEqualTo(41f / 2);
        var placed = rig.Placer.Placed.ToArray().Single(p => p.Key == 1);
        await Assert.That(placed.IsPending).IsFalse();
        await Assert.That(placed.Width).IsEqualTo(w);
    }

    [Test]
    public async Task The_Same_Text_In_Two_Looks_Is_Two_Entries()
    {
        var rig = new Rig();
        rig.Host.AddLabelSource(new FakeLabelSource(
            rig.Label(1, "Freya", LabelPriority.Danger, LabelLook.CpaDanger),
            rig.Label(2, "Freya")));

        rig.Settle();

        await Assert.That(rig.Glyphs.TryMeasure("Freya", LabelLook.Name, out float nameW, out float nameH)).IsTrue();
        await Assert.That(rig.Glyphs.TryMeasure("Freya", LabelLook.CpaDanger, out float chipW, out float chipH)).IsTrue();
        await Assert.That(rig.Glyphs.TryMeasure("Freya", LabelLook.CpaWarn, out _, out _)).IsFalse();
        await Assert.That(chipW).IsGreaterThan(nameW);
        await Assert.That(chipH).IsNotEqualTo(nameH);
        rig.Glyphs.TryGetRect("Freya", LabelLook.Name, out var a);
        rig.Glyphs.TryGetRect("Freya", LabelLook.CpaDanger, out var b);
        await Assert.That(a).IsNotEqualTo(b);
    }

    [Test]
    public async Task A_Symbol_Only_Candidate_Takes_No_Entry_And_Nothing_Offered_Crosses_Nothing()
    {
        var rig = new Rig();
        rig.Bridge.ClearLog();
        var source = new FakeLabelSource(LabelCandidate.SymbolOnly(1, rig.Host.Camera.Center, LabelPriority.Danger, 20));
        rig.Host.AddLabelSource(source);

        rig.Settle();

        // The pills (one per look) for a pending label, nothing else: the
        // one-line looks' are empty, the chips' two empty lines.
        await Assert.That(rig.Bridge.MeasuredTexts).IsEquivalentTo(["", "\n", "\n", "", "", "", "", "", "", "", ""], CollectionOrdering.Matching);
        await Assert.That(rig.Glyphs.ResidentCount).IsEqualTo(LabelLookSet.FirstOfMap);
        // A pill is not a label: an empty text measures as nothing.
        await Assert.That(rig.Glyphs.TryMeasure("", LabelLook.Name, out _, out _)).IsFalse();
        await Assert.That(rig.Glyphs.TryGetRect("\n", LabelLook.CpaWarn, out _)).IsFalse();
        await Assert.That(rig.Glyphs.EmptyPill(LabelLook.CpaWarn).IsEmpty).IsFalse();
    }

    [Test]
    public async Task A_Map_With_No_Labels_Never_Calls_The_Label_Renderer()
    {
        var rig = new Rig();
        rig.Host.OnResize(1024, 768, 3);
        rig.Settle();

        await Assert.That(rig.Bridge.MeasureCalls).IsEqualTo(0);
        await Assert.That(rig.Bridge.LabelDrawCalls).IsEqualTo(0);
        await Assert.That(rig.Glyphs.WidthPx).IsEqualTo(0);
    }

    // --- Incremental: one new string, one entry ----------------------------------------

    [Test]
    public async Task Adding_One_Of_200_Names_Rasterises_One_Entry_And_Removing_One_Crosses_Nothing()
    {
        // A busy anchorage: 200 AIS names, then one target arrives and one leaves.
        var rig = new Rig();
        var names = rig.Names(200);
        var source = new FakeLabelSource(names);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int resets = rig.Bridge.LabelResets;
        int uploads = rig.Bridge.LabelUploads;
        int rasterised = rig.Bridge.LabelsRasterised;
        await Assert.That(resets).IsEqualTo(1);
        await Assert.That(uploads).IsEqualTo(1);
        await Assert.That(rasterised).IsEqualTo(200 + LabelLookSet.FirstOfMap);
        long version = rig.Glyphs.Version, metrics = rig.Glyphs.MetricsVersion;
        await Assert.That(version).IsGreaterThan(0);
        rig.Bridge.ClearLog();
        rig.Bridge.MeasuredTexts.Clear();

        source.Set([.. names, rig.Label(5000, "Arrived")]);
        rig.Frame();

        await Assert.That(rig.Glyphs.MetricsVersion).IsGreaterThan(metrics);

        await Assert.That(rig.Bridge.MeasuredTexts).IsEquivalentTo(["Arrived"], CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.LastDrawnTexts).IsEquivalentTo(["Arrived"], CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
        await Assert.That(rig.Bridge.LabelUploads).IsEqualTo(uploads + 1);
        await Assert.That(rig.Bridge.LabelsRasterised).IsEqualTo(rasterised + 1);
        await Assert.That(rig.Bridge.Log.Count(e => e.StartsWith("measureLabels", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(rig.Bridge.Log.Count(e => e.StartsWith("drawLabels", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(rig.Glyphs.Version).IsEqualTo(version);
        await Assert.That(rig.Glyphs.TryMeasure("Arrived", LabelLook.Name, out _, out _)).IsTrue();

        rig.Bridge.ClearLog();
        source.Set(names[1..]);
        rig.Frame();

        await Assert.That(rig.Bridge.Log.Any(e => e.Contains("Labels", StringComparison.Ordinal))).IsFalse();
        await Assert.That(rig.Bridge.LabelUploads).IsEqualTo(uploads + 1);
    }

    [Test]
    public async Task A_Label_That_Comes_Back_Reuses_Its_Stale_Entry()
    {
        // A target drops out of range for a minute and returns.
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Label(1, "Freya"), rig.Label(2, "Tern"));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        rig.Glyphs.TryGetRect("Freya", LabelLook.Name, out var before);
        source.Set(rig.Label(2, "Tern"));
        rig.Frame();
        int calls = rig.Bridge.MeasureCalls + rig.Bridge.LabelDrawCalls;

        source.Set(rig.Label(1, "Freya"), rig.Label(2, "Tern"));
        rig.Frame();

        await Assert.That(rig.Bridge.MeasureCalls + rig.Bridge.LabelDrawCalls).IsEqualTo(calls);
        await Assert.That(rig.Glyphs.TryGetRect("Freya", LabelLook.Name, out var after)).IsTrue();
        await Assert.That(after).IsEqualTo(before);
    }

    [Test]
    public async Task Every_Resident_Entry_Is_In_The_Texture_Where_Its_Rect_Says()
    {
        var rig = new Rig(dpr: 1);
        var source = new FakeLabelSource(rig.Names(50));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        source.Set([.. rig.Names(50), .. rig.Names(30, first: 50)]);
        rig.Frame();

        int w = rig.Glyphs.WidthPx, h = rig.Glyphs.HeightPx;
        foreach (var c in source.LabelCandidates.ToArray())
        {
            await Assert.That(rig.Glyphs.TryGetRect(c.Text, c.Look, out var r)).IsTrue();
            var slot = rig.Bridge.LabelSlots.Single(s => s.Text == c.Text);
            await Assert.That((double)r.U0).IsEqualTo((double)slot.X / w).Within(1e-6);
            await Assert.That((double)r.V1).IsEqualTo((double)(slot.Y + slot.H) / h).Within(1e-6);
            await Assert.That(r.WidthPx).IsEqualTo(slot.W);
        }
    }

    // --- Priority order ----------------------------------------------------------------

    [Test]
    public async Task Distress_Then_Danger_Are_Measured_Before_Every_Other_Label()
    {
        var rig = new Rig();
        // The source lists a Danger chip before a SART, as the AIS tiers may.
        var source = new FakeLabelSource(
            rig.Label(1, "Freya\n0.10nm  T -4′", LabelPriority.Danger, LabelLook.CpaDanger),
            rig.Label(2, "SART 970123456", LabelPriority.Distress),
            rig.Label(3, "Tern"),
            rig.Label(4, "Marina", LabelPriority.Poi));
        rig.Host.AddLabelSource(source);

        rig.Bridge.Frame();

        // The pills first (Distress, so a pending label always has one),
        // then the SART, then the chip, then the rest in source order.
        await Assert.That(rig.Bridge.MeasuredTexts.Skip(LabelLookSet.FirstOfMap)).IsEquivalentTo(
            ["SART 970123456", "Freya\n0.10nm  T -4′", "Tern", "Marina"], CollectionOrdering.Matching);
    }

    // --- Rebuilds ----------------------------------------------------------------------

    [Test]
    public async Task A_Ratio_Change_Or_A_Restore_Rebuilds_Every_Live_Entry_Distress_Then_Danger_First()
    {
        // The iPad goes onto an external screen at another ratio, then the
        // GPU drops the context: every Distress and Danger label stays.
        var rig = new Rig(maxAtlasSize: 1024, dpr: 2);
        var danger = Enumerable.Range(0, 5)
            .Select(i => rig.Label(i, Chip("Ship " + i, i), LabelPriority.Danger, LabelLook.CpaDanger)).ToArray();
        var distress = Enumerable.Range(10, 3).Select(i => rig.Label(i, "MOB " + i, LabelPriority.Distress)).ToArray();
        var source = new FakeLabelSource([.. distress, .. danger, .. rig.Names(200)]);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);

        foreach (var step in new Action[]
        {
            () => rig.Host.OnResize(1024, 768, 3),
            () =>
            {
                rig.Host.OnContextLost(rig.Bridge.Clock);
                rig.Host.OnContextRestored(rig.Bridge.Clock);
            },
        })
        {
            int resets = rig.Bridge.LabelResets;
            rig.Bridge.MeasuredTexts.Clear();
            step();
            rig.Bridge.Frame();

            await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets + 1);
            var measured = rig.Bridge.MeasuredTexts.Skip(LabelLookSet.FirstOfMap).Take(8).ToArray();
            await Assert.That(measured).IsEquivalentTo(
                distress.Select(c => c.Text).Concat(danger.Select(c => c.Text)), CollectionOrdering.Matching);
            foreach (var c in danger.Concat(distress))
                await Assert.That(rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _)).IsTrue().Because(c.Text);
            await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(0);
            await Assert.That(rig.Placer.Placed.ToArray().Count(p => p.Priority.IsNeverDropped() && !p.IsPending)).IsEqualTo(8);
        }
    }

    [Test]
    public async Task Growth_Rebuilds_At_A_Larger_Height_Within_The_Gpu_Limit_And_Keeps_Every_Entry()
    {
        var rig = new Rig(maxAtlasSize: 1024, dpr: 1);
        var source = new FakeLabelSource(rig.Names(20));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int first = rig.Glyphs.HeightPx;

        for (int n = 40; n <= 200; n += 20)
        {
            source.Set(rig.Names(n));
            rig.Frame();
        }

        await Assert.That(rig.Glyphs.WidthPx).IsEqualTo(1024);
        await Assert.That(rig.Glyphs.HeightPx).IsGreaterThan(first);
        await Assert.That(rig.Glyphs.HeightPx).IsLessThanOrEqualTo(1024);
        await Assert.That(int.IsPow2(rig.Glyphs.HeightPx)).IsTrue();
        int resident = source.LabelCandidates.ToArray().Count(c => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _));
        await Assert.That(resident + rig.Glyphs.LeftOutCount).IsEqualTo(200);
    }

    [Test]
    public async Task New_Looks_Rebuild_And_Resolve_The_Severity_Border_Against_The_Theme()
    {
        var rig = new Rig();
        rig.Host.AddLabelSource(new FakeLabelSource(rig.Label(1, Chip("Freya", 0), LabelPriority.Danger, LabelLook.CpaDanger)));
        rig.Settle();
        await Assert.That(rig.Bridge.Log).Contains("color var(--sev-danger, #ef4444)");
        int resets = rig.Bridge.LabelResets;
        rig.Bridge.ClearLog();

        rig.Glyphs.SetLooks(LabelLooks.Light);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets + 1);
        await Assert.That(rig.Bridge.Log).Contains("color var(--sev-danger, #b91c1c)");
        // The same looks again change nothing.
        rig.Glyphs.SetLooks(LabelLooks.Light);
        rig.Settle();
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets + 1);
    }

    [Test]
    public async Task A_Renderer_That_Throws_Is_Rebuilt_Whole_On_The_Next_Frame()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Label(1, "Freya"));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int resets = rig.Bridge.LabelResets;
        source.Set(rig.Label(1, "Freya"), rig.Label(2, "Tern"));
        rig.Bridge.ThrowOnDrawLabels = true;

        await Assert.That(() => rig.Frame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnDrawLabels = false;
        // The atlas asked for the retry itself: a map at rest has nothing
        // else that would.
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets + 1);
        await Assert.That(rig.Glyphs.TryMeasure("Tern", LabelLook.Name, out _, out _)).IsTrue();
        await Assert.That(rig.Glyphs.TryMeasure("Freya", LabelLook.Name, out _, out _)).IsTrue();

        rig.Bridge.ThrowOnMeasureLabels = true;
        source.Set(rig.Label(3, "Ona", LabelPriority.Danger));
        await Assert.That(() => rig.Frame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnMeasureLabels = false;
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        await Assert.That(rig.Glyphs.TryMeasure("Ona", LabelLook.Name, out _, out _)).IsTrue();
        await Assert.That(rig.Placer.Placed.ToArray().Single(p => p.Key == 3).IsPending).IsFalse();
    }

    [Test]
    public async Task A_Text_Measured_As_Nothing_Is_Tried_Again_Then_Left_Out()
    {
        // No live renderer answers zeros: the next frames read it again.
        var rig = new Rig();
        rig.Host.AddLabelSource(new FakeLabelSource(rig.Label(1, "Freya", LabelPriority.Danger)));
        rig.Settle();
        var source = new FakeLabelSource(rig.Label(2, "Tern", LabelPriority.Danger));
        rig.Host.AddLabelSource(source);
        rig.Bridge.LabelCharPx = double.NaN;

        rig.Bridge.Frame();
        await Assert.That(rig.Glyphs.TryMeasure("Tern", LabelLook.Name, out _, out _)).IsFalse();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.LabelCharPx = 6;
        rig.Bridge.Frame();
        await Assert.That(rig.Glyphs.TryMeasure("Tern", LabelLook.Name, out _, out _)).IsTrue();

        // A renderer that keeps answering nothing: two retries, then the
        // atlas stops asking.
        rig.Bridge.LabelCharPx = double.NaN;
        int measures = rig.Bridge.MeasureCalls;
        source.Set(rig.Label(3, "Ona", LabelPriority.Danger));
        rig.Frame();
        rig.Settle();
        await Assert.That(rig.Bridge.MeasureCalls - measures).IsEqualTo(1 + GlyphAtlas.EmptyMeasureRetries);
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(1);
    }

    [Test]
    public async Task A_Text_Measured_Without_A_Height_Takes_No_Room()
    {
        var rig = new Rig();
        rig.Bridge.MeasuresNoHeight = true;

        rig.Host.AddLabelSource(new FakeLabelSource(rig.Label(1, "Tern", LabelPriority.Danger)));
        rig.Settle();

        await Assert.That(rig.Glyphs.TryMeasure("Tern", LabelLook.Name, out _, out _)).IsFalse();
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(1);
    }

    [Test]
    public async Task A_Left_Out_Label_Whose_Priority_Rises_Is_Measured_In_That_Frame()
    {
        // A name crowded out of a full atlas becomes a CPA alarm's target.
        var rig = new Rig(maxAtlasSize: CrowdedAtlasPx(128), dpr: 2);
        var names = rig.Names(100);
        var source = new FakeLabelSource(names);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        var outName = names[20];
        await Assert.That(rig.Glyphs.TryMeasure(outName.Text, LabelLook.Name, out _, out _)).IsFalse();

        source.Set([outName with { Key = 1, Priority = LabelPriority.Danger }, .. names]);
        rig.Frame();

        await Assert.That(rig.Glyphs.TryMeasure(outName.Text, LabelLook.Name, out _, out _)).IsTrue();
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(0);
        await Assert.That(rig.Placer.Placed.ToArray().Single(p => p.Key == 1).IsPending).IsFalse();
        rig.CheckSlots(source.LabelCandidates);
    }

    [Test]
    public async Task A_Shown_Name_The_Atlas_Gives_Up_Leaves_The_Chart_Instead_Of_Showing_An_Empty_Pill()
    {
        // A full atlas: alarms arrive and push names out. A name that was on
        // the chart and lost its entry goes at the next pass; no lower label
        // stays pending.
        var rig = new Rig(maxAtlasSize: 512, dpr: 2);
        var names = rig.Names(60);
        var source = new FakeLabelSource(names);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int before = names.Count(c => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _));

        var chips = Enumerable.Range(0, 3)
            .Select(i => rig.Label(i, Chip("Ship " + i, i), LabelPriority.Danger, LabelLook.CpaDanger)).ToArray();
        source.Set([.. chips, .. names]);
        rig.Frame();
        rig.Settle();

        int after = names.Count(c => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _));
        await Assert.That(after).IsLessThan(before);
        var placed = rig.Placer.Placed.ToArray();
        await Assert.That(placed.Count(p => p.Priority == LabelPriority.Danger && !p.IsPending)).IsEqualTo(3);
        await Assert.That(placed.Where(p => !p.Priority.IsNeverDropped()).Any(p => p.IsPending)).IsFalse();
        rig.CheckSlots(source.LabelCandidates);
    }

    [Test]
    public async Task A_Crowd_Leaving_A_Full_Atlas_One_By_One_Does_Not_Rebuild_It_Per_Departure()
    {
        // An anchorage empties at dawn: 50 targets leave, one per frame,
        // while the atlas is at its largest and full.
        var rig = new Rig(maxAtlasSize: 1024, dpr: 2);
        var names = rig.Names(300);
        var source = new FakeLabelSource(names);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int resets = rig.Bridge.LabelResets;
        int shown = names.Count(c => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _));
        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(50);

        for (int gone = 1; gone <= 50; gone++)
        {
            source.Set(names[gone..]);
            rig.Frame();
            rig.CheckSlots(source.LabelCandidates);
        }

        await Assert.That(rig.Bridge.LabelResets - resets).IsLessThanOrEqualTo(50 / 8);
        // The room freed goes to the names left out: once the due wakes have
        // fired as many show, but for the stale share the atlas lets lie.
        for (int i = 0; i < 20 && rig.Bridge.WakeDueAt is not null; i++)
        {
            rig.Bridge.FireWake();
            rig.Settle();
        }
        await Assert.That(names[50..].Count(c => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _)))
            .IsGreaterThanOrEqualTo(shown - shown / GlyphSlots.StaleShareForCompaction);
    }

    [Test]
    public async Task Many_New_Labels_In_One_Frame_Are_All_Drawn_In_Their_Slots()
    {
        // Few labels first, then more in one frame than the placement buffer
        // held, into the free room: no rebuild, and each is drawn.
        var rig = new Rig(maxAtlasSize: 512, dpr: 1);
        var names = rig.Names(24);
        var source = new FakeLabelSource(names[..3]);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int resets = rig.Bridge.LabelResets;

        source.Set(names);
        rig.Frame();

        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
        await Assert.That(names.Count(c => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _))).IsEqualTo(names.Length);
        rig.CheckSlots(names);
    }

    [Test]
    public async Task A_Rebuild_Keeps_The_First_Labels_In_Source_Order_After_Entries_Came_And_Went()
    {
        var rig = new Rig(maxAtlasSize: CrowdedAtlasPx(256, perLookPx: 64), dpr: 2);
        // Names of one width, so what fits is a prefix of the order.
        var names = rig.Names(90, first: 10);
        var source = new FakeLabelSource(names);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        source.Set(names.Where((_, i) => i % 2 == 1).ToArray());
        rig.Frame();

        source.Set(names);
        rig.Host.OnResize(1024, 768, 3);
        rig.Bridge.Frame();
        rig.Settle();

        var resident = names.Select(c => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _)).ToArray();
        int first = Array.IndexOf(resident, false);
        await Assert.That(first).IsGreaterThan(0);
        await Assert.That(resident.Skip(first).Any(r => r)).IsFalse();
        rig.CheckSlots(source.LabelCandidates);
    }

    [Test]
    public async Task A_Batch_That_Outgrows_The_Free_Room_Compacts_Once_And_Keeps_Every_Entry()
    {
        // 300 targets arrive at once (the AIS feed reconnects): the first fit
        // the free room, the rest grow the atlas in one rebuild.
        var rig = new Rig(dpr: 1);
        var source = new FakeLabelSource(rig.Names(20));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int resets = rig.Bridge.LabelResets;

        source.Set(rig.Names(320));
        rig.Frame();

        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets + 1);
        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
        rig.CheckSlots(source.LabelCandidates);
        await Assert.That(source.LabelCandidates.ToArray().All(c => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _))).IsTrue();
    }

    [Test]
    public async Task The_Last_Label_Gone_Frees_The_Texture_Once_It_Stayed_Gone_And_A_Theme_Change_Recolours()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Label(1, Chip("Freya", 0), LabelPriority.Danger, LabelLook.CpaDanger));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int resets = rig.Bridge.LabelResets;
        rig.Bridge.ClearLog();

        rig.Host.Theme.Refresh();
        rig.Glyphs.ThemeChanged();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets + 1);
        await Assert.That(rig.Bridge.Log).Contains("color var(--sev-danger, #ef4444)");

        // Gone: the entries go stale in place, until EmptyKeepMs of frame time
        // has passed, at the first frame after that.
        int resident = rig.Glyphs.ResidentCount;
        source.Set();
        rig.Frame();
        rig.Host.RequestFrame();
        rig.Bridge.Frame(GlyphAtlas.EmptyKeepMs - 32);
        await Assert.That(rig.Bridge.LabelTexture.Width).IsGreaterThan(0);
        await Assert.That(rig.Glyphs.ResidentCount).IsEqualTo(resident);
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets + 1);

        rig.Host.RequestFrame();
        rig.Bridge.Frame(32);
        await Assert.That(rig.Bridge.LabelTexture).IsEqualTo((0, 0));
        await Assert.That(rig.Glyphs.WidthPx).IsEqualTo(0);
        await Assert.That(rig.Glyphs.ResidentCount).IsEqualTo(0);
        await Assert.That(rig.Glyphs.EmptyPill(LabelLook.CpaDanger).IsEmpty).IsTrue();
    }

    [Test]
    public async Task Labels_That_Come_Back_Cross_Nothing_And_A_Rebuild_Meanwhile_Frees_The_Texture()
    {
        // A zoom out past the name zoom and back in: 100 names leave and
        // return in their slots, with no measure, no draw and no rebuild.
        var rig = new Rig();
        var names = rig.Names(100);
        var source = new FakeLabelSource(names);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        int measures = rig.Bridge.MeasureCalls, draws = rig.Bridge.LabelDrawCalls;
        long version = rig.Glyphs.Version, metrics = rig.Glyphs.MetricsVersion;
        var placed = rig.Placer.Placed.ToArray();

        for (int i = 0; i < 3; i++)
        {
            source.Set();
            rig.Settle();
            source.Set(names);
            rig.Settle();
        }

        await Assert.That(rig.Bridge.MeasureCalls).IsEqualTo(measures);
        await Assert.That(rig.Bridge.LabelDrawCalls).IsEqualTo(draws);
        await Assert.That(rig.Glyphs.Version).IsEqualTo(version);
        await Assert.That(rig.Glyphs.MetricsVersion).IsEqualTo(metrics);
        rig.CheckSlots(names);
        await Assert.That(LabelTestSupport.FirstDifference(rig.Placer.Placed.ToArray(), placed)).IsEqualTo(-1);

        // Back after a rest longer than EmptyKeepMs with no frame between:
        // the frame they come back in finds them in their slots.
        source.Set();
        rig.Settle();
        source.Set(names);
        rig.Host.RequestFrame();
        rig.Bridge.Frame(GlyphAtlas.EmptyKeepMs + 10_000);
        rig.Settle();
        await Assert.That(rig.Bridge.MeasureCalls).IsEqualTo(measures);
        await Assert.That(rig.Bridge.LabelDrawCalls).IsEqualTo(draws);
        await Assert.That(rig.Glyphs.Version).IsEqualTo(version);

        // A theme change while no label is offered frees the texture at once.
        source.Set();
        rig.Settle();
        rig.Glyphs.ThemeChanged();
        rig.Frame();
        await Assert.That(rig.Bridge.LabelTexture).IsEqualTo((0, 0));
        await Assert.That(rig.Glyphs.ResidentCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_Blank_Text_Takes_No_Entry()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Label(1, "  "), rig.Label(2, "\n", look: LabelLook.CpaWarn), rig.Label(3, "Tern"));
        rig.Host.AddLabelSource(source);
        rig.Settle();

        await Assert.That(rig.Bridge.MeasuredTexts.Skip(LabelLookSet.FirstOfMap)).IsEquivalentTo(["Tern"], CollectionOrdering.Matching);
        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
    }

    // --- A full atlas ------------------------------------------------------------------

    [Test]
    public async Task A_Ticking_Cpa_Chip_Never_Loses_Its_Danger_Label()
    {
        // A crossing ship's chip ticks every second while 200 names crowd an
        // atlas too small for them all: in every frame the chip is measured,
        // placed and not pending, and the atlas reuses stale slots instead of
        // rebuilding per tick.
        var rig = new Rig(maxAtlasSize: CrowdedAtlasPx(256), dpr: 2);
        var names = rig.Names(200);
        var source = new FakeLabelSource([rig.Label(1, Chip("Freya", 0), LabelPriority.Danger, LabelLook.CpaDanger), .. names]);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);
        int resets = rig.Bridge.LabelResets;

        for (int tick = 1; tick <= 300; tick++)
        {
            string text = Chip("Freya", tick);
            source.Set([rig.Label(1, text, LabelPriority.Danger, LabelLook.CpaDanger), .. names]);
            rig.Frame();
            rig.CheckSlots(source.LabelCandidates);

            await Assert.That(rig.Glyphs.TryMeasure(text, LabelLook.CpaDanger, out _, out _)).IsTrue().Because($"tick {tick}");
            var chip = rig.Placer.Placed.ToArray().Single(p => p.Key == 1);
            await Assert.That(chip.Text).IsEqualTo(text);
            await Assert.That(chip.IsPending).IsFalse().Because($"tick {tick}");
        }

        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(0);
        await Assert.That(rig.Bridge.LabelResets - resets).IsLessThanOrEqualTo(2);
        await Assert.That(rig.Glyphs.HeightPx).IsLessThanOrEqualTo(CrowdedAtlasPx(256));
    }

    [Test]
    public async Task A_Full_Atlas_Leaves_Out_The_Lowest_Labels_Logs_Once_And_Recovers()
    {
        var rig = new Rig(maxAtlasSize: CrowdedAtlasPx(256), dpr: 2);
        var source = new FakeLabelSource([rig.Label(1, "MOB Ona", LabelPriority.Distress), .. rig.Names(100)]);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        for (int i = 0; i < 5; i++)
        {
            source.Touch();
            rig.Frame();
        }

        var warnings = rig.Logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("label atlas is full", StringComparison.Ordinal)).ToArray();
        await Assert.That(warnings.Length).IsEqualTo(1);
        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);
        await Assert.That(rig.Glyphs.TryMeasure("MOB Ona", LabelLook.Name, out _, out _)).IsTrue();
        // The ones left in are the first offered, in source order.
        await Assert.That(rig.Glyphs.TryMeasure("Vessel 0", LabelLook.Name, out _, out _)).IsTrue();
        await Assert.That(rig.Glyphs.TryMeasure("Vessel 99", LabelLook.Name, out _, out _)).IsFalse();
        await Assert.That(rig.Logger.Entries.Any(e => e.Level == LogLevel.Error)).IsFalse();

        // The crowd thins out: everything fits again for FullRecoveredMs,
        // and the next spell logs again.
        source.Set(rig.Names(3));
        rig.Frame();
        source.Set(rig.Names(4));
        rig.Host.RequestFrame();
        rig.Bridge.Frame(GlyphAtlas.FullRecoveredMs);
        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
        source.Set(rig.Names(100));
        rig.Frame();
        // Once the last due compaction has left them out.
        for (int i = 0; i < 20 && rig.Bridge.WakeDueAt is not null; i++)
        {
            rig.Bridge.FireWake();
            rig.Settle();
        }
        await Assert.That(rig.Logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("label atlas is full", StringComparison.Ordinal)))
            .IsEqualTo(2);
    }

    [Test]
    public async Task A_New_Danger_Label_In_A_Full_Atlas_Takes_The_Room_Of_A_Lower_One()
    {
        var rig = new Rig(maxAtlasSize: CrowdedAtlasPx(256), dpr: 2);
        var names = rig.Names(100);
        var source = new FakeLabelSource(names);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);

        source.Set([rig.Label(1, "SART 970000001", LabelPriority.Distress), rig.Label(2, Chip("Freya", 3), LabelPriority.Danger, LabelLook.CpaDanger), .. names]);
        rig.Frame();

        await Assert.That(rig.Glyphs.TryMeasure("SART 970000001", LabelLook.Name, out _, out _)).IsTrue();
        await Assert.That(rig.Glyphs.TryMeasure(Chip("Freya", 3), LabelLook.CpaDanger, out _, out _)).IsTrue();
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(0);
        await Assert.That(rig.Placer.Placed.ToArray().Where(p => p.Key is 1 or 2).All(p => !p.IsPending)).IsTrue();
    }

    [Test]
    public async Task A_Danger_Label_Wider_Than_The_Atlas_Is_Logged_Once_And_Shown_Pending_On_An_Empty_Pill()
    {
        var rig = new Rig(maxAtlasSize: 256, dpr: 2);
        string wide = "Freya with a name far too long for any atlas of this size\n0.10nm  T -4′";
        var source = new FakeLabelSource(rig.Label(1, wide, LabelPriority.Danger, LabelLook.CpaDanger));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        source.Touch();
        rig.Frame();

        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(1);
        await Assert.That(rig.Logger.Entries.Count(e => e.Level == LogLevel.Error)).IsEqualTo(1);
        var placed = rig.Placer.Placed.ToArray().Single(p => p.Key == 1);
        await Assert.That(placed.IsPending).IsTrue();
        var pill = rig.Glyphs.EmptyPill(LabelLook.CpaDanger);
        await Assert.That(pill.IsEmpty).IsFalse();
        await Assert.That(pill.WidthPx).IsEqualTo(GlyphAtlas.EmptyPillWidthPx);
        await Assert.That(rig.Glyphs.EmptyPill(LabelLook.Name).HeightPx).IsLessThan(pill.HeightPx);
    }

    // --- Metrics -------------------------------------------------------------------

    [Test]
    public async Task Look_Metrics_Follow_The_Css_And_Never_Underestimate()
    {
        var rig = new Rig(dpr: 1);
        var name = rig.Glyphs.LookMetrics(LabelLook.Name);
        var chip = rig.Glyphs.LookMetrics(LabelLook.CpaDanger);

        // A name: 11 px at 1.5; padding 2 x 6 (+1 px of rounding).
        await Assert.That(name).IsEqualTo(new LabelLookMetrics(16.5f, 13.75f, 7, 3));
        // A CPA chip: the 11.5 px bold title line at 1.25; padding 3 x 8, border 1.
        await Assert.That(chip).IsEqualTo(new LabelLookMetrics(14.375f, 14.375f, 10, 5));
        await Assert.That(rig.Glyphs.LookMetrics(LabelLook.CpaWarn)).IsEqualTo(chip);

        string[] texts = ["Freya", "SART 970123456", Chip("A very long vessel name", 7), "W"];
        rig.Host.AddLabelSource(new FakeLabelSource(texts.Select((t, i) => rig.Label(i, t, LabelPriority.Danger,
            t.Contains('\n') ? LabelLook.CpaDanger : LabelLook.Name)).ToArray()));
        rig.Settle();
        foreach (var t in texts)
        {
            var look = t.Contains('\n') ? LabelLook.CpaDanger : LabelLook.Name;
            rig.Glyphs.TryMeasure(t, look, out float w, out float h);
            var (ew, eh) = rig.Glyphs.LookMetrics(look).Estimate(t);
            await Assert.That(ew).IsGreaterThanOrEqualTo(w).Because(t);
            await Assert.That(eh).IsGreaterThanOrEqualTo(h).Because(t);
        }
    }

    // --- Wiring --------------------------------------------------------------------

    [Test]
    public async Task A_Direct_Source_Is_Rasterised_Without_The_Placer()
    {
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), TileBudget.For(false), new RecordingLogger<GlyphAtlasTests>());
        var glyphs = new GlyphAtlas(bridge, new RecordingLogger<GlyphAtlasTests>());
        glyphs.Attach(host);
        host.Mount("map");
        var source = new FakeLabelSource(new LabelCandidate(1, default, 0, 0, LabelAlign.Center, LabelPriority.Poi, LabelLook.Name, "Fuel", 0));

        glyphs.AddSource(source);
        bridge.Settle();

        await Assert.That(host.Labels).IsNull();
        await Assert.That(glyphs.TryMeasure("Fuel", LabelLook.Name, out _, out _)).IsTrue();
        await Assert.That(() => glyphs.AddSource(source)).Throws<InvalidOperationException>();
        await Assert.That(() => glyphs.Attach(host)).Throws<InvalidOperationException>();
        // Its labels go with the next frame, which nothing else may ask for.
        await Assert.That(bridge.FrameRequested).IsFalse();
        await Assert.That(glyphs.RemoveSource(source)).IsTrue();
        await Assert.That(bridge.FrameRequested).IsTrue();
        await Assert.That(glyphs.RemoveSource(source)).IsFalse();
    }

    [Test]
    public async Task A_Placer_Source_Cannot_Also_Be_A_Direct_One_And_Dispose_Leaves_The_Frame()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Label(1, "Freya"));
        rig.Host.AddLabelSource(source);

        await Assert.That(() => rig.Glyphs.AddSource(source)).Throws<InvalidOperationException>();

        rig.Glyphs.Dispose();
        rig.Glyphs.Dispose();
        source.Set(rig.Label(1, "Tern"));
        rig.Frame();
        await Assert.That(rig.Glyphs.TryMeasure("Tern", LabelLook.Name, out _, out _)).IsFalse();
        await Assert.That(() => rig.Glyphs.Attach(rig.Host)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task The_Look_Table_Mirrors_The_Styles_In_Look_Order()
    {
        var bridge = new FakeGlBridge();
        var table = new double[LabelLooks.Count * LabelLooks.Stride];

        LabelLooks.Dark.WriteTable(table, new ChartTheme(bridge));

        await Assert.That(table.AsSpan(0, 9).ToArray()).IsEquivalentTo(new double[] { 11, 400, 11, 400, 1.5, 6, 2, 0, 4 },
            CollectionOrdering.Matching);
        var chip = table.AsSpan(LabelLooks.Stride, 9).ToArray();
        await Assert.That(chip).IsEquivalentTo(new double[] { 11, 500, 11.5, 700, 1.25, 8, 3, 1, 4 }, CollectionOrdering.Matching);
        // The route label's translucent fill is its opaque token at the CSS's alpha.
        var route = table.AsSpan((int)LabelLook.RouteWaypoint * LabelLooks.Stride, LabelLooks.Stride).ToArray();
        await Assert.That(route[..9]).IsEquivalentTo(new double[] { 11, 600, 11, 600, 1.5, 6, 2, 0, 4 }, CollectionOrdering.Matching);
        await Assert.That(Rgba.FromPacked((int)route[9]))
            .IsEqualTo(Rgba.FromPacked(bridge.ResolveColor("var(--map-bearing, #06b6d4)")).WithOpacity(0.92));
        var water = table.AsSpan((int)LabelLook.WaterName * LabelLooks.Stride, LabelLooks.Stride).ToArray();
        await Assert.That((water[0], water[12], water[14])).IsEqualTo((11d, 1.5, 1d));
        await Assert.That(Rgba.FromPacked((int)water[13])).IsEqualTo(Rgba.FromPacked(bridge.ResolveColor(LabelLooks.Dark.Of(LabelLook.WaterName).Halo)));
        await Assert.That((route[12], route[14])).IsEqualTo((0d, 0d));
        await Assert.That(bridge.Log).Contains("color var(--sev-warn, #f59e0b)");
        await Assert.That(bridge.Log).Contains("color #fecaca");
    }

    [Test]
    [MatrixDataSource]
    public async Task Every_Look_Has_A_Style(
        [Matrix(ChartThemeKind.Dark, ChartThemeKind.Light, ChartThemeKind.Night, ChartThemeKind.HighContrast)] ChartThemeKind kind,
        [Matrix(false, true)] bool bigType)
    {
        var looks = LabelLooks.For(kind, bigType);

        foreach (var look in Enum.GetValues<LabelLook>())
        {
            var style = looks.Of(look);
            await Assert.That(style.FontPx).IsGreaterThan(0).Because($"{look}");
            // An empty colour is none the renderer can draw.
            foreach (string color in new[] { style.Fill, style.Text, style.Border, style.Halo })
                await Assert.That(color).IsNotEmpty().Because($"{look}");
        }
        await Assert.That(() => looks.Of((LabelLook)LabelLookSet.Count)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task High_Contrast_Puts_Black_Ink_On_Bordered_White_Boxes(bool bigType)
    {
        var looks = LabelLooks.For(ChartThemeKind.HighContrast, bigType);

        foreach (var box in new[] { looks.Of(LabelLook.Name), looks.Of(LabelLook.Vector), looks.Of(LabelLook.Measure), looks.Of(LabelLook.RouteLeg) })
        {
            await Assert.That((box.Fill, box.BorderPx, box.FillOpacity)).IsEqualTo(("#ffffff", 1d, 1d));
            await Assert.That(box.Border).IsEqualTo("var(--map-label-edge, #000000)");
            await Assert.That(box.Text).Contains("#000000");
        }
        // The CPA chips keep their severity's border.
        await Assert.That((looks.Of(LabelLook.CpaDanger).Fill, looks.Of(LabelLook.CpaWarn).Fill)).IsEqualTo(("#ffffff", "#ffffff"));
        await Assert.That(looks.Of(LabelLook.CpaDanger).Border).Contains("--sev-danger");
        await Assert.That(looks.Of(LabelLook.CpaWarn).Border).Contains("--sev-warn");
        await Assert.That(looks.Of(LabelLook.MapName).Text).Contains("#000000");
        await Assert.That(looks.Of(LabelLook.MapName).Halo).Contains("#ffffff");
        await Assert.That(looks.Of(LabelLook.Name).FontPx).IsEqualTo(bigType ? 14 : 11);
    }

    // The room round the text, and a pixel for rounding up to device pixels.
    [Test]
    [Arguments(LabelLook.Name, 7f, 3f)]
    [Arguments(LabelLook.CpaWarn, 10f, 5f)]
    [Arguments(LabelLook.MapName, 3.5f, 2.5f)]
    public async Task The_Metrics_Count_Padding_Border_And_Halo(LabelLook look, float x, float y)
    {
        var metrics = LabelLooks.Dark.MetricsOf(look);

        await Assert.That((metrics.PaddingXPx, metrics.PaddingYPx)).IsEqualTo((x, y));
    }

    [Test]
    [Arguments(ChartThemeKind.Dark, false)]
    [Arguments(ChartThemeKind.Light, false)]
    [Arguments(ChartThemeKind.Night, false)]
    [Arguments(ChartThemeKind.Dark, true)]
    [Arguments(ChartThemeKind.Light, true)]
    public async Task Each_Theme_And_Type_Size_Has_Its_Looks(ChartThemeKind kind, bool bigType)
    {
        var looks = LabelLooks.For(kind, bigType);
        var name = looks.Of(LabelLook.Name);
        var chip = looks.Of(LabelLook.CpaWarn);

        // Big type: a name 14 px at 1.15, padding 3 x 7; a CPA chip 14 px,
        // title 15.5 px, padding 5 x 10.
        await Assert.That((name.FontPx, name.LineHeight, name.PaddingYPx, name.PaddingXPx))
            .IsEqualTo(bigType ? (14.0, 1.15, 3.0, 7.0) : (11.0, 1.5, 2.0, 6.0));
        await Assert.That((chip.FontPx, chip.TitlePx, chip.PaddingYPx, chip.PaddingXPx))
            .IsEqualTo(bigType ? (14.0, 15.5, 5.0, 10.0) : (11.0, 11.5, 3.0, 8.0));
        await Assert.That(name.Fill)
            .IsEqualTo(kind == ChartThemeKind.Light ? "#ffffff" : "var(--map-tag-bg, rgb(15, 18, 25))");
        await Assert.That(chip.Border).StartsWith("var(--sev-warn");
        await Assert.That(LabelLooks.For(kind, bigType)).IsSameReferenceAs(looks);
    }

    [Test]
    public async Task Big_Type_Rebuilds_At_The_Larger_Size()
    {
        var rig = new Rig(dpr: 1);
        rig.Host.AddLabelSource(new FakeLabelSource(rig.Label(1, "Freya", LabelPriority.Danger)));
        rig.Settle();
        rig.Glyphs.TryMeasure("Freya", LabelLook.Name, out _, out float small);

        rig.Glyphs.SetLooks(LabelLooks.For(ChartThemeKind.Dark, bigType: true));
        rig.Bridge.Frame();

        rig.Glyphs.TryMeasure("Freya", LabelLook.Name, out _, out float big);
        // 14 x 1.15 + 2 x 3 = 22.1 -> 23 against 11 x 1.5 + 4 = 20.5 -> 21.
        await Assert.That((small, big)).IsEqualTo((21f, 23f));
        await Assert.That(rig.Glyphs.LookMetrics(LabelLook.Name).LineHeightPx).IsEqualTo(14f * 1.15f).Within(1e-4f);
    }

    // --- Shelves -------------------------------------------------------------------

    [Test]
    public async Task Shelves_Fill_Left_To_Right_And_Open_A_New_One_Per_Height()
    {
        var shelves = new GlyphShelves();
        shelves.Reset(100, 1000);
        var got = new List<(int X, int Y, int H)>();
        foreach (var (w, h) in new[] { (40, 20), (40, 20), (40, 20), (30, 36), (30, 18) })
        {
            await Assert.That(shelves.TryAllocate(w, h, out int x, out int y, out int shelf)).IsTrue();
            got.Add((x, y, shelf));
        }

        // The example of the class docs; the 18-high slot joins the 20-high
        // shelf with room (at most a quarter taller).
        await Assert.That(got).IsEquivalentTo([(0, 0, 20), (40, 0, 20), (0, 20, 20), (0, 40, 36), (40, 20, 20)],
            CollectionOrdering.Matching);
        await Assert.That(shelves.UsedHeight).IsEqualTo(76);
    }

    [Test]
    public async Task A_Slot_Goes_To_The_Lowest_Shelf_It_Fits_And_Among_Equals_The_First()
    {
        var shelves = new GlyphShelves();
        shelves.Reset(100, 1000);
        // A shelf of 20, one of 25 and another of 20, each with room left.
        shelves.TryAllocate(60, 20, out _, out int first, out _);
        shelves.TryAllocate(60, 25, out _, out _, out _);
        shelves.TryAllocate(60, 20, out _, out _, out _);

        shelves.TryAllocate(30, 20, out _, out int y, out int shelf);

        await Assert.That((y, shelf)).IsEqualTo((first, 20));
    }

    [Test]
    [Arguments(20, 20, true)]
    [Arguments(25, 20, true)]
    [Arguments(26, 20, false)]
    [Arguments(19, 20, false)]
    [Arguments(0, 0, true)]
    public async Task A_Shelf_Takes_A_Slot_At_Most_A_Quarter_Shorter(int shelf, int slot, bool fits)
    {
        await Assert.That(GlyphShelves.Fits(shelf, slot)).IsEqualTo(fits);
    }

    [Test]
    public async Task Shelves_Refuse_What_Does_Not_Fit_And_Never_Shrink_Below_What_They_Hold()
    {
        var shelves = new GlyphShelves();
        shelves.Reset(64, 40);

        await Assert.That(shelves.TryAllocate(65, 10, out _, out _, out _)).IsFalse();
        await Assert.That(shelves.TryAllocate(64, 30, out _, out _, out _)).IsTrue();
        await Assert.That(shelves.TryAllocate(10, 20, out _, out _, out _)).IsFalse();
        shelves.Resize(10);
        await Assert.That(shelves.Height).IsEqualTo(30);
        // Many shelves: the arrays grow.
        shelves.Reset(8, 10_000);
        for (int i = 0; i < 40; i++)
            await Assert.That(shelves.TryAllocate(8, 10 + i * 2, out _, out int y, out _)).IsTrue();
        await Assert.That(shelves.UsedHeight).IsEqualTo(Enumerable.Range(0, 40).Sum(i => 10 + i * 2));
    }

    // --- Reading, again and again --------------------------------------------------

    [Test]
    public async Task A_Source_Is_Read_Again_Only_Once_Its_Version_Or_The_Set_Changed()
    {
        var rig = new Rig();
        LabelCandidate[] first = [rig.Label(1, "Freya")], second = [rig.Label(2, "Tern")];
        var removed = new FakeLabelSource(first);
        rig.Glyphs.AddSource(removed);
        rig.Glyphs.AddSource(new FakeLabelSource(second));
        rig.Settle();
        rig.Glyphs.RemoveSource(removed);
        rig.Settle();

        // Changed in place, with no new version.
        second[0] = rig.Label(2, "Skua");
        rig.Frame();

        await Assert.That(rig.Bridge.MeasuredTexts).DoesNotContain("Skua");
    }

    private sealed class FailingSource(LabelCandidate name) : ILabelSource
    {
        private readonly LabelCandidate[] _candidates = [name];

        public bool Fails { get; set; } = true;

        public long LabelVersion => 1;

        public int DangerCount => 0;

        public ReadOnlySpan<LabelCandidate> LabelCandidates =>
            Fails ? throw new InvalidOperationException("no candidates") : _candidates;
    }

    [Test]
    public async Task A_Source_That_Fails_Once_Is_Read_Again_In_A_Frame_The_Atlas_Asks_For()
    {
        // The atlas of an owner that outlives its failures: the host sees
        // none, so it asks for no frame of its own.
        var rig = new Rig();
        var atlas = new GlyphAtlas(rig.Bridge, rig.Logger, texture: QuadRecord.MapNameTexture);
        atlas.Attach(rig.Host, new ActionStage(t =>
        {
            try { atlas.Update(t); }
            catch (InvalidOperationException) { }
        }));
        var look = (LabelLook)LabelLookSet.FirstOfMap;
        var source = new FailingSource(rig.Label(1, "Solent", look: look));
        atlas.AddSource(source);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();

        source.Fails = false;
        rig.Settle();

        await Assert.That(atlas.TryMeasure("Solent", look, out _, out _)).IsTrue();
    }

    [Test]
    public async Task With_No_Label_To_Draw_A_New_Version_Rebuilds_Nothing()
    {
        var rig = new Rig();
        var source = new FakeLabelSource();
        rig.Host.AddLabelSource(source);
        rig.Settle();
        long version = rig.Glyphs.Version, metrics = rig.Glyphs.MetricsVersion;

        source.Set();
        rig.Frame();

        await Assert.That(rig.Glyphs.Version).IsEqualTo(version);
        await Assert.That(rig.Glyphs.MetricsVersion).IsEqualTo(metrics);
    }

    [Test]
    public async Task One_Text_Offered_Twice_Is_Drawn_Once()
    {
        var rig = new Rig();
        rig.Host.AddLabelSource(new FakeLabelSource(rig.Label(1, "Freya")));
        rig.Settle();
        var source = new FakeLabelSource(rig.Label(2, "Twin"), rig.Label(3, "Twin", x: 100));
        rig.Host.AddLabelSource(source);

        rig.Frame();

        await Assert.That(rig.Bridge.LastDrawnTexts).IsEquivalentTo(["Twin"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Rebuild_Packs_In_Reading_Order_Also_After_Entries_Changed_Places()
    {
        var rig = new Rig();
        rig.Bridge.MeasuresAsNothing = t => t == "Ghost";
        var older = rig.Label(2, "Older");
        var source = new FakeLabelSource(rig.Label(1, "Ghost"), older);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        // The entry that goes makes way for the newest one.
        source.Set(older, rig.Label(3, "Newer"));
        rig.Frame();
        rig.Settle();

        rig.Glyphs.ThemeChanged();
        rig.Settle();

        rig.Glyphs.TryGetRect("Older", LabelLook.Name, out var first);
        rig.Glyphs.TryGetRect("Newer", LabelLook.Name, out var second);
        await Assert.That((first.V0, first.U0).CompareTo((second.V0, second.U0))).IsLessThan(0);
    }

    [Test]
    public async Task A_Label_That_Was_Never_Measured_Is_Tried_Afresh_When_It_Comes_Back()
    {
        // "Late" is measured as nothing until it is left out.
        var rig = new Rig();
        int asked = 0;
        rig.Bridge.MeasuresAsNothing = t => t == "Late" && ++asked <= 1 + GlyphAtlas.EmptyMeasureRetries;
        var source = new FakeLabelSource(rig.Label(1, "Late"));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        source.Touch();
        rig.Frame();
        rig.Settle();
        await Assert.That(asked).IsEqualTo(1 + GlyphAtlas.EmptyMeasureRetries);

        source.Set();
        rig.Frame();
        source.Set(rig.Label(1, "Late"));
        rig.Frame();
        rig.Settle();
        await Assert.That(rig.Glyphs.TryMeasure("Late", LabelLook.Name, out _, out _)).IsTrue();

        // Another text in the entry of one left out gets the same chances.
        asked = 0;
        rig.Bridge.MeasuresAsNothing = t => t == "Gone";
        source.Set(rig.Label(1, "Gone"));
        rig.Frame();
        rig.Settle();
        source.Set();
        rig.Frame();
        rig.Settle();
        rig.Bridge.MeasuresAsNothing = t => t == "Fresh" && ++asked == 1;
        source.Set(rig.Label(2, "Fresh"));
        rig.Frame();
        rig.Settle();
        await Assert.That(rig.Glyphs.TryMeasure("Fresh", LabelLook.Name, out _, out _)).IsTrue();
    }

    [Test]
    [Arguments(double.PositiveInfinity)]
    [Arguments(-40)]
    public async Task A_Size_That_Is_None_Is_Asked_For_Again(double size)
    {
        var rig = new Rig();
        rig.Bridge.MeasuredSize = size;
        rig.Host.AddLabelSource(new FakeLabelSource(rig.Label(1, "Freya")));
        rig.Bridge.Frame();
        await Assert.That(rig.Glyphs.TryMeasure("Freya", LabelLook.Name, out _, out _)).IsFalse();

        rig.Bridge.MeasuredSize = null;
        rig.Settle();

        await Assert.That(rig.Glyphs.TryMeasure("Freya", LabelLook.Name, out _, out _)).IsTrue();
    }

    [Test]
    public async Task A_Renderer_That_Writes_No_Size_Leaves_The_Label_Unmeasured()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Label(1, "Freya"));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        rig.Bridge.MeasureWritesNothing = true;

        source.Set(rig.Label(1, "Freya"), rig.Label(2, "Tern"));
        rig.Frame();
        rig.Settle();

        await Assert.That(rig.Glyphs.TryMeasure("Tern", LabelLook.Name, out _, out _)).IsFalse();
    }

    [Test]
    public async Task A_Largest_Size_Not_Known_At_First_Is_Asked_For_Again_By_A_Compaction()
    {
        // The smallest atlas, full. Then a crowd leaves and a name too wide
        // for any of their slots comes: a compaction.
        var rig = new Rig(maxAtlasSize: 0);
        var atlas = new GlyphAtlas(rig.Bridge, rig.Logger, texture: QuadRecord.MapNameTexture);
        atlas.Attach(rig.Host);
        var look = (LabelLook)LabelLookSet.FirstOfMap;
        var names = Enumerable.Range(0, 100).Select(i => rig.Label(i, "Bay " + i, look: look)).ToArray();
        var source = new FakeLabelSource(names);
        atlas.AddSource(source);
        rig.Settle();
        int held = names.Count(n => atlas.TryMeasure(n.Text, look, out _, out _));
        await Assert.That(atlas.LeftOutCount).IsGreaterThan(0);
        rig.Bridge.MaxAtlasSizePx = 4096;

        source.Set([rig.Label(200, "A name wider than the others", LabelPriority.Warn, look), .. names[(held / 2)..]]);
        rig.Frame();

        await Assert.That(atlas.LeftOutCount).IsEqualTo(0);
        await Assert.That(atlas.WidthPx).IsEqualTo(GlyphAtlas.MaxWidthPx);
    }

    [Test]
    public async Task A_Context_Restore_With_No_Label_Left_Draws_Nothing()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Label(1, "Freya"));
        rig.Host.AddLabelSource(source);
        rig.Settle();
        source.Set();
        rig.Frame();
        rig.Settle();
        int draws = rig.Bridge.LabelDrawCalls;

        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Host.OnContextRestored(rig.Bridge.Clock);
        rig.Settle();

        await Assert.That(rig.Bridge.LabelDrawCalls).IsEqualTo(draws);
        await Assert.That(rig.Glyphs.WidthPx).IsEqualTo(0);
    }

    [Test]
    public async Task A_Single_Name_Of_The_Map_Keeps_Its_Texture_While_Offered()
    {
        var rig = new Rig();
        var names = new GlyphAtlas(rig.Bridge, rig.Logger, texture: QuadRecord.MapNameTexture, newPerFrame: 1);
        names.Attach(rig.Host);
        var look = (LabelLook)LabelLookSet.FirstOfMap;
        var solent = rig.Label(1, "Solent", look: look);
        var source = new FakeLabelSource(solent);
        names.AddSource(source);
        rig.Settle();
        long version = names.Version;

        rig.Host.RequestFrame();
        rig.Bridge.Frame(GlyphAtlas.EmptyKeepMs + 100);
        rig.Settle();
        await Assert.That(names.Version).IsEqualTo(version);

        // No more than a frame's share: nothing is left for another.
        source.Set(solent, rig.Label(2, "Needles", look: look));
        rig.Frame();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(names.TryMeasure("Needles", look, out _, out _)).IsTrue();
    }
}

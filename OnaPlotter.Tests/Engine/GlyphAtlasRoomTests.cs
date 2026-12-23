using System.Globalization;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlyphAtlas"/>'s room at its largest size. A label with no free
/// room and no stale slot that fits waits; a compaction takes waiting labels
/// in when a repack keeps every label that holds a slot, at a bounded rate,
/// the host waking for one held back.
/// </summary>
public class GlyphAtlasRoomTests
{
    private sealed record Rig(FakeGlBridge Bridge, GlyphAtlas Glyphs, GlEngineHost Host, RecordingLogger<GlyphAtlasRoomTests> Log)
    {
        public void Offer(FakeLabelSource source, LabelCandidate[] names)
        {
            source.Set(names);
            Host.RequestFrame();
        }

        public int Warnings => Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("atlas is full", StringComparison.Ordinal));

        public bool Held(LabelCandidate name) => Glyphs.TryMeasure(name.Text, name.Look, out _, out _);

        /// <summary>The frame time a compaction or trial is due at.</summary>
        public double? DueAt => ((IWakeSource)Glyphs).NextWakeMs;

        /// <summary>Leaves the engine to rest: every wake it arms fires.
        /// Throws when they never end.</summary>
        public void Rest()
        {
            Bridge.Settle(max: 300);
            for (int wakes = 0; Bridge.WakeDueAt is not null; wakes++)
            {
                if (wakes > 60) throw new InvalidOperationException("the atlas keeps arming wakes");
                Bridge.FireWake();
                Bridge.Settle(max: 300);
            }
        }

        /// <summary>One frame, and the wake that is due by then.</summary>
        public void Step(double ms)
        {
            Bridge.Frame(ms);
            if (Bridge.WakeDueAt is { } due && due <= Bridge.Clock && !Bridge.FrameRequested) Bridge.FireWake();
        }

        /// <summary>The live names the atlas holds no slot for.</summary>
        public string[] Out(IEnumerable<LabelCandidate> names) =>
            names.Where(n => !Glyphs.TryMeasure(n.Text, n.Look, out _, out _)).Select(n => n.Text).ToArray();

        /// <summary>How many of <paramref name="names"/> a rebuild leaves out
        /// (a theme change: every live label packed afresh).</summary>
        public int OutAfterRebuild()
        {
            Glyphs.ThemeChanged();
            Bridge.Settle(max: 200);
            return Glyphs.LeftOutCount;
        }
    }

    private static LabelCandidate Name(GlEngineHost host, long key, string text) =>
        new(key, host.Camera.ScreenToWorld(new ScreenPoint(400, 300)), 0, 0, LabelAlign.Center, LabelPriority.NamedVessel,
            LabelLook.Name, text, 0);

    private static Rig Make(int maxAtlasSize)
    {
        var bridge = new FakeGlBridge { MaxAtlasSizePx = maxAtlasSize, Dpr = 1 };
        var log = new RecordingLogger<GlyphAtlasRoomTests>();
        var glyphs = new GlyphAtlas(bridge, log);
        var host = new GlEngineHost(bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            log, 0, 20, gridPhaseMs: 0, labelMetrics: null,
            labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
        glyphs.Attach(host);
        host.Mount("map");
        host.Camera.JumpTo(Projection.ToWorld(50.8, -1.3), 14, 0);
        bridge.Settle();
        return new Rig(bridge, glyphs, host, log);
    }

    private static LabelCandidate[] Names(GlEngineHost host, int count) =>
        Enumerable.Range(0, count).Select(i => Name(host, i, "Vessel " + i.ToString(CultureInfo.InvariantCulture))).ToArray();

    private static string Text(long key, string more) => "V" + key.ToString(CultureInfo.InvariantCulture) + more;

    // A name, or for a Danger or Warn label with an even key its two-line
    // chip, which is taller.
    private static LabelCandidate Mixed(GlEngineHost host, long key, string text, LabelPriority priority)
    {
        var name = Name(host, key, text) with { Priority = priority };
        return key % 2 != 0 ? name : priority switch
        {
            LabelPriority.Danger => name with { Look = LabelLook.CpaDanger, Text = text + "\n1.0" },
            LabelPriority.Warn => name with { Look = LabelLook.CpaWarn, Text = text + "\n1.0" },
            _ => name,
        };
    }

    private static LabelCandidate Grown(LabelCandidate name) => name with { Text = name.Text + "xxx" };

    // A rig holding `count` names, settled, and the source offering them.
    private static (Rig Rig, FakeLabelSource Source, LabelCandidate[] Names) Holding(int maxAtlasSize, int count)
    {
        var rig = Make(maxAtlasSize);
        var names = Names(rig.Host, count);
        var source = new FakeLabelSource(names);
        rig.Glyphs.AddSource(source);
        rig.Bridge.Settle(max: 200);
        return (rig, source, names);
    }

    // The most names "Vessel 0".. the atlas holds with none left out.
    private static int Capacity(int maxAtlasSize)
    {
        for (int n = 1; ; n++)
        {
            var (rig, _, _) = Holding(maxAtlasSize, n);
            if (rig.Glyphs.LeftOutCount > 0) return n - 1;
        }
    }

    [Test]
    [Arguments(256)]
    [Arguments(512)]
    public async Task A_Name_That_Grows_In_A_Full_Atlas_Is_Taken_In_When_A_Repack_Fits_It(int maxAtlasSize)
    {
        // As many names as fit, then one grows by three letters: its slot is
        // wider than its old one, no shelf has the room, and the stale room is
        // far under an eighth of the atlas.
        int count = Capacity(maxAtlasSize);
        var waiting = new List<string>();
        for (int k = 0; k < count; k++)
        {
            var (rig, source, names) = Holding(maxAtlasSize, count);
            names[k] = Grown(names[k]);
            rig.Offer(source, names);
            rig.Bridge.Settle(max: 200, stepMs: 16);
            if (rig.Glyphs.LeftOutCount > 0 && rig.OutAfterRebuild() == 0) waiting.Add(names[k].Text);
        }

        await Assert.That(count).IsGreaterThan(10);
        await Assert.That(waiting).IsEmpty();
    }

    [Test]
    public async Task Names_Growing_In_One_Interval_Wait_For_A_Wake_And_No_Name_Loses_Its_Slot()
    {
        // A full atlas, and three names grow in three frames 16 ms apart.
        // The first is taken in at once. The next ones wait with no frames
        // run for them, the wake armed for the interval's end; the frame it
        // brings compacts if a repack holds every name, else they wait for
        // the stale share. No name that had a slot loses it to them.
        int count = Capacity(512);
        var (rig, source, names) = Holding(512, count);
        var held = names.Select(n => n.Text).ToHashSet();
        int resets = rig.Bridge.LabelResets, lost = 0;
        for (int k = 0; k < 3; k++)
        {
            names[k] = Grown(names[k]);
            held.Remove(names[k].Text[..^3]);
            rig.Offer(source, names);
            rig.Bridge.Frame(16);
            lost += rig.Out(names).Count(held.Contains);
        }
        bool waited = rig.Glyphs.LeftOutCount > 0;
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Bridge.WakeDueAt).IsNotNull();
        int frames = rig.Bridge.Settle(max: 200, stepMs: 16);
        lost += rig.Out(names).Count(held.Contains);
        int settledOut = rig.Glyphs.LeftOutCount, compactions = rig.Bridge.LabelResets - resets;

        await Assert.That(waited).IsTrue();
        await Assert.That(frames).IsLessThanOrEqualTo(2);
        await Assert.That(compactions).IsLessThanOrEqualTo(2);
        await Assert.That(lost).IsEqualTo(0);
        await Assert.That(rig.Warnings).IsLessThanOrEqualTo(settledOut > 0 ? 1 : 0);
        // Waiting only when a rebuild could not take them all either.
        await Assert.That(settledOut == 0 || rig.OutAfterRebuild() > 0).IsTrue();
    }

    [Test]
    public async Task Names_Waiting_For_A_Due_Compaction_Warn_Of_No_Full_Atlas_Until_It_Leaves_Some_Out()
    {
        // A full atlas, and three names grow in three frames 16 ms apart:
        // while the compaction is due the ones out are waiting, not left
        // out. Then twenty more names than fit: once nothing is due, the
        // warning comes, once.
        int count = Capacity(512);
        var (rig, source, names) = Holding(512, count);
        int warnedWaiting = 0, waited = 0;
        for (int k = 0; k < 3; k++)
        {
            names[k] = Grown(names[k]);
            rig.Offer(source, names);
            rig.Bridge.Frame(16);
            if (rig.Glyphs.LeftOutCount > 0 && rig.Bridge.WakeDueAt is not null)
            {
                waited++;
                warnedWaiting += rig.Warnings;
            }
        }
        rig.Offer(source, Names(rig.Host, count + 20));
        rig.Bridge.Settle(max: 200);
        for (int i = 0; i < 20 && rig.Bridge.WakeDueAt is not null; i++)
        {
            rig.Bridge.FireWake();
            rig.Bridge.Settle(max: 200);
        }

        await Assert.That(waited).IsGreaterThan(0);
        await Assert.That(warnedWaiting).IsEqualTo(0);
        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);
        await Assert.That(rig.Bridge.WakeDueAt).IsNull();
        await Assert.That(rig.Warnings).IsEqualTo(1);
    }

    [Test]
    public async Task An_Overflowing_Atlas_Does_Not_Compact_Per_Change_Nor_Swap_Its_Names()
    {
        // Twenty names more than fit; one grows every 250 ms, twenty times.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap + 20);
        int resets = rig.Bridge.LabelResets, lost = 0;
        var had = names.Select(n => rig.Glyphs.TryMeasure(n.Text, n.Look, out _, out _)).ToArray();
        for (int k = 0; k < 20; k++)
        {
            names[k] = Grown(names[k]);
            rig.Offer(source, names);
            rig.Bridge.Settle(max: 200, stepMs: 16);
            rig.Bridge.Clock += 250;
            for (int i = 0; i < names.Length; i++)
            {
                bool now = rig.Glyphs.TryMeasure(names[i].Text, names[i].Look, out _, out _);
                if (i != k && had[i] && !now) lost++;
                had[i] = now;
            }
        }

        await Assert.That(rig.Bridge.LabelResets - resets).IsLessThanOrEqualTo(2);
        await Assert.That(lost).IsEqualTo(0);
    }

    [Test]
    public async Task A_Name_Growing_And_Shrinking_Back_Warns_Of_No_Full_Atlas_And_Allocates_Nothing()
    {
        int count = Capacity(512);
        var (rig, source, names) = Holding(512, count);
        var grown = names.ToArray();
        grown[3] = Grown(grown[3]);
        rig.Bridge.RecordLog = false;
        int step = 0;
        void Cycle()
        {
            rig.Offer(source, step++ % 2 == 0 ? grown : names);
            rig.Bridge.Settle(max: 200, stepMs: 16);
            rig.Bridge.Clock += 300;
        }

        long allocated = Allocations.MinOf(Cycle, iterations: 2, warmUp: 20);

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(rig.Warnings).IsEqualTo(0);
        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_Name_Left_Out_Is_Read_Again_When_A_Slot_Goes_Stale()
    {
        // Name 0 grows (taken in), then names 1 and 2 grow in the interval
        // and wait; name 1 sails off. Its stale slot is new room: name 2 is
        // read again at once, and in the end no more are out than a rebuild
        // leaves out.
        int count = Capacity(512);
        var (rig, source, array) = Holding(512, count);
        var names = array.ToList();
        names[0] = Grown(names[0]);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        names[1] = Grown(names[1]);
        names[2] = Grown(names[2]);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        names.RemoveAt(1);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Settle(max: 200, stepMs: 16);
        rig.Bridge.Clock += 1000;
        rig.Host.RequestFrame();
        rig.Bridge.Settle(max: 200, stepMs: 16);
        int stuck = rig.Glyphs.LeftOutCount;

        await Assert.That(stuck).IsEqualTo(rig.OutAfterRebuild());
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(5)]
    public async Task Labels_Left_Out_Behind_A_Waiting_One_Are_Taken_In_When_It_Goes(int less)
    {
        // Three names grow at once (some taken in, some waiting); then two
        // more, and one of them sails off. Whoever triggered the wait, once
        // the interval has passed (the overflow one when a repack would still
        // leave some out) the atlas compacts, and as many are in as a rebuild
        // takes.
        int count = Capacity(512) - less;
        var (rig, source, array) = Holding(512, count);
        var names = array.ToList();
        for (int k = 0; k < 3; k++) names[k] = Grown(names[k]);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        names[3] = Grown(names[3]);
        names[4] = Grown(names[4]);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        names.RemoveAt(3);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        rig.Bridge.Settle(max: 200, stepMs: 16);
        rig.Bridge.Clock += AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        rig.Host.RequestFrame();
        rig.Bridge.Settle(max: 200, stepMs: 16);
        int stuck = rig.Glyphs.LeftOutCount;

        await Assert.That(stuck).IsEqualTo(rig.OutAfterRebuild());
    }

    [Test]
    public async Task An_Overflowing_Atlas_Tries_A_Repack_At_Most_Once_A_Second_While_Its_Source_Rebuilds()
    {
        // A position update a frame (same texts, a new LabelVersion) over an
        // overflowing atlas with a stale slot: the trial is not run per scan.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap + 20);
        names[0] = Grown(names[0]);
        rig.Offer(source, names);
        rig.Bridge.Settle(max: 200);
        names[1] = Grown(names[1]);
        rig.Offer(source, names);
        rig.Bridge.Settle(max: 200);
        rig.Bridge.RecordLog = false;
        int trials = rig.Glyphs.RoomTrials;
        double start = rig.Bridge.Clock;
        for (int i = 0; i < 60; i++)
        {
            rig.Offer(source, names);
            rig.Bridge.Frame(16);
        }
        long allocated = Allocations.MinOf(() =>
        {
            rig.Offer(source, names);
            rig.Bridge.Frame(16);
        }, iterations: 5, warmUp: 5);
        double seconds = (rig.Bridge.Clock - start) / 1000;

        await Assert.That(rig.Glyphs.RoomTrials - trials).IsLessThanOrEqualTo((int)Math.Ceiling(seconds / (AtlasRoomSchedule.RoomTrialHoldMs / 1000)) + 1);
        // At rest, updates that change nothing try none.
        rig.Rest();
        trials = rig.Glyphs.RoomTrials;
        for (int i = 0; i < 20; i++)
        {
            rig.Offer(source, names);
            rig.Bridge.Frame(500);
        }

        await Assert.That(rig.Glyphs.RoomTrials).IsEqualTo(trials);
        await Assert.That(rig.DueAt).IsNull();
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Label_Measured_As_Nothing_Does_Not_Stop_The_Compactions(bool withEmpty)
    {
        int cap = Capacity(512);
        var rig = Make(512);
        rig.Bridge.MeasuresAsNothing = t => t == "Nothing";
        var names = Names(rig.Host, cap).ToList();
        if (withEmpty) names.Add(Name(rig.Host, 9999, "Nothing"));
        var source = new FakeLabelSource(names.ToArray());
        rig.Glyphs.AddSource(source);
        rig.Bridge.Settle(max: 200);
        // Its retries run out: it stays live, measured as nothing.
        for (int i = 0; i < 6; i++)
        {
            rig.Host.RequestFrame();
            rig.Bridge.Settle(max: 200);
        }
        for (int k = 0; k < 3; k++)
        {
            names[k] = Grown(names[k]);
            rig.Offer(source, names.ToArray());
            rig.Bridge.Frame(16);
        }
        rig.Bridge.Settle(max: 200);
        for (int i = 0; i < 4; i++)
        {
            rig.Bridge.Clock += AtlasRoomSchedule.OverflowRoomCompactionIntervalMs + 1000;
            if (rig.Bridge.WakeDueAt is not null) rig.Bridge.FireWake();
            else rig.Host.RequestFrame();
            rig.Bridge.Settle(max: 200);
        }
        int empty = withEmpty ? 1 : 0;
        int stuck = rig.Glyphs.LeftOutCount - empty;

        await Assert.That(stuck).IsEqualTo(rig.OutAfterRebuild() - empty);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Waiting_Name_Takes_A_Slot_That_Goes_Stale_At_Once_Whatever_Comes_First(bool wideFirst)
    {
        // An overflowing atlas; a resident leaves, and maybe a long new name
        // arrives first in the same frame: a waiting name of the leaver's
        // width takes its slot in that frame.
        int cap = Capacity(512);
        var (rig, source, array) = Holding(512, cap + 20);
        var names = array.ToList();
        names[0] = Grown(names[0]);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Settle(max: 200);
        rig.Bridge.Clock += 300;
        int outBefore = names.Count(n => !rig.Glyphs.TryMeasure(n.Text, n.Look, out _, out _));
        int gone = names.FindIndex(n => n.Text.Length == "Vessel 100".Length && rig.Glyphs.TryMeasure(n.Text, n.Look, out _, out _));
        names.RemoveAt(gone);
        if (wideFirst) names.Insert(0, Name(rig.Host, 7777, "A very long vessel name indeed"));
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        int outAfter = names.Count(n => n.Key != 7777 && !rig.Glyphs.TryMeasure(n.Text, n.Look, out _, out _));

        await Assert.That(gone).IsGreaterThanOrEqualTo(0);
        await Assert.That(outAfter).IsEqualTo(outBefore - 1);
    }

    [Test]
    [Arguments(0, 20_000, 12)]
    [Arguments(3, 4000, 2)]
    [Arguments(20, 10_000, 3)]
    public async Task Churning_Texts_Compact_Within_A_Bound_And_Never_Swap_A_Name_Out(int extra, int ms, int mostCompactions)
    {
        // One name grown at a time, the one before shrinking back, every
        // frame, in an atlas exactly full (0: the take-all interval backs
        // off to 5 s, and the spell of names waiting at the edge warns at
        // most once) or overflowing.
        int cap = Capacity(512);
        var (rig, source, basis) = Holding(512, cap + extra);
        int resets = rig.Bridge.LabelResets, swapped = 0, mostOut = 0;
        var had = basis.Select(n => rig.Glyphs.TryMeasure(n.Text, n.Look, out _, out _)).ToArray();
        double start = rig.Bridge.Clock;
        int atHalf = -1;
        for (int k = 0; rig.Bridge.Clock - start < ms; k++)
        {
            if (atHalf < 0 && rig.Bridge.Clock - start >= ms / 2) atHalf = rig.Bridge.LabelResets;
            var names = basis.ToArray();
            names[k % 30] = Grown(basis[k % 30]);
            rig.Offer(source, names);
            rig.Bridge.Frame(16);
            if (rig.Bridge.WakeDueAt is { } due && due <= rig.Bridge.Clock + 16 && !rig.Bridge.FrameRequested) rig.Bridge.FireWake();
            mostOut = Math.Max(mostOut, rig.Glyphs.LeftOutCount);
            for (int i = 0; i < names.Length; i++)
            {
                bool now = rig.Glyphs.TryMeasure(names[i].Text, names[i].Look, out _, out _);
                if (i != k % 30 && i != (k + 29) % 30 && had[i] && !now) swapped++;
                had[i] = now;
            }
        }

        await Assert.That(swapped).IsEqualTo(0);
        await Assert.That(rig.Bridge.LabelResets - resets).IsLessThanOrEqualTo(mostCompactions);
        if (extra == 0)
        {
            // Backed off: one per 5 s once it has ramped up.
            await Assert.That(rig.Bridge.LabelResets - atHalf).IsLessThanOrEqualTo(ms / 2 / (int)AtlasRoomSchedule.OverflowRoomCompactionIntervalMs + 1);
            await Assert.That(mostOut).IsGreaterThan(0);
            // One spell at the edge: logged once.
            await Assert.That(rig.Warnings).IsLessThanOrEqualTo(1);
        }
    }

    [Test]
    public async Task A_Full_Rebuild_Follows_The_Sources_Order_Not_Who_Held_A_Slot()
    {
        // The source re-ranks: the 20 names left out are now first. A new
        // ratio rebuilds every entry, in the source's order.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap + 20);
        var ranked = names.Skip(cap).Concat(names.Take(cap)).ToArray();
        rig.Offer(source, ranked);
        rig.Bridge.Settle(max: 200);
        rig.Host.OnResize(1024, 768, 1.0001);
        rig.Bridge.Frame();
        rig.Bridge.Settle(max: 200);

        await Assert.That(ranked.Take(20).Count(n => !rig.Glyphs.TryMeasure(n.Text, n.Look, out _, out _))).IsEqualTo(0);
    }

    [Test]
    [Arguments(1)]
    [Arguments(16)]
    [Arguments(18)]
    [Arguments(25)]
    public async Task Names_Re_Ranked_And_Changing_Never_Lose_Their_Slots_To_A_Compaction(int seed)
    {
        // An overflowing 256 px atlas of names of random lengths; the source
        // re-ranks the ones left out first, then one name a frame changes
        // its text. A repack that would take a waiting name in by dropping
        // one that holds a slot is never made.
        var rnd = new Random(seed);
        var rig = Make(GlyphAtlas.MinHeightPx);
        int n = 30 + rnd.Next(30);
        string Text(long key) => "V" + key.ToString(CultureInfo.InvariantCulture) + new string('a', rnd.Next(1, 25));
        var names = Enumerable.Range(0, n).Select(i => Name(rig.Host, i, Text(i))).ToArray();
        var source = new FakeLabelSource(names);
        rig.Glyphs.AddSource(source);
        rig.Bridge.Settle(max: 200);
        bool Held(LabelCandidate c) => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _);
        names = names.Where(c => !Held(c)).Concat(names.Where(Held)).ToArray();
        rig.Offer(source, names);
        rig.Bridge.Settle(max: 200);
        var had = names.Select(Held).ToArray();
        int swapped = 0;
        for (int step = 0; step < 60; step++)
        {
            int k = rnd.Next(n);
            names[k] = names[k] with { Text = Text(names[k].Key) };
            rig.Offer(source, names);
            rig.Bridge.Frame(16);
            if (rig.Bridge.WakeDueAt is not null && !rig.Bridge.FrameRequested) rig.Bridge.FireWake();
            rig.Bridge.Settle(max: 200);
            for (int i = 0; i < n; i++)
            {
                bool now = Held(names[i]);
                if (i != k && had[i] && !now) swapped++;
                had[i] = now;
            }
        }

        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);
        await Assert.That(swapped).IsEqualTo(0);
    }

    [Test]
    public async Task A_Danger_Label_After_The_Prefix_Takes_The_Free_Room_Before_A_New_Name()
    {
        // Room for one name more; in one batch a new name and, after it in
        // the source (no Danger prefix), a Danger label of the same width.
        // The Danger label takes the room; no name that holds a slot loses it.
        int count = Capacity(512) - 1;
        var (rig, source, names) = Holding(512, count);
        source.DangerCountOverride = 0;
        LabelCandidate[] batch =
        [
            .. names,
            Name(rig.Host, 8001, "Vessel A"),
            Name(rig.Host, 8002, "Vessel B") with { Priority = LabelPriority.Danger },
        ];
        rig.Offer(source, batch);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Glyphs.TryMeasure("Vessel B", LabelLook.Name, out _, out _)).IsTrue();
        await Assert.That(rig.Out(names)).IsEmpty();
    }

    [Test]
    public async Task A_Rebuild_Ends_A_Due_Compaction()
    {
        // A compaction is due (two names grown within the interval); a theme
        // change rebuilds every entry: that time is gone, and a repack is
        // tried shortly after the rebuild for the names it left out.
        int count = Capacity(512);
        var (rig, source, names) = Holding(512, count);
        names[0] = Grown(names[0]);
        rig.Offer(source, names);
        rig.Bridge.Frame(16);
        names[1] = names[1] with { Text = names[1].Text + new string('x', 20) };
        rig.Offer(source, names);
        rig.Bridge.Frame(16);
        var wake = (IWakeSource)rig.Glyphs;
        await Assert.That(wake.NextWakeMs).IsNotNull();

        rig.Glyphs.ThemeChanged();
        rig.Bridge.Frame(16);

        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);
        await Assert.That(wake.NextWakeMs).IsEqualTo(rig.Bridge.Clock + AtlasRoomSchedule.MinRoomCompactionIntervalMs);
        rig.Rest();
        await Assert.That(wake.NextWakeMs).IsNull();
    }

    [Test]
    public async Task Danger_Labels_Filling_A_Full_Atlas_Never_Take_The_Empty_Pills()
    {
        // A full atlas of names, then 30 Danger labels: they take the names'
        // slots, never the pills a pending label draws.
        int count = Capacity(512);
        var (rig, source, names) = Holding(512, count);
        var alarms = Enumerable.Range(0, 30)
            .Select(i => Name(rig.Host, 9000 + i, "Alarm " + i.ToString(CultureInfo.InvariantCulture)) with { Priority = LabelPriority.Danger });
        rig.Offer(source, [.. alarms, .. names]);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(0);
        foreach (var look in (LabelLook[])[LabelLook.Name, LabelLook.CpaDanger, LabelLook.CpaWarn])
            await Assert.That(rig.Glyphs.EmptyPill(look).IsEmpty).IsFalse();
    }

    [Test]
    public async Task A_New_Name_Takes_The_Narrowest_Stale_Slot_So_A_Wide_One_Fits_The_Other()
    {
        // A full atlas: a name grows (taken in at 80 px) and later leaves; a
        // frame after, a 64 px name leaves (its slot the newer). Then a 64 px
        // and an 80 px name arrive together: the 64 px one takes the 64 px
        // slot (the narrowest, though the least recently offered is the
        // wide one), so the 80 px one fits the other, with no compaction.
        int count = Capacity(512);
        var (rig, source, array) = Holding(512, count);
        var names = array.ToList();
        names[3] = Grown(names[3]);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Settle(max: 200);
        rig.Bridge.Clock += 2 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        names.RemoveAt(3);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        names.RemoveAt(3);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        int resets = rig.Bridge.LabelResets;
        names.Insert(0, Name(rig.Host, 8001, "Vessel Q"));
        names.Add(Name(rig.Host, 8002, "Vessel Qxxx"));
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);

        await Assert.That(rig.Out(names)).IsEmpty();
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
    }

    [Test]
    public async Task A_New_Name_Takes_A_Lower_Stale_Slot_Before_A_Danger_One()
    {
        // A full atlas with a Danger label: the Danger label leaves, then a
        // name of its width. A new name takes the name's slot, so the Danger
        // label's texture stays for its key's pending fallback, though it is
        // the least recently offered.
        int count = Capacity(512) - 1;
        var rig = Make(512);
        var names = Names(rig.Host, count).ToList();
        names.Insert(0, Name(rig.Host, 7001, "Vessel D") with { Priority = LabelPriority.Danger });
        var source = new FakeLabelSource(names.ToArray());
        rig.Glyphs.AddSource(source);
        rig.Bridge.Settle(max: 200);
        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
        names.RemoveAt(0);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        names.RemoveAt(3);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);
        names.Add(Name(rig.Host, 8001, "Vessel Q"));
        rig.Offer(source, names.ToArray());
        rig.Bridge.Frame(16);

        await Assert.That(rig.Glyphs.TryMeasure("Vessel Q", LabelLook.Name, out _, out _)).IsTrue();
        await Assert.That(rig.Glyphs.TryGetRect("Vessel D", LabelLook.Name, out _)).IsTrue();
    }

    [Test]
    public async Task A_Label_Measured_As_Nothing_Brings_No_Compaction_That_Takes_None_In()
    {
        // An overflowing atlas and a label the renderer measures as nothing:
        // resting for half a minute, with every wake fired, it compacts no
        // more after the first few, and never for nothing.
        int cap = Capacity(512);
        var rig = Make(512);
        rig.Bridge.MeasuresAsNothing = t => t == "Nothing";
        var names = Names(rig.Host, cap + 20).Append(Name(rig.Host, 9999, "Nothing")).ToArray();
        var source = new FakeLabelSource(names);
        rig.Glyphs.AddSource(source);
        rig.Bridge.Settle(max: 200);
        names[0] = Grown(names[0]);
        rig.Offer(source, names);
        for (int i = 0; i < 40; i++)
        {
            rig.Bridge.Clock += 1000;
            if (rig.Bridge.WakeDueAt is not null) rig.Bridge.FireWake();
            rig.Bridge.Settle(max: 200);
        }
        int resets = rig.Bridge.LabelResets;
        for (int i = 0; i < 30; i++)
        {
            rig.Bridge.Clock += 1000;
            if (rig.Bridge.WakeDueAt is not null) rig.Bridge.FireWake();
            rig.Bridge.Settle(max: 200);
        }

        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
        await Assert.That(rig.Bridge.WakeDueAt).IsNull();
    }

    [Test]
    public async Task A_Stale_Share_Compaction_Keeps_The_Names_That_Hold_Slots()
    {
        // A full atlas of short names, and 40 long ones left out that the
        // source re-ranks first. A third of the short names leave (their
        // slots too narrow for a long one), and a name wider than any slot
        // comes: the atlas compacts by its stale share, still overflowing,
        // and no short name still offered loses its slot to a long one.
        int cap = Capacity(512);
        var rig = Make(512);
        var shorts = Names(rig.Host, cap).ToList();
        var longs = Enumerable.Range(0, 40)
            .Select(i => Name(rig.Host, 5000 + i, "A long vessel name number " + i.ToString(CultureInfo.InvariantCulture))).ToList();
        var source = new FakeLabelSource([.. shorts, .. longs]);
        rig.Glyphs.AddSource(source);
        rig.Bridge.Settle(max: 200);
        bool Held(LabelCandidate c) => rig.Glyphs.TryMeasure(c.Text, c.Look, out _, out _);
        await Assert.That(shorts.All(Held)).IsTrue();
        rig.Offer(source, [.. longs, .. shorts]);
        rig.Bridge.Settle(max: 200);
        shorts.RemoveRange(0, cap / 3);
        int resets = rig.Bridge.LabelResets;
        rig.Offer(source, [.. longs, .. shorts, Name(rig.Host, 8001, "A vessel name wider than any slot the atlas holds")]);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Bridge.LabelResets).IsGreaterThan(resets);
        await Assert.That(rig.Glyphs.LeftOutCount).IsGreaterThan(0);
        await Assert.That(shorts.Count(c => !Held(c))).IsEqualTo(0);
    }

    [Test]
    public async Task After_A_Quiet_Spell_The_Take_All_Interval_Is_Short_Again()
    {
        // Churn backs the interval off; after a quiet spell a name grows
        // (taken in at once); 100 ms later it shrinks back and another grows
        // wider than its slot: that one is taken in within the minimum
        // interval, not the backed-off one.
        int cap = Capacity(512);
        var (rig, source, basis) = Holding(512, cap);
        for (int k = 0; k < 600; k++)
        {
            var churn = basis.ToArray();
            churn[k % 30] = Grown(basis[k % 30]);
            rig.Offer(source, churn);
            rig.Bridge.Frame(16);
            if (rig.Bridge.WakeDueAt is { } due && due <= rig.Bridge.Clock + 16 && !rig.Bridge.FrameRequested) rig.Bridge.FireWake();
        }
        rig.Offer(source, basis);
        rig.Bridge.Settle(max: 200);
        rig.Bridge.Clock += 4 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        var names = basis.ToArray();
        names[0] = Grown(names[0]);
        rig.Offer(source, names);
        rig.Bridge.Settle(max: 200, stepMs: 16);
        rig.Bridge.Clock += 100;
        names[0] = basis[0];
        names[1] = names[1] with { Text = names[1].Text + "xxxxxx" };
        rig.Offer(source, names);
        double grown = rig.Bridge.Clock;
        rig.Bridge.Frame(16);
        bool waited = rig.Glyphs.LeftOutCount > 0;
        rig.Rest();

        await Assert.That(waited).IsTrue();
        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
        await Assert.That(rig.Bridge.Clock - grown).IsLessThanOrEqualTo(AtlasRoomSchedule.MinRoomCompactionIntervalMs + 100);
    }

    [Test]
    public async Task A_Label_Measured_As_Nothing_Is_No_Label_A_Compaction_Could_Take_In()
    {
        // Every name fits; one label measures as nothing. A name leaving
        // makes a stale slot: no label waits that a repack could place, so
        // nothing compacts.
        int count = Capacity(512);
        var rig = Make(512);
        rig.Bridge.MeasuresAsNothing = t => t == "Nothing";
        var names = Names(rig.Host, count).Append(Name(rig.Host, 9999, "Nothing")).ToList();
        var source = new FakeLabelSource(names.ToArray());
        rig.Glyphs.AddSource(source);
        rig.Bridge.Settle(max: 200);
        for (int i = 0; i < 6; i++)
        {
            rig.Host.RequestFrame();
            rig.Bridge.Settle(max: 200);
        }
        rig.Bridge.Clock += 2 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        int resets = rig.Bridge.LabelResets;
        names.RemoveAt(5);
        rig.Offer(source, names.ToArray());
        rig.Bridge.Settle(max: 200);
        for (int i = 0; i < 10; i++)
        {
            rig.Bridge.Clock += 1000;
            if (rig.Bridge.WakeDueAt is not null) rig.Bridge.FireWake();
            rig.Bridge.Settle(max: 200);
        }

        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(1);
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
    }

    [Test]
    [MatrixDataSource]
    public async Task At_Rest_No_Label_Waits_That_A_Compaction_Would_Take_In(
        [Matrix(1, 2, 3, 4, 5, 6, 7, 8)] int seed, [Matrix(false, true)] bool mixed)
    {
        // Labels of random widths, half of the Danger and Warn ones two-line
        // chips, come, go, change text, change priority
        // (mixed) and re-order, one or many at a time, in a 256 px atlas;
        // after each step the engine is left to rest, every wake fired: no
        // label is then out that a repack keeping every slot held would take
        // in, whether into stale slots or the packing's waste, and no Distress
        // or Danger label that one over lower labels would. Nor does a frame
        // meanwhile leave a Distress label out that a repack would take in, or
        // a Danger one while they all fit. (Some are wider than the atlas, and
        // stay out.)
        var rnd = new Random(seed);
        var rig = Make(GlyphAtlas.MinHeightPx);
        long next = 0;
        LabelPriority Priority() => !mixed ? LabelPriority.NamedVessel : rnd.Next(14) switch
        {
            0 or 1 => LabelPriority.Distress,
            2 or 3 => LabelPriority.Danger,
            4 or 5 => LabelPriority.Warn,
            6 or 7 => LabelPriority.Aton,
            8 or 9 => LabelPriority.Poi,
            _ => LabelPriority.NamedVessel,
        };
        LabelCandidate New() => Mixed(rig.Host, next, Text(next++, new string('a', rnd.Next(1, 40))), Priority());
        var names = Enumerable.Range(0, 40).Select(_ => New()).ToList();
        var source = new FakeLabelSource(names.ToArray());
        rig.Glyphs.AddSource(source);
        rig.Rest();
        int stuck = 0, late = 0;
        for (int step = 0; step < 120; step++)
        {
            int op = rnd.Next(5);
            if (op == 0) names.Reverse();
            for (int k = rnd.Next(2) == 0 ? 1 : rnd.Next(1, 12); k > 0 && op > 0; k--)
            {
                int at = rnd.Next(names.Count);
                switch (op)
                {
                    case 1: names.Add(New()); break;
                    case 2: if (names.Count > 25) names.RemoveAt(at); break;
                    case 3: names[at] = Mixed(rig.Host, names[at].Key, Text(names[at].Key, new string('b', rnd.Next(1, 40))), names[at].Priority); break;
                    default: names[at] = names[at] with { Priority = Priority() }; break;
                }
            }
            rig.Offer(source, names.ToArray());
            for (int f = 0; f < 3 && rig.Bridge.FrameRequested; f++)
            {
                rig.Bridge.Frame(16);
                if (rig.Glyphs.UrgentLabelWaitsForNothing()) late++;
            }
            // Every other step comes in the hold of the one before.
            if (step % 2 == 0) continue;
            rig.Rest();
            if (rig.Glyphs.RepackWouldTakeMore()) stuck++;
        }

        await Assert.That(stuck).IsEqualTo(0);
        await Assert.That(late).IsEqualTo(0);
    }

    [Test]
    public async Task A_Name_Kept_Out_By_A_Waiting_Label_Is_Taken_In_Once_That_One_Goes()
    {
        // A full atlas; a name grows and a wider Warn label comes with it.
        // The Warn label leaves again: the name it kept out is tried again.
        int cap = Capacity(512), stuck = 0;
        for (int length = 8; length <= 60; length += 4)
        {
            var (rig, source, names) = Holding(512, cap);
            names[3] = Grown(names[3]);
            var warn = Name(rig.Host, 9000, "W" + new string('w', length)) with { Priority = LabelPriority.Warn };
            rig.Offer(source, [.. names, warn]);
            rig.Rest();
            rig.Offer(source, names);
            rig.Rest();
            if (rig.Glyphs.RepackWouldTakeMore()) stuck++;
        }

        await Assert.That(stuck).IsEqualTo(0);
    }

    [Test]
    public async Task A_Waiting_Warn_Label_Too_Wide_For_The_Room_Keeps_No_Name_Out()
    {
        // A full atlas, a name grown wider than its slot (a repack takes it
        // in) and a Warn label that would only fit in place of names on the
        // chart: the name comes in, and no name loses its slot.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap);
        rig.Bridge.Clock += 2 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        names[3] = Grown(names[3]);
        var warn = Name(rig.Host, 9000, "W" + new string('w', 70)) with { Priority = LabelPriority.Warn };
        rig.Offer(source, [.. names, warn]);
        rig.Rest();

        await Assert.That(rig.Held(warn)).IsFalse();
        await Assert.That(rig.Out(names)).IsEmpty();
    }

    [Test]
    public async Task A_Label_Measured_Late_Is_Tried_Like_A_New_One()
    {
        // A name leaves a full atlas; a label too wide for the room and one
        // the renderer measures as nothing at first come with it.
        int cap = Capacity(512), stuck = 0;
        for (int length = 1; length < 30; length++)
        {
            var (rig, source, array) = Holding(512, cap);
            var names = array.ToList();
            names.RemoveAt(4);
            string late = "L" + new string('l', length);
            int asked = 0;
            rig.Bridge.MeasuresAsNothing = t => t == late && asked++ < 1;
            rig.Offer(source, [.. names, Name(rig.Host, 9001, "B" + new string('b', 75)), Name(rig.Host, 9002, late)]);
            rig.Rest();
            if (rig.Glyphs.RepackWouldTakeMore()) stuck++;
        }

        await Assert.That(stuck).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Text_Measured_As_Nothing_Is_Asked_For_In_Three_Frames(bool withCompaction)
    {
        // Also when its first frame compacts, which packs it a second time.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap);
        rig.Bridge.Clock += 2 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        int asked = 0;
        rig.Bridge.MeasuresAsNothing = t =>
        {
            if (t != "Late") return false;
            asked++;
            return true;
        };
        if (withCompaction) names[3] = Grown(names[3]);
        int resets = rig.Bridge.LabelResets;
        rig.Offer(source, [.. names, Name(rig.Host, 9000, "Late")]);
        rig.Rest();

        await Assert.That(rig.Bridge.LabelResets > resets).IsEqualTo(withCompaction);
        await Assert.That(asked).IsEqualTo(1 + GlyphAtlas.EmptyMeasureRetries);
    }

    [Test]
    public async Task A_Text_Offered_At_Two_Priorities_Tries_No_Repack_For_Position_Updates()
    {
        // An overflowing atlas; one text is offered as a name and as a Warn
        // label, so a scan reads it at both.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap + 20);
        LabelCandidate[] all = [.. names, names[3] with { Key = 9000, Priority = LabelPriority.Warn }];
        rig.Offer(source, all);
        rig.Rest();
        int trials = rig.Glyphs.RoomTrials, armed = 0;
        for (int i = 0; i < 20; i++)
        {
            rig.Offer(source, all);
            rig.Bridge.Frame(500);
            if (rig.DueAt is not null) armed++;
        }

        await Assert.That(rig.Glyphs.RoomTrials).IsEqualTo(trials);
        await Assert.That(armed).IsEqualTo(0);
    }

    [Test]
    [Arguments(256, true)]
    [Arguments(256, false)]
    [Arguments(4096, true)]
    public async Task A_Label_Too_Wide_Or_Measured_As_Nothing_Warns_Of_No_Full_Atlas(int maxAtlasSize, bool unmeasured)
    {
        // Two names in an atlas with room; the third is left out for good.
        var (rig, source, names) = Holding(maxAtlasSize, 3);
        if (unmeasured) rig.Bridge.LabelCharPx = double.NaN;
        names[2] = names[2] with { Text = new string('w', 300) };
        rig.Offer(source, names);
        rig.Rest();

        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(1);
        await Assert.That(rig.Warnings).IsEqualTo(0);
    }

    [Test]
    public async Task Position_Updates_In_A_Hold_Do_Not_Pack_The_Danger_Labels_Again()
    {
        // More Danger labels than the atlas holds; two change their texts, a
        // frame apart, then all move for ten frames in the trial's hold.
        var (rig, source, names) = Holding(512, Capacity(512) + 30);
        for (int i = 0; i < names.Length; i++) names[i] = names[i] with { Priority = LabelPriority.Danger };
        rig.Offer(source, names);
        rig.Rest();
        rig.Bridge.Clock += 4 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        for (int k = 0; k < 2; k++)
        {
            names[k] = Grown(names[k]);
            rig.Offer(source, names);
            rig.Bridge.Frame(16);
        }
        int checks = rig.Glyphs.UrgentFitChecks, trials = rig.Glyphs.RoomTrials;
        for (int f = 0; f < 10; f++)
        {
            rig.Offer(source, names.ToArray());
            rig.Bridge.Frame(16);
        }

        await Assert.That(checks).IsGreaterThan(0);
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsGreaterThan(0);
        await Assert.That(rig.Glyphs.UrgentFitChecks).IsEqualTo(checks);
        await Assert.That(rig.Glyphs.RoomTrials).IsEqualTo(trials);
        await Assert.That(rig.DueAt).IsNotNull();
    }

    [Test]
    public async Task A_Full_Atlas_After_A_Long_Rest_Warns_Again()
    {
        // The crowd leaves and the chart rests for an hour, no frame: the
        // next crowd is a new spell.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap + 20);
        rig.Rest();
        await Assert.That(rig.Warnings).IsEqualTo(1);
        rig.Offer(source, names[..5]);
        rig.Rest();
        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
        rig.Bridge.Clock += 3_600_000;
        rig.Offer(source, names);
        rig.Rest();

        await Assert.That(rig.Warnings).IsEqualTo(2);
    }

    [Test]
    [Arguments(5)]
    [Arguments(100)]
    public async Task An_Overflow_Under_Churning_Texts_Warns_Once_And_Soon(int extra)
    {
        // A text changes every 100 ms, so a compaction or a trial is often
        // due: the warning still comes, within the recovery time.
        var rnd = new Random(1);
        int cap = Capacity(512);
        var (rig, source, few) = Holding(512, 5);
        var names = Names(rig.Host, cap + extra);
        double start = rig.Bridge.Clock, first = double.PositiveInfinity;
        while (rig.Bridge.Clock - start < 60_000)
        {
            int i = rnd.Next(names.Length);
            names[i] = names[i] with { Text = Text(i, new string('q', rnd.Next(1, 15))) };
            rig.Offer(source, names);
            rig.Step(100);
            if (rig.Warnings > 0) first = Math.Min(first, rig.Bridge.Clock - start);
        }

        await Assert.That(few.Length).IsEqualTo(5);
        await Assert.That(first).IsLessThan(GlyphAtlas.FullRecoveredMs);
        await Assert.That(rig.Warnings).IsEqualTo(1);
    }

    [Test]
    public async Task No_Wake_Is_Armed_Once_The_Labels_That_Waited_Are_Gone()
    {
        // A name grown in a full atlas is taken in; within the hold of that
        // trial names leave: no label waits, nothing is due.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap);
        rig.Bridge.Clock += 2 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        names[3] = Grown(names[3]);
        rig.Offer(source, names);
        rig.Bridge.Frame(16);
        rig.Offer(source, names[..(cap - 5)]);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
        await Assert.That(rig.DueAt).IsNull();
    }

    [Test]
    public async Task A_Take_All_Compaction_Does_Not_Wait_For_An_Overflow_One_That_Is_Due()
    {
        // An overflowing atlas under churn has a compaction due seconds
        // away; then the names that wait and twelve short ones on the chart
        // leave. The one label still waiting is wider than their slots, and a
        // repack takes it in: it is made by the end of a trial's hold.
        int cap = Capacity(512), cases = 0;
        double worst = 0;
        for (int seed = 0; seed < 30; seed++)
        {
            var rnd = new Random(seed);
            var (rig, source, array) = Holding(512, cap + 6);
            var names = array.ToList();
            var wide = Name(rig.Host, 9000, "W" + new string('w', 50));
            bool farDue = false;
            for (int k = 0; k < 200 && !farDue; k++)
            {
                int i = rnd.Next(names.Count);
                names[i] = names[i] with { Text = Text(names[i].Key, new string('x', rnd.Next(1, 20))) };
                rig.Offer(source, [.. names, wide]);
                rig.Step(100);
                farDue = rig.DueAt - rig.Bridge.Clock > 2 * AtlasRoomSchedule.RoomTrialHoldMs;
            }
            if (!farDue) continue;
            names.RemoveAll(n => !rig.Held(n));
            for (int k = 0; k < 12; k++) names.Remove(names.First(n => n.Text.Length <= 12));
            rig.Offer(source, [.. names, wide]);
            rig.Bridge.Frame(16);
            if (rig.Glyphs.LeftOutCount == 0 || rig.DueAt is not { } due) continue;
            cases++;
            worst = Math.Max(worst, due - rig.Bridge.Clock);
        }

        await Assert.That(cases).IsGreaterThan(0);
        await Assert.That(worst).IsLessThanOrEqualTo(AtlasRoomSchedule.RoomTrialHoldMs);
    }

    [Test]
    [Arguments("Alarm 2", "Alarm 2")]
    [Arguments("Alarm 2", "Alarm XXXXXX")]
    [Arguments("A", "Alarm XXXXXXXXXXXXXXXXXXXX")]
    public async Task Danger_Labels_That_Alone_Overflow_The_Atlas_Do_Not_Compact_It_Per_Text(string even, string odd)
    {
        // Mostly Danger labels, more than the atlas holds, one changing its
        // text every frame.
        int cap = Capacity(GlyphAtlas.MinHeightPx);
        var (rig, source, _) = Holding(GlyphAtlas.MinHeightPx, 3);
        var alarms = Enumerable.Range(0, cap + 10)
            .Select(i => Name(rig.Host, 100 + i, "Alarm " + i.ToString(CultureInfo.InvariantCulture)) with { Priority = LabelPriority.Danger }).ToArray();
        rig.Offer(source, alarms);
        rig.Rest();
        int resets = rig.Bridge.LabelResets;
        double start = rig.Bridge.Clock;
        for (int i = 0; i < 200; i++)
        {
            alarms[2] = alarms[2] with { Text = i % 2 == 0 ? even : odd };
            rig.Offer(source, alarms);
            rig.Step(16);
        }

        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsGreaterThan(0);
        await Assert.That(rig.Bridge.LabelResets - resets)
            .IsLessThanOrEqualTo(1 + (int)((rig.Bridge.Clock - start) / AtlasRoomSchedule.RoomTrialHoldMs));
    }

    [Test]
    [Arguments(LabelPriority.Danger)]
    [Arguments(LabelPriority.Distress)]
    public async Task An_Alarm_Wider_Than_Every_Slot_Is_In_The_Atlas_In_Its_First_Frame(LabelPriority priority)
    {
        // A full atlas of short names; each frame one more alarm comes, wider
        // than any name's slot, and one name changes: a repack over the names
        // takes the alarm in at once, however short the time since the last,
        // and the frame draws once.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap);
        var alarms = new List<LabelCandidate>();
        int late = 0, mostDraws = 0;
        for (int i = 0; i < 12; i++)
        {
            int draws = rig.Bridge.LabelDrawCalls;
            names[i] = names[i] with { Text = "Wessel " + i.ToString(CultureInfo.InvariantCulture) };
            alarms.Add(Name(rig.Host, 9000 + i, Text(i, new string('m', 40))) with { Priority = priority });
            rig.Offer(source, [.. alarms, .. names]);
            rig.Bridge.Frame(16);
            late += alarms.Count(a => !rig.Held(a));
            mostDraws = Math.Max(mostDraws, rig.Bridge.LabelDrawCalls - draws);
        }

        await Assert.That(late).IsEqualTo(0);
        await Assert.That(mostDraws).IsEqualTo(1);
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_Waiting_Danger_Label_Takes_The_Slot_Of_One_That_Is_Downgraded()
    {
        // More Danger labels than the atlas holds. One that holds a slot as
        // wide as the first waiting one needs falls to Warn: the waiting one
        // is in the atlas in that frame.
        int cases = 0, waiting = 0;
        for (int seed = 0; seed < 40; seed++)
        {
            var rnd = new Random(seed);
            var rig = Make(GlyphAtlas.MinHeightPx);
            var alarms = Enumerable.Range(0, 60)
                .Select(i => Name(rig.Host, i, Text(i, new string('a', rnd.Next(1, 20)))) with { Priority = LabelPriority.Danger }).ToList();
            var source = new FakeLabelSource(alarms.ToArray());
            rig.Glyphs.AddSource(source);
            rig.Rest();
            int first = alarms.FindIndex(a => !rig.Held(a));
            if (first < 0) continue;
            var left = alarms[first];
            int at = alarms.FindIndex(a => rig.Held(a) && a.Text.Length >= left.Text.Length);
            if (at < 0) continue;
            cases++;
            alarms[at] = alarms[at] with { Priority = LabelPriority.Warn };
            rig.Offer(source, alarms.ToArray());
            rig.Bridge.Frame(16);
            if (!rig.Held(left)) waiting++;
        }

        await Assert.That(cases).IsGreaterThan(10);
        await Assert.That(waiting).IsEqualTo(0);
    }

    // How many labels of random widths about fill an atlas of the least
    // height, beside the empty pill each look keeps in it: a look more
    // leaves room for fewer.
    private static int NearlyFull(Random rnd) => rnd.Next(12, 25);

    [Test]
    public async Task Danger_Labels_That_Fit_Packed_By_Size_Are_All_In_The_Atlas()
    {
        // Danger labels of random widths filling the atlas. Offered widest
        // first, a fresh atlas packs them by size; when that holds them all,
        // so does one they are offered to in any order.
        int cases = 0, late = 0;
        for (int seed = 0; seed < 400; seed++)
        {
            var rnd = new Random(seed);
            var texts = Enumerable.Range(0, NearlyFull(rnd)).Select(i => Text(i, new string('a', rnd.Next(1, 25)))).ToArray();
            if (LeftOut(texts.OrderByDescending(t => t.Length)) > 0) continue;
            cases++;
            if (LeftOut(texts) > 0) late++;
        }

        await Assert.That(cases).IsGreaterThan(10);
        await Assert.That(late).IsEqualTo(0);

        // The Danger labels left out in the first frame.
        static int LeftOut(IEnumerable<string> texts)
        {
            var rig = Make(GlyphAtlas.MinHeightPx);
            rig.Glyphs.AddSource(new FakeLabelSource(
                texts.Select((t, i) => Name(rig.Host, i, t) with { Priority = LabelPriority.Danger }).ToArray()));
            rig.Bridge.Frame(16);
            return rig.Glyphs.LeftOutDangerCount;
        }
    }

    [Test]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(6)]
    [Arguments(30)]
    public async Task Danger_Labels_That_Do_Not_All_Fit_Try_A_Repack_At_Most_Once_A_Hold(int extra)
    {
        // More Danger labels than the atlas holds, one changing its text
        // every frame.
        var rnd = new Random(1);
        int cap = Capacity(GlyphAtlas.MinHeightPx);
        var (rig, source, _) = Holding(GlyphAtlas.MinHeightPx, 3);
        var alarms = Names(rig.Host, cap + extra).Select(n => n with { Priority = LabelPriority.Danger }).ToArray();
        rig.Offer(source, alarms);
        rig.Rest();
        int trials = rig.Glyphs.RoomTrials;
        double start = rig.Bridge.Clock;
        for (int i = 0; i < 300; i++)
        {
            alarms[2] = alarms[2] with { Text = Text(2, new string('x', rnd.Next(1, 15))) };
            rig.Offer(source, alarms);
            rig.Step(16);
        }

        // One per hold, and one after the shorter hold of a compaction.
        int holds = 1 + (int)((rig.Bridge.Clock - start) / AtlasRoomSchedule.RoomTrialHoldMs);
        await Assert.That(rig.Glyphs.RoomTrials - trials).IsLessThanOrEqualTo(2 * holds);

        // A Distress label waits for no hold.
        var mob = Name(rig.Host, 9000, "MOB " + new string('m', 20)) with { Priority = LabelPriority.Distress };
        rig.Offer(source, [mob, .. alarms]);
        rig.Bridge.Frame(16);
        await Assert.That(rig.Held(mob)).IsTrue();
    }

    [Test]
    [Arguments(16)]
    [Arguments(300)]
    [Arguments(700)]
    public async Task Distress_Labels_Over_A_Danger_Overflow_Are_Each_In_The_Atlas_In_Their_First_Frame(int ms)
    {
        // More Danger labels than the atlas holds; then Distress labels wider
        // than every slot, one after the other within a second.
        int cap = Capacity(GlyphAtlas.MinHeightPx);
        var (rig, source, _) = Holding(GlyphAtlas.MinHeightPx, 3);
        var alarms = Names(rig.Host, 2 * cap).Select(n => n with { Priority = LabelPriority.Danger }).ToArray();
        rig.Offer(source, alarms);
        rig.Rest();
        var mobs = new List<LabelCandidate>();
        int late = 0;
        for (int i = 0; i < 4; i++)
        {
            mobs.Add(Name(rig.Host, 9000 + i, Text(i, new string('m', 20 + 4 * i))) with { Priority = LabelPriority.Distress });
            rig.Offer(source, [.. mobs, .. alarms]);
            rig.Bridge.Frame(ms);
            late += mobs.Count(m => !rig.Held(m));
        }

        await Assert.That(late).IsEqualTo(0);
        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsGreaterThan(0);
    }

    [Test]
    public async Task Distress_Labels_That_Fit_Packed_By_Size_Are_All_In_Over_A_Danger_Overflow()
    {
        // Distress labels of random widths that nearly fill the atlas, and
        // more Danger labels than the rest holds. When the Distress labels
        // alone fit, offered widest first, none is out in the first frame,
        // and no empty pill is either.
        int cases = 0, late = 0;
        for (int seed = 0; seed < 400; seed++)
        {
            var rnd = new Random(seed);
            var texts = Enumerable.Range(0, NearlyFull(rnd)).Select(i => Text(i, new string('a', rnd.Next(1, 25)))).ToArray();
            if (DistressOut(texts.OrderByDescending(t => t.Length), dangers: 0) > 0) continue;
            cases++;
            if (DistressOut(texts, dangers: 40) > 0) late++;
        }

        await Assert.That(cases).IsGreaterThan(10);
        await Assert.That(late).IsEqualTo(0);

        // The Distress labels left out in the first frame.
        static int DistressOut(IEnumerable<string> texts, int dangers)
        {
            var rig = Make(GlyphAtlas.MinHeightPx);
            var mobs = texts.Select((t, i) => Name(rig.Host, i, t) with { Priority = LabelPriority.Distress }).ToArray();
            var alarms = Enumerable.Range(1000, dangers)
                .Select(i => Name(rig.Host, i, Text(i, new string('d', i % 7))) with { Priority = LabelPriority.Danger });
            rig.Glyphs.AddSource(new FakeLabelSource([.. mobs, .. alarms]));
            rig.Bridge.Frame(16);
            return mobs.Count(m => !rig.Held(m)) + Enum.GetValues<LabelLook>().Count(l => rig.Glyphs.EmptyPill(l) == default);
        }
    }

    [Test]
    public async Task A_Rebuild_Repacked_For_Alarms_In_Its_Frame_Draws_Once()
    {
        // Danger labels that fit by size but not by priority: a theme change
        // rebuilds by priority, then repacks, in one frame.
        int repacked = 0, mostDraws = 0;
        for (int seed = 0; seed < 200; seed++)
        {
            var rnd = new Random(seed);
            var rig = Make(GlyphAtlas.MinHeightPx);
            var alarms = Enumerable.Range(0, NearlyFull(rnd))
                .Select(i => Name(rig.Host, i, Text(i, new string('a', rnd.Next(1, 25)))) with { Priority = LabelPriority.Danger }).ToArray();
            rig.Glyphs.AddSource(new FakeLabelSource(alarms));
            rig.Rest();
            long version = rig.Glyphs.Version;
            int draws = rig.Bridge.LabelDrawCalls;
            rig.Glyphs.ThemeChanged();
            rig.Bridge.Frame(16);
            if (rig.Glyphs.Version - version < 2) continue;
            repacked++;
            mostDraws = Math.Max(mostDraws, rig.Bridge.LabelDrawCalls - draws);
        }

        await Assert.That(repacked).IsGreaterThan(5);
        await Assert.That(mostDraws).IsEqualTo(1);
    }

    [Test]
    public async Task A_Warn_Label_That_Compacts_The_Stale_Share_Costs_No_Name_Its_Slot()
    {
        // Names of random widths fill the atlas; an eighth and more of it
        // goes stale in scattered slots as Warn labels too wide for them come.
        int compacted = 0, lost = 0;
        for (int seed = 0; seed < 100; seed++)
        {
            var rnd = new Random(seed);
            var rig = Make(GlyphAtlas.MinHeightPx);
            var names = Enumerable.Range(0, 60).Select(i => Name(rig.Host, i, Text(i, new string('n', rnd.Next(1, 12))))).ToArray();
            var source = new FakeLabelSource(names);
            rig.Glyphs.AddSource(source);
            rig.Rest();
            rig.Bridge.Clock += 2 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
            var stay = names.Where(rig.Held).Where(_ => rnd.Next(5) > 0).ToList();
            var warns = Enumerable.Range(0, 6)
                .Select(i => Name(rig.Host, 9000 + i, Text(i, new string('w', 30))) with { Priority = LabelPriority.Warn });
            int resets = rig.Bridge.LabelResets;
            rig.Offer(source, [.. warns, .. stay]);
            rig.Bridge.Frame(16);
            if (rig.Bridge.LabelResets > resets) compacted++;
            lost += stay.Count(n => !rig.Held(n));
        }

        await Assert.That(compacted).IsGreaterThan(10);
        await Assert.That(lost).IsEqualTo(0);
    }

    [Test]
    public async Task An_Alarm_Takes_The_Narrowest_Slot_Of_The_Lowest_Labels()
    {
        // A full atlas, its first name wide: an alarm as narrow as the others
        // takes one of theirs.
        int cap = Capacity(512);
        var rig = Make(512);
        var names = Names(rig.Host, cap + 20);
        names[0] = names[0] with { Text = Text(0, new string('w', 30)) };
        var source = new FakeLabelSource(names);
        rig.Glyphs.AddSource(source);
        rig.Rest();
        int resets = rig.Bridge.LabelResets;
        var alarm = Name(rig.Host, 9000, "Alarm 100") with { Priority = LabelPriority.Danger };
        await Assert.That(rig.Held(names[0])).IsTrue();
        rig.Offer(source, [alarm, .. names]);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Held(alarm)).IsTrue();
        await Assert.That(rig.Held(names[0])).IsTrue();
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
    }

    [Test]
    public async Task A_Label_That_Loses_Its_Slot_To_An_Alarm_Moves_To_A_Stale_One_In_That_Frame()
    {
        // As many labels as the atlas holds, one of them wide.
        LabelCandidate[] names = [];
        for (int n = 10; ; n++)
        {
            var full = Make(512);
            var more = Names(full.Host, n);
            more[0] = more[0] with { Text = Text(0, new string('w', 30)) };
            full.Glyphs.AddSource(new FakeLabelSource(more));
            full.Rest();
            if (full.Glyphs.LeftOutCount > 0) break;
            names = more;
        }
        var rig = Make(512);
        var source = new FakeLabelSource(names);
        rig.Glyphs.AddSource(source);
        rig.Rest();
        // The wide one goes; short ones come, into the free room, until one
        // takes its slot. Then a short slot goes stale as an alarm comes that
        // only the wide slot holds.
        rig.Glyphs.TryGetRect(names[0].Text, names[0].Look, out var wide);
        var others = names[1..].ToList();
        LabelCandidate moved = default;
        var rect = default(AtlasRect);
        for (int i = 0; i < 100 && (rect.U0, rect.V0) != (wide.U0, wide.V0); i++)
        {
            moved = Name(rig.Host, 9100 + i, Text(i, "")) with { Priority = LabelPriority.Poi };
            others.Add(moved);
            rig.Offer(source, others.ToArray());
            rig.Bridge.Frame(16);
            rig.Glyphs.TryGetRect(moved.Text, moved.Look, out rect);
        }
        int resets = rig.Bridge.LabelResets;
        await Assert.That((rect.U0, rect.V0)).IsEqualTo((wide.U0, wide.V0));
        var alarm = Name(rig.Host, 9001, Text(1, new string('m', 28))) with { Priority = LabelPriority.Danger };
        rig.Offer(source, [alarm, .. others[1..]]);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Held(alarm)).IsTrue();
        await Assert.That(rig.Held(moved)).IsTrue();
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
    }

    [Test]
    public async Task Failing_Calls_Restores_And_Size_Changes_Leave_The_Atlas_As_The_Texture_Holds_It()
    {
        // Random faults between changes: calls that throw, contexts lost,
        // another largest size, themes, empty spells. After each the atlas
        // says of every label what the texture holds, no Danger label is out
        // and the engine comes to rest.
        for (int seed = 0; seed < 10; seed++)
        {
            var rnd = new Random(seed);
            var rig = Make(512);
            var bridge = rig.Bridge;
            long next = 0;
            LabelCandidate New() => Mixed(rig.Host, next, Text(next++, new string('a', rnd.Next(1, 25))),
                rnd.Next(12) == 0 ? LabelPriority.Danger : (LabelPriority)rnd.Next(5));
            var names = Enumerable.Range(0, 120).Select(_ => New()).ToList();
            var source = new FakeLabelSource(names.ToArray());
            rig.Glyphs.AddSource(source);
            for (int step = 0; step < 100; step++)
            {
                int op = rnd.Next(13);
                for (int c = rnd.Next(4); c > 0; c--)
                {
                    int i = rnd.Next(names.Count);
                    names[i] = Mixed(rig.Host, names[i].Key, Text(names[i].Key, new string('c', rnd.Next(1, 25))), names[i].Priority);
                }
                if (op < 4) names.Add(New());
                else if (op < 7 && names.Count > 50) names.RemoveAt(rnd.Next(names.Count));
                else if (op == 7) rig.Glyphs.ThemeChanged();
                else if (op == 8)
                {
                    bridge.MaxAtlasSizePx = rnd.Next(2) == 0 ? 512 : 1024;
                    rig.Glyphs.ThemeChanged();
                }
                else if (op == 9) bridge.ThrowOnDrawLabels = true;
                else if (op == 10) bridge.ThrowOnMeasureLabels = true;
                else if (op == 12)
                {
                    rig.Host.OnContextLost(bridge.Clock);
                    bridge.Clock += rnd.Next(3000);
                    rig.Host.OnContextRestored(bridge.Clock);
                }
                rig.Offer(source, op == 11 ? [] : names.ToArray());
                for (int f = rnd.Next(1, 4); f > 0 && bridge.FrameRequested; f--)
                {
                    try
                    {
                        bridge.Frame(rnd.Next(2) == 0 ? 16 : 700);
                    }
                    catch (InvalidOperationException) when (bridge.ThrowOnDrawLabels || bridge.ThrowOnMeasureLabels)
                    {
                        // The fault asked for; the next frame starts over.
                    }
                }
                bridge.ThrowOnDrawLabels = bridge.ThrowOnMeasureLabels = false;
                rig.Offer(source, names.ToArray());
                rig.Rest();

                if (rig.Glyphs.LeftOutDangerCount > 0) throw new InvalidOperationException($"seed {seed} step {step}: a Danger label is out");
                foreach (var n in names)
                {
                    if (!rig.Glyphs.TryGetRect(n.Text, n.Look, out var rect)) continue;
                    int x = (int)Math.Round(rect.U0 * rig.Glyphs.WidthPx), y = (int)Math.Round(rect.V0 * rig.Glyphs.HeightPx);
                    if (!bridge.LabelSlots.Any(slot => slot.Text == n.Text && slot.X == x && slot.Y == y))
                        throw new InvalidOperationException($"seed {seed} step {step} op {op}: '{n.Text}' is not in the texture at {x},{y}");
                }
            }
            await Assert.That(rig.DueAt).IsNull();
        }
    }
}

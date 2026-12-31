using System.Collections.Concurrent;
using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Tests.Engine.Map;
using static OnaPlotter.Tests.Engine.GlyphAtlasRoomRig;
using Rig = OnaPlotter.Tests.Engine.GlyphAtlasRoomRig;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlyphAtlas"/>'s room at its largest size. A label with no free
/// room and no stale slot that fits waits; a compaction takes waiting labels
/// in when a repack keeps every label that holds a slot, at a bounded rate,
/// the host waking for one held back.
/// </summary>
public class GlyphAtlasRoomTests
{
    private static LabelCandidate[] Names(GlEngineHost host, int count) =>
        Enumerable.Range(0, count).Select(i => Name(host, i, "Vessel " + i.ToString(CultureInfo.InvariantCulture))).ToArray();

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

    // The most names "Vessel 0".. the atlas holds with none left out; counted
    // once per size, as it takes a rig per name.
    private static readonly ConcurrentDictionary<int, int> Capacities = new();

    private static int Capacity(int maxAtlasSize) => Capacities.GetOrAdd(maxAtlasSize, CountCapacity);

    private static int CountCapacity(int maxAtlasSize)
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
    public async Task A_Name_Growing_And_Shrinking_Back_Warns_Of_No_Full_Atlas()
    {
        int count = Capacity(512);
        var (rig, source, names) = Holding(512, count);
        var grown = names.ToArray();
        grown[3] = Grown(grown[3]);
        for (int step = 0; step < 20; step++)
        {
            rig.Offer(source, step % 2 == 0 ? grown : names);
            rig.Bridge.Settle(max: 200, stepMs: 16);
            rig.Bridge.Clock += 300;
        }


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
    public async Task Position_Updates_Over_An_Overflowing_Atlas_Repack_Nothing_And_Leave_No_Wake()
    {
        // A position update a frame (same texts, a new LabelVersion) over an
        // overflowing atlas with a stale slot.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap + 20);
        names[0] = Grown(names[0]);
        rig.Offer(source, names);
        rig.Bridge.Settle(max: 200);
        names[1] = Grown(names[1]);
        rig.Offer(source, names);
        rig.Bridge.Settle(max: 200);
        for (int i = 0; i < 60; i++)
        {
            rig.Offer(source, names);
            rig.Bridge.Frame(16);
        }
        rig.Rest();
        int resets = rig.Bridge.LabelResets;
        for (int i = 0; i < 20; i++)
        {
            rig.Offer(source, names);
            rig.Bridge.Frame(500);
        }

        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
        await Assert.That(rig.DueAt).IsNull();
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
        rig.Bridge.Frame(16);
        // Taken in with one still out: a repack in the new order is due.
        await Assert.That(rig.DueAt).IsNotNull();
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

        // Left out now: a new version of its source asks no more.
        rig.Offer(source, [.. names, Name(rig.Host, 9000, "Late")]);
        rig.Rest();
        await Assert.That(asked).IsEqualTo(1 + GlyphAtlas.EmptyMeasureRetries);
    }

    [Test]
    public async Task A_Text_Offered_At_Two_Priorities_Is_Not_Repacked_For_Position_Updates()
    {
        // An overflowing atlas; one text is offered as a name and as a Warn
        // label, so a scan reads it at both.
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap + 20);
        LabelCandidate[] all = [.. names, names[3] with { Key = 9000, Priority = LabelPriority.Warn }];
        rig.Offer(source, all);
        rig.Rest();
        int resets = rig.Bridge.LabelResets, armed = 0;
        for (int i = 0; i < 20; i++)
        {
            rig.Offer(source, all);
            rig.Bridge.Frame(500);
            if (rig.DueAt is not null) armed++;
        }

        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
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
    public async Task Position_Updates_Over_A_Danger_Overflow_Repack_Nothing()
    {
        // More Danger labels than the atlas holds; two change their texts, a
        // frame apart, then all move for ten frames.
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
        int resets = rig.Bridge.LabelResets;
        for (int f = 0; f < 10; f++)
        {
            rig.Offer(source, names.ToArray());
            rig.Bridge.Frame(16);
        }

        await Assert.That(rig.Glyphs.LeftOutDangerCount).IsGreaterThan(0);
        await Assert.That(rig.Bridge.LabelResets).IsEqualTo(resets);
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
    public async Task A_Take_All_Compaction_Does_Not_Wait_For_An_Overflow_One_That_Is_Due()
    {
        // An overflowing atlas under churn has a compaction due seconds
        // away; then the names that wait and twelve short ones on the chart
        // leave. The one label still waiting is wider than their slots, and a
        // repack takes it in: it is made by the end of a trial's hold.
        int cap = Capacity(512), cases = 0;
        for (int seed = 0; seed < 10; seed++)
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
            await Assert.That(due - rig.Bridge.Clock).IsLessThanOrEqualTo(AtlasRoomSchedule.RoomTrialHoldMs).Because($"seed {seed}");
        }

        await Assert.That(cases).IsGreaterThan(0);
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
    public async Task An_Alarm_That_Fits_Once_Another_Has_Its_Slot_Is_In_The_Atlas_In_Its_First_Frame()
    {
        // Alarms fill the atlas but for 12 slot units beside the empty pills
        // and a whole row of 16. Two hold 4 and 6 units there, names the
        // rest. Then alarms of 8 and 10 come. Packed behind the two that hold
        // slots (4 + 6, 8) only the first finds room; it reads before them,
        // so the next packing (8 + 4, 6 + 10) takes the other in as well.
        var rig = Make(GlyphAtlas.MinHeightPx);
        LabelCandidate Alarm(int key, int units) =>
            Name(rig.Host, key, Text(key, "").PadRight((units * GlyphAtlas.SlotQuantumPx - 14) / 6, 'a')) with { Priority = LabelPriority.Distress };
        LabelCandidate[] rows = [.. Enumerable.Range(0, 4).Select(i => Alarm(100 + i, 16))];
        LabelCandidate[] held = [Alarm(2, 4), Alarm(3, 6)];
        LabelCandidate[] came = [Alarm(1, 8), Alarm(4, 10)];
        var names = Enumerable.Range(0, 60).Select(i => Name(rig.Host, 200 + i, Text(200 + i, ""))).ToArray();
        var source = new FakeLabelSource([.. rows, .. held, .. names]);
        rig.Glyphs.AddSource(source);
        rig.Rest();
        await Assert.That(rig.Out([.. rows, .. held])).IsEmpty();
        int draws = rig.Bridge.LabelDrawCalls;

        rig.Offer(source, [.. rows, came[0], .. held, came[1], .. names]);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Out([.. rows, .. held, .. came])).IsEmpty();
        await Assert.That(rig.Bridge.LabelDrawCalls - draws).IsEqualTo(1);
    }

    [Test]
    public async Task A_Waiting_Danger_Label_Takes_The_Slot_Of_One_That_Is_Downgraded()
    {
        // More Danger labels than the atlas holds. One that holds a slot as
        // wide as the first waiting one needs falls to Warn: fewer wait after
        // that frame, it or others in its place.
        int cases = 0, inPlace = 0;
        for (int seed = 0; seed < 15; seed++)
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
            int before = rig.Glyphs.LeftOutDangerCount;
            long version = rig.Glyphs.Version;
            alarms[at] = alarms[at] with { Priority = LabelPriority.Warn };
            rig.Offer(source, alarms.ToArray());
            rig.Bridge.Frame(16);
            await Assert.That(rig.Glyphs.LeftOutDangerCount).IsLessThan(before).Because($"seed {seed}");
            if (rig.Glyphs.Version == version) inPlace++;
        }

        await Assert.That(cases).IsGreaterThan(5);
        // Where the slot fits it is taken as it is, without a rebuild.
        await Assert.That(inPlace).IsGreaterThan(cases / 4);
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
    public async Task A_Warn_Label_That_Compacts_The_Stale_Share_Costs_No_Name_Its_Slot()
    {
        // Names of random widths fill the atlas; an eighth and more of it
        // goes stale in scattered slots as Warn labels too wide for them come.
        int compacted = 0;
        for (int seed = 0; seed < 25; seed++)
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
            await Assert.That(rig.Out(stay)).IsEmpty().Because($"seed {seed}");
        }

        await Assert.That(compacted).IsGreaterThan(5);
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

    // Time passing: the wake that falls due brings its frame.
    private static void Pass(Rig rig, double ms)
    {
        rig.Bridge.Clock += ms;
        if (rig.Bridge.WakeDueAt is { } due && due <= rig.Bridge.Clock) rig.Bridge.FireWake();
        rig.Bridge.Settle(max: 10);
    }

    // A full atlas that just took a grown name in, then has another grown
    // one and more new names than fit: its compaction is due in seconds.
    private static (Rig Rig, FakeLabelSource Source, LabelCandidate[] Names, LabelCandidate[] Extra) Overflowing()
    {
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap);
        rig.Bridge.Clock += 2 * AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;
        names[3] = Grown(names[3]);
        rig.Offer(source, names);
        rig.Bridge.Frame(16);
        names[4] = Grown(names[4]);
        var extra = Enumerable.Range(9000, 8).Select(i => Name(rig.Host, i, "Vessel " + i.ToString(CultureInfo.InvariantCulture))).ToArray();
        rig.Offer(source, [.. names, .. extra]);
        rig.Bridge.Frame(16);
        for (int i = 0; i < 12; i++) Pass(rig, 100);
        return (rig, source, names, extra);
    }

    [Test]
    public async Task Waiting_Labels_That_Go_Bring_The_Compaction_Forward()
    {
        var (rig, source, names, extra) = Overflowing();
        await Assert.That(rig.Held(names[4])).IsFalse();
        await Assert.That(rig.DueAt!.Value - rig.Bridge.Clock).IsGreaterThan(AtlasRoomSchedule.RoomTrialHoldMs);

        rig.Offer(source, names);
        for (int i = 0; i < 12; i++) Pass(rig, 100);

        await Assert.That(rig.Held(names[4])).IsTrue();
    }

    [Test]
    public async Task With_Every_Waiting_Label_Gone_Nothing_Is_Due()
    {
        var (rig, source, names, _) = Overflowing();
        await Assert.That(rig.DueAt).IsNotNull();

        rig.Offer(source, [.. names.Where((_, i) => i != 4)]);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Glyphs.LeftOutCount).IsEqualTo(0);
        await Assert.That(rig.DueAt).IsNull();
    }

    [Test]
    public async Task A_Stale_Share_Takes_A_Wide_Name_In_Despite_The_Hold()
    {
        int cap = Capacity(512);
        var (rig, source, names) = Holding(512, cap);
        var wide = Name(rig.Host, 9000, "W" + new string('w', 40));
        rig.Offer(source, [.. names, wide]);
        rig.Bridge.Frame(16);
        await Assert.That(rig.Held(wide)).IsFalse();

        // A quarter of the names leave: no one slot takes the wide one.
        rig.Offer(source, [.. names.Skip(cap / 4), wide]);
        rig.Bridge.Frame(16);

        await Assert.That(rig.Held(wide)).IsTrue();
    }
}

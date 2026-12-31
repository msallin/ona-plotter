using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlyphSlots"/>: which slot a label gets, whose it may take, and
/// when a repack is worth it. Boxes are one row high and so many slot units
/// wide.
/// </summary>
public class GlyphSlotsTests
{
    private const int RowPx = 20;

    /// <summary>Slots in a texture at most so many units wide and rows
    /// high.</summary>
    private sealed class Rig
    {
        private readonly List<GlyphEntry> _entries = [];
        private long _generation = 1;

        public Rig(int units, int rows)
        {
            Slots.SetLargest(units * GlyphAtlas.SlotQuantumPx, rows * RowPx);
            Slots.BeginScan(_generation);
        }

        public GlyphSlots Slots { get; } = new();

        public ReadOnlySpan<GlyphEntry> Entries => _entries.ToArray();

        /// <summary>A live label read after those before it.</summary>
        public GlyphEntry Label(LabelPriority priority, int units, int rows = 1)
        {
            var e = new GlyphEntry
            {
                Text = $"{priority} {units}",
                Priority = priority,
                W = units * GlyphAtlas.SlotQuantumPx - 2 * GlyphAtlas.PaddingPx,
                H = rows * RowPx - 2 * GlyphAtlas.PaddingPx,
                LastSeen = _generation,
                Sequence = _entries.Count,
            };
            _entries.Add(e);
            return e;
        }

        public void Repack() => Slots.Repack(Slots.LiveInOrder(Entries, GlyphSlots.RebuildOrder), 1);

        /// <summary>The next scan, in which the sources offer all live labels
        /// but <paramref name="gone"/>.</summary>
        public void Leave(params GlyphEntry[] gone)
        {
            Slots.BeginScan(++_generation);
            foreach (var e in _entries)
            {
                if (e.LastSeen == _generation - 1 && !gone.Contains(e)) e.LastSeen = _generation;
                else if (e.Resident) Slots.AddStale(e);
            }
        }

        /// <summary>Places a label as the atlas does, in this frame's
        /// batch.</summary>
        public (SlotResult Result, GlyphEntry? Displaced) Place(GlyphEntry e)
        {
            e.Queued = true;
            return (Slots.Place(e, Entries, out var displaced), displaced);
        }
    }

    [Test]
    public async Task Stale_Slots_Go_Lower_Labels_First_Then_The_Narrowest_Then_The_Least_Recently_Offered()
    {
        var rig = new Rig(units: 14, rows: 3);
        var danger = rig.Label(LabelPriority.Danger, 3);
        var tall = rig.Label(LabelPriority.Poi, 14, rows: 2);
        var wide = rig.Label(LabelPriority.Poi, 4);
        var newer = rig.Label(LabelPriority.Poi, 3);
        var older = rig.Label(LabelPriority.Poi, 3);
        rig.Repack();
        await Assert.That(rig.Slots.ResidentCount).IsEqualTo(5);
        rig.Leave(danger, older);
        rig.Leave(tall, wide, newer);

        // One unit is free: it goes before any stale slot.
        await Assert.That(rig.Place(rig.Label(LabelPriority.Poi, 1))).IsEqualTo((SlotResult.Placed, null));
        foreach (var victim in (GlyphEntry[])[older, newer, wide, danger])
        {
            var slot = (victim.SlotX, victim.SlotY, victim.SlotW, victim.SlotH);
            var label = rig.Label(LabelPriority.Poi, 3);
            await Assert.That(rig.Place(label)).IsEqualTo((SlotResult.Placed, victim));
            await Assert.That((label.SlotX, label.SlotY, label.SlotW, label.SlotH)).IsEqualTo(slot);
            await Assert.That((label.Resident, victim.Resident)).IsEqualTo((true, false));
        }
        // What is left stale is too tall a slot for a label of one row, and
        // more than the share that is worth a compaction.
        await Assert.That(rig.Place(rig.Label(LabelPriority.Poi, 3))).IsEqualTo((SlotResult.NeedsCompaction, null));
    }

    [Test]
    public async Task An_Alarm_Takes_The_Slot_Of_The_Lowest_Label_And_Then_The_Narrowest_Never_Of_Its_Own_Priority()
    {
        var rig = new Rig(units: 13, rows: 1);
        var danger = rig.Label(LabelPriority.Danger, 3);
        var vessel = rig.Label(LabelPriority.NamedVessel, 3);
        var wide = rig.Label(LabelPriority.Poi, 4);
        var narrow = rig.Label(LabelPriority.Poi, 3);
        rig.Repack();

        foreach (var victim in (GlyphEntry[])[narrow, wide, vessel])
            await Assert.That(rig.Place(rig.Label(LabelPriority.Danger, 3))).IsEqualTo((SlotResult.Placed, victim));
        await Assert.That(rig.Place(rig.Label(LabelPriority.Danger, 3))).IsEqualTo((SlotResult.LeftOut, null));
        // A Distress label also takes a Danger one's, but none given in this frame.
        await Assert.That(rig.Place(rig.Label(LabelPriority.Distress, 3))).IsEqualTo((SlotResult.Placed, danger));
        await Assert.That(rig.Place(rig.Label(LabelPriority.Distress, 3))).IsEqualTo((SlotResult.LeftOut, null));
        await Assert.That(rig.Slots.ResidentCount).IsEqualTo(4);
    }

    [Test]
    public async Task A_Lower_Label_Takes_No_Live_Slot()
    {
        var rig = new Rig(units: 3, rows: 1);
        rig.Label(LabelPriority.Poi, 3);
        rig.Repack();
        var warn = rig.Label(LabelPriority.Warn, 3);

        await Assert.That(rig.Place(warn)).IsEqualTo((SlotResult.LeftOut, null));
        await Assert.That((warn.LeftOut, warn.LeftOutPriority)).IsEqualTo((true, LabelPriority.Warn));
        await Assert.That(rig.Slots.Waits(warn)).IsTrue();
    }

    [Test]
    [Arguments(15, false)]
    [Arguments(14, true)]
    public async Task A_Lower_Label_Compacts_The_Largest_Texture_Once_An_Eighth_Of_It_Is_Stale(int kept, bool compacts)
    {
        // 16 labels of a unit; the new one fits none of their slots.
        var rig = new Rig(units: 16, rows: 1);
        GlyphEntry[] labels = [.. Enumerable.Range(0, 16).Select(_ => rig.Label(LabelPriority.Poi, 1))];
        rig.Repack();
        rig.Leave(labels[kept..]);

        await Assert.That(rig.Place(rig.Label(LabelPriority.Warn, 2))).IsEqualTo((compacts ? SlotResult.NeedsCompaction : SlotResult.LeftOut, null));
    }

    [Test]
    public async Task A_Texture_That_Can_Grow_Is_Compacted_Before_A_Live_Label_Loses_Its_Slot()
    {
        var rig = new Rig(units: 1, rows: 100);
        for (int i = 0; i < GlyphAtlas.MinHeightPx / RowPx; i++) rig.Label(LabelPriority.Poi, 1);
        rig.Slots.SetLargest(GlyphAtlas.SlotQuantumPx, GlyphAtlas.MinHeightPx);
        rig.Repack();
        rig.Slots.SetLargest(GlyphAtlas.SlotQuantumPx, 2 * GlyphAtlas.MinHeightPx);
        var alarm = rig.Label(LabelPriority.Danger, 1);

        await Assert.That(rig.Place(alarm)).IsEqualTo((SlotResult.NeedsCompaction, null));
        // It is no label a repack at this size could help.
        await Assert.That(rig.Slots.Waiting(rig.Entries)).IsEqualTo(default(LabelTally));
    }

    [Test]
    [Arguments(4, 1)]
    [Arguments(3, 2)]
    public async Task A_Label_Larger_Than_The_Largest_Texture_Is_Left_Out_And_Waits_For_No_Room(int units, int rows)
    {
        var rig = new Rig(units: 3, rows: 1);
        rig.Label(LabelPriority.Poi, 3);
        rig.Repack();
        var alarm = rig.Label(LabelPriority.Distress, units, rows);

        await Assert.That(rig.Place(alarm)).IsEqualTo((SlotResult.LeftOut, null));
        await Assert.That(rig.Slots.Waits(alarm)).IsFalse();
        rig.Slots.Trial(rig.Entries, default, out var missed);
        await Assert.That(missed.All).IsEqualTo(0);
    }

    [Test]
    public async Task A_Trial_Packs_The_Labels_As_The_Repack_Will_And_Moves_None()
    {
        // Two labels of 3 units gone, apart: a repack makes one room of them.
        var rig = new Rig(units: 12, rows: 1);
        GlyphEntry[] labels = [.. Enumerable.Range(0, 4).Select(_ => rig.Label(LabelPriority.Poi, 3))];
        rig.Repack();
        rig.Leave(labels[0], labels[2]);
        var wide = rig.Label(LabelPriority.NamedVessel, 6);
        int at = labels[3].SlotX;

        var order = rig.Slots.Trial(rig.Entries, new LabelTally(0, 0, 1), out var missed);

        await Assert.That(missed.All).IsEqualTo(0);
        // The labels holding a slot first, whatever their priority.
        await Assert.That(order!).IsEquivalentTo([labels[1], labels[3], wide], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That((labels[3].SlotX, wide.Resident)).IsEqualTo((at, false));
        foreach (var e in labels) rig.Slots.Unassign(e);
        rig.Slots.Repack(order!, 1);
        await Assert.That(order!.All(e => e.Resident)).IsTrue();
    }

    [Test]
    [Arguments(LabelPriority.NamedVessel, false)]
    [Arguments(LabelPriority.Danger, true)]
    [Arguments(LabelPriority.Distress, true)]
    public async Task A_Repack_That_Costs_A_Label_Its_Slot_Is_Worth_It_For_An_Alarm_Alone(LabelPriority priority, bool worth)
    {
        var rig = new Rig(units: 6, rows: 1);
        rig.Label(LabelPriority.Poi, 3);
        rig.Label(LabelPriority.Poi, 3);
        rig.Repack();
        rig.Label(priority, 6);

        var order = rig.Slots.Trial(rig.Entries, rig.Slots.Waiting(rig.Entries), out _);

        await Assert.That(order is not null).IsEqualTo(worth);
    }

    [Test]
    [Arguments(10, 256)]
    [Arguments(11, 512)]
    public async Task A_Repack_Sizes_The_Texture_To_Its_Labels_With_A_Quarter_To_Spare(int rows, int height)
    {
        // 10 rows are 200 px, 250 with the quarter; 11 are 220 and 275.
        var rig = new Rig(units: 2, rows: 100);
        GlyphEntry[] labels = [.. Enumerable.Range(0, rows).Select(_ => rig.Label(LabelPriority.Poi, 2))];

        rig.Slots.Repack(rig.Slots.LiveInOrder(rig.Entries, GlyphSlots.RebuildOrder), 2);

        await Assert.That((rig.Slots.Width, rig.Slots.Height, rig.Slots.ResidentCount)).IsEqualTo((32, height, rows));
        // The second label, inside its slot's padding, in CSS px at a ratio of 2.
        await Assert.That(labels[1].Rect).IsEqualTo(new AtlasRect(1f / 32, 21f / height, 31f / 32, 39f / height, 15, 9));
        foreach (var e in labels) rig.Slots.Unassign(e);
        rig.Slots.Clear();
        await Assert.That((rig.Slots.Width, rig.Slots.Height, rig.Slots.ResidentCount)).IsEqualTo((0, 0, 0));
        await Assert.That(labels[1].Rect.IsEmpty).IsTrue();
        // Without a texture there is no room on it.
        await Assert.That(rig.Place(labels[0])).IsEqualTo((SlotResult.NeedsCompaction, null));
    }

    [Test]
    public async Task A_Label_With_No_Room_Is_Marked_Left_Out_Until_It_Gets_A_Slot()
    {
        var rig = new Rig(units: 2, rows: 1);
        var tooWide = rig.Label(LabelPriority.Poi, 3);
        var held = rig.Label(LabelPriority.Poi, 2);
        var crowded = rig.Label(LabelPriority.Poi, 2);
        await Assert.That(rig.Place(tooWide)).IsEqualTo((SlotResult.LeftOut, null));
        await Assert.That(tooWide.LeftOut).IsTrue();

        rig.Repack();
        await Assert.That((held.LeftOut, crowded.LeftOut, crowded.Resident)).IsEqualTo((false, true, false));

        rig.Leave(held);
        rig.Slots.Repack(rig.Slots.LiveInOrder(rig.Entries, GlyphSlots.RebuildOrder), 1);
        await Assert.That((crowded.LeftOut, crowded.Resident)).IsEqualTo((false, true));
    }
}

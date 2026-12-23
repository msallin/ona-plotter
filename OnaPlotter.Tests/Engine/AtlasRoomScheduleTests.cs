using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="AtlasRoomSchedule"/> alone: when a trial and a
/// compaction may come, by the times only.</summary>
public class AtlasRoomScheduleTests
{
    private const double Interval = AtlasRoomSchedule.MinRoomCompactionIntervalMs;
    private const double Hold = AtlasRoomSchedule.RoomTrialHoldMs;
    private const double Overflow = AtlasRoomSchedule.OverflowRoomCompactionIntervalMs;

    private static readonly LabelTally One = new(0, 0, 1);
    private static readonly LabelTally None = default;

    private static bool Compacts(AtlasRoomSchedule room, double now)
    {
        room.TrialStarts(now);
        if (!room.MayCompact(now, One, None)) return false;
        room.Rebuilt(now);
        return true;
    }

    // Backed off to the longest interval by steady churn; returns the time of
    // the last compaction.
    private static double BackOff(AtlasRoomSchedule room)
    {
        double last = 0;
        for (double now = 0; now < 40_000; now += 100)
            if (Compacts(room, now)) last = now;
        return last;
    }

    [Test]
    public async Task Under_Steady_Churn_The_Interval_Grows_To_The_Overflow_One()
    {
        var room = new AtlasRoomSchedule();
        double last = BackOff(room);

        await Assert.That(Compacts(room, last + Overflow - 1)).IsFalse();
        await Assert.That(room.DueAtMs).IsEqualTo(last + Overflow);
        await Assert.That(Compacts(room, last + Overflow)).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(5)]
    public async Task After_A_Quiet_Spell_The_Interval_Is_Short_Again_Whatever_Trials_Failed_First(int failed)
    {
        // The quiet spell, then `failed` trials that lead to no compaction,
        // then one that does: the next may come after the minimum interval.
        var room = new AtlasRoomSchedule();
        double now = BackOff(room) + 4 * Overflow;
        for (int i = 0; i < failed; i++, now += Hold) room.TrialStarts(now);
        bool first = Compacts(room, now);
        bool early = Compacts(room, now + Interval - 1);
        bool second = Compacts(room, now + Interval);
        // One quiet spell shortens it once.
        bool third = Compacts(room, now + 2 * Interval);

        await Assert.That(first).IsTrue();
        await Assert.That(early).IsFalse();
        await Assert.That(second).IsTrue();
        await Assert.That(third).IsFalse();
    }

    [Test]
    public async Task A_Spell_Just_Short_Of_Quiet_Keeps_The_Long_Interval()
    {
        // Quiet is a second (as long as the hold) past the interval and the hold.
        var room = new AtlasRoomSchedule();
        double now = BackOff(room) + Overflow + 2 * Hold - 1;

        await Assert.That(Compacts(room, now)).IsTrue();
        await Assert.That(Compacts(room, now + Overflow - 1)).IsFalse();
    }

    [Test]
    public async Task A_Change_In_The_Hold_Is_Tried_Once_At_Its_End()
    {
        var room = new AtlasRoomSchedule();
        room.TrialStarts(0);
        room.Changed = true;
        room.WaitForHold();

        await Assert.That(room.Changed).IsFalse();
        await Assert.That(room.DueAtMs).IsEqualTo(Hold);
        await Assert.That(room.IsDue(Hold - 1)).IsFalse();
        await Assert.That(room.IsDue(Hold)).IsTrue();
    }
}

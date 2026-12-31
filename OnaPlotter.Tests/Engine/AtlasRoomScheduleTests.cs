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

    // Quiet is a second (as long as the hold) past the interval and the hold.
    [Test]
    [Arguments(-1, false)]
    [Arguments(0, true)]
    public async Task The_Interval_Is_Short_Again_Only_A_Quiet_Spell_After_A_Compaction(int late, bool quiet)
    {
        var room = new AtlasRoomSchedule();
        double now = BackOff(room) + Overflow + 2 * Hold + late;

        await Assert.That(Compacts(room, now)).IsTrue();
        await Assert.That(Compacts(room, now + Interval)).IsEqualTo(quiet);
    }

    // A trial that leads to no compaction holds the next one, and the spell is
    // quiet only a second past that hold.
    [Test]
    [Arguments(999, false)]
    [Arguments(1000, true)]
    public async Task The_Interval_Is_Short_Again_Only_A_Quiet_Spell_After_A_Trial(int after, bool quiet)
    {
        var room = new AtlasRoomSchedule();
        double last = BackOff(room);
        double trial = last + Overflow + Hold;
        room.TrialStarts(trial);
        double now = trial + Hold + after;

        await Assert.That(Compacts(room, now)).IsTrue();
        await Assert.That(Compacts(room, now + Interval)).IsEqualTo(quiet);
    }

    [Test]
    public async Task A_Compaction_That_Leaves_As_Many_Urgent_Labels_Out_Waits_For_The_Overflow_Interval()
    {
        var room = new AtlasRoomSchedule();
        var urgent = new LabelTally(1, 1, 0);
        await Assert.That(room.MayCompact(0, urgent, urgent)).IsTrue();

        await Assert.That(room.MayCompact(Overflow - 1, urgent, urgent)).IsFalse();
        await Assert.That(room.DueAtMs).IsEqualTo(Overflow);
    }

    [Test]
    public async Task Compactions_That_Still_Leave_Danger_Labels_Out_Are_A_Hold_Apart()
    {
        var room = new AtlasRoomSchedule();
        var waiting = new LabelTally(0, 2, 0);
        var missed = new LabelTally(0, 1, 0);
        await Assert.That(room.MayCompact(0, waiting, missed)).IsTrue();

        await Assert.That(room.MayCompact(Hold - 1, waiting, missed)).IsFalse();
        await Assert.That(room.DueAtMs).IsEqualTo(Hold);
        await Assert.That(room.MayCompact(Hold, waiting, missed)).IsTrue();
    }

    // Only a compaction that takes some Danger label in and leaves others out
    // holds the next such one.
    [Test]
    [Arguments(1, 1, "an urgent label left out, none taken in")]
    [Arguments(1, 0, "every urgent label taken in")]
    public async Task Nothing_Else_Holds_The_Next_Danger_Compaction(int waits, int left, string _)
    {
        var room = new AtlasRoomSchedule();
        await Assert.That(room.MayCompact(0, new LabelTally(0, waits, 1), new LabelTally(0, left, 0))).IsTrue();

        await Assert.That(room.MayCompact(1, new LabelTally(0, 2, 0), new LabelTally(0, 1, 0))).IsTrue();
    }

    [Test]
    public async Task A_Compaction_For_Urgent_Labels_Does_Not_Lengthen_The_Interval()
    {
        var room = new AtlasRoomSchedule();
        await Assert.That(room.MayCompact(0, new LabelTally(0, 1, 0), None)).IsTrue();

        await Assert.That(room.MayCompact(Interval, One, None)).IsTrue();
    }

    [Test]
    public async Task A_Due_Time_Only_Moves_Earlier_Until_The_Next_Trial()
    {
        var room = new AtlasRoomSchedule();
        room.TrialStarts(0);
        await Assert.That(room.IsHeld(Hold)).IsFalse();
        await Assert.That(room.MayCompact(0, One, None)).IsTrue();
        room.WaitForHold();

        await Assert.That(room.MayCompact(1, One, One)).IsFalse();

        await Assert.That(room.DueAtMs).IsEqualTo(Hold);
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

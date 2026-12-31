using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>The countdown of <see cref="RaceTimer"/>.</summary>
public class RaceTimerTests
{
    private readonly SleepingTimeProvider _clock = new();
    private readonly List<string> _shown = [];

    /// <summary>A timer whose label is read at every tick, as the page
    /// does.</summary>
    private RaceTimer New()
    {
        RaceTimer timer = null!;
        return timer = new(_clock, () => _shown.Add(timer.Label));
    }

    [Test]
    public async Task Counts_Down_From_Five_Minutes_Second_By_Second()
    {
        await using var timer = New();
        await Assert.That(timer.Active).IsFalse();

        timer.Toggle();
        await Assert.That(timer.Active).IsTrue();
        _clock.Advance(TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(_shown).IsEquivalentTo(["5:00", "4:59", "4:58"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(1.003, "4:59")]   // a browser timer fires a little late
    [Arguments(55, "4:05")]
    [Arguments(240, "1:00")]
    [Arguments(299, "0:01")]
    [Arguments(299.6, "0:01")]
    [Arguments(300, "GO!")]
    [Arguments(400, "GO!")]
    public async Task Shows_The_Time_Left_And_Then_Go(double seconds, string label)
    {
        await using var timer = New();
        timer.Toggle();
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        await Assert.That(timer.Label).IsEqualTo(label);
        await Assert.That(timer.Active).IsTrue();
    }

    [Test]
    public async Task A_Clock_Set_Back_Does_Not_Move_The_Gun()
    {
        await using var timer = New();
        timer.Toggle();
        _clock.Advance(TimeSpan.FromSeconds(10));
        _clock.Sleeps(TimeSpan.FromMinutes(-1));
        await Assert.That(timer.Label).IsEqualTo("4:50");
    }

    [Test]
    public async Task After_A_Sleep_It_Ticks_On_The_Seconds_To_The_Gun_Again()
    {
        await using var timer = New();
        timer.Toggle();
        // Half a second that only the wall clock saw.
        _clock.Sleeps(TimeSpan.FromSeconds(0.5));
        _clock.Advance(TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromSeconds(0.5));
        await Assert.That(_shown).IsEquivalentTo(["5:00", "4:59", "4:58"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Tick_A_Hair_Before_A_Whole_Second_Left_Is_Followed_By_One_At_It()
    {
        await using var timer = New();
        timer.Toggle();
        // The first tick finds a tick more than 298 s left.
        _clock.Sleeps(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
        _clock.Advance(TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        await Assert.That(_shown).IsEquivalentTo(["5:00", "4:59", "4:58"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task After_The_Gun_It_Ticks_No_More()
    {
        await using var timer = New();
        timer.Toggle();
        _clock.Advance(RaceTimer.Countdown);
        await Assert.That(_shown[^1]).IsEqualTo("GO!");
        _shown.Clear();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(_shown).IsEmpty();
        await Assert.That(timer.Active).IsTrue();
    }

    [Test]
    public async Task A_Second_Press_Ends_It_And_A_Third_Starts_Anew()
    {
        await using var timer = New();
        timer.Toggle();
        _clock.Advance(TimeSpan.FromSeconds(90));
        _shown.Clear();
        timer.Toggle();
        _clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(timer.Active).IsFalse();
        await Assert.That(_shown).IsEquivalentTo([""]);

        timer.Toggle();
        await Assert.That(timer.Label).IsEqualTo("5:00");
    }

    [Test]
    public async Task Once_Disposed_It_Ticks_No_More()
    {
        var timer = New();
        timer.Toggle();
        await timer.DisposeAsync();
        _shown.Clear();
        _clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(_shown).IsEmpty();
    }
}

using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>The countdown of <see cref="RaceTimer"/>.</summary>
public class RaceTimerTests
{
    private readonly FakeTimeProvider _clock = new();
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
    [Arguments(55, "4:05")]
    [Arguments(240, "1:00")]
    [Arguments(299, "0:01")]
    [Arguments(300, "GO!")]
    [Arguments(400, "GO!")]
    public async Task Shows_The_Time_Left_And_Then_Go(int seconds, string label)
    {
        await using var timer = New();
        timer.Toggle();
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        await Assert.That(timer.Label).IsEqualTo(label);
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

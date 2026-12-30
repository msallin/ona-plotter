using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary><see cref="ForecastTime"/>: whole hours from now, and never one
/// that has passed.</summary>
public class ForecastTimeTests
{
    private static readonly DateTimeOffset TenToTwelve = new(2026, 12, 26, 11, 50, 0, TimeSpan.Zero);
    private static DateTime At(int hour, int minute = 0) => new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc).AddHours(hour).AddMinutes(minute);

    private static (ForecastTime When, FakeTimeProvider Clock, Func<int> Changes) Create()
    {
        var clock = new FakeTimeProvider(TenToTwelve);
        var when = new ForecastTime(clock);
        int changes = 0;
        when.Changed += () => changes++;
        return (when, clock, () => changes);
    }

    [Test]
    [Arguments(1, 12, 1)]
    [Arguments(3, 14, 3)]
    [Arguments(48, 59, 48)]
    [Arguments(60, 59, 48)]
    public async Task A_Step_Is_A_Whole_Hour(int step, int hour, int shown)
    {
        var (when, _, changes) = Create();
        when.Choose(step);
        await Assert.That((when.ChosenUtc, when.TargetUtc, when.Step)).IsEqualTo((At(hour), At(hour), shown));
        when.Choose(step);
        await Assert.That(changes()).IsEqualTo(1);
    }

    [Test]
    public async Task Now_Is_The_Clock()
    {
        var (when, clock, changes) = Create();
        await Assert.That((when.ChosenUtc, when.TargetUtc, when.Step)).IsEqualTo((null, At(11, 50), 0));
        when.Choose(-1);
        await Assert.That(changes()).IsEqualTo(0);

        when.Choose(2);
        when.Choose(0);
        clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That((when.ChosenUtc, when.TargetUtc, changes())).IsEqualTo((null, At(11, 55), 2));
    }

    [Test]
    public async Task A_Chosen_Hour_Comes_Nearer_And_Is_Now_When_It_Begins()
    {
        var (when, clock, changes) = Create();
        when.Run(true);
        when.Choose(2);

        clock.Advance(TimeSpan.FromMinutes(10));
        await Assert.That((when.TargetUtc, when.Step)).IsEqualTo((At(13), 1));

        clock.Advance(TimeSpan.FromMinutes(59));
        int before = changes();
        await Assert.That(when.ChosenUtc).IsEqualTo(At(13));
        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(changes()).IsEqualTo(before + 1);
        await Assert.That((when.ChosenUtc, when.TargetUtc, when.Step)).IsEqualTo((null, At(13), 0));
    }

    [Test]
    public async Task A_Time_Is_Chosen_And_Brought_Up_To_The_Clock_Before_Anybody_Listens()
    {
        using var when = new ForecastTime(new FakeTimeProvider(TenToTwelve));

        when.Choose(1);
        when.Refresh();

        await Assert.That(when.ChosenUtc).IsEqualTo(At(12));
    }

    [Test]
    public async Task The_Clock_Moves_It_While_It_Runs_Only()
    {
        var (when, clock, changes) = Create();
        clock.Advance(ForecastTime.Tick);
        await Assert.That(changes()).IsEqualTo(0);

        when.Run(true);
        clock.Advance(ForecastTime.Tick);
        clock.Advance(ForecastTime.Tick);
        await Assert.That(changes()).IsEqualTo(2);

        when.Run(false);
        clock.Advance(ForecastTime.Tick);
        when.Run(true);
        when.Dispose();
        clock.Advance(ForecastTime.Tick);
        await Assert.That(changes()).IsEqualTo(2);
    }

    [Test]
    public async Task The_Ticks_Are_On_The_Clock_So_The_Steps_Count_From_The_New_Hour_At_Once()
    {
        var (when, clock, changes) = Create();
        clock.Advance(TimeSpan.FromMinutes(5));
        when.Run(true);
        when.Choose(3);

        clock.Advance(TimeSpan.FromMinutes(5));

        await Assert.That((when.ChosenUtc, when.Step, changes())).IsEqualTo((At(14), 2, 2));
    }
}

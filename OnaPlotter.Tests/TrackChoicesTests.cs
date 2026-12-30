using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>What the stored choices of the server's track stand for.</summary>
public sealed class TrackChoicesTests
{
    private static readonly TimeSpan Fallback = TimeSpan.FromTicks(1);

    [Test]
    public async Task A_Window_Not_On_Offer_Stands_For_Its_Time_Too() =>
        await Assert.That(TrackChoices.SpanOf("365d", Fallback)).IsEqualTo(TimeSpan.FromDays(365));

    [Test]
    public async Task Each_Window_On_Offer_Stands_For_Its_Time() =>
        await Assert.That(TrackChoices.Durations.Select(d => TrackChoices.SpanOf(d.Value, Fallback).TotalHours))
            .IsEquivalentTo([1.0, 6, 24, 72, 168, 36500 * 24]);

    [Test]
    public async Task Each_Resolution_On_Offer_Stands_For_Its_Time() =>
        await Assert.That(TrackChoices.Resolutions.Select(r => TrackChoices.SpanOf(r.Value, Fallback).TotalSeconds))
            .IsEquivalentTo([1.0, 30, 60, 300, 900, 1800, 3600, 14400]);

    [Test]
    [Arguments("")]
    [Arguments("d")]
    [Arguments("0h")]
    [Arguments("-1d")]
    [Arguments("7w")]
    [Arguments("7a")]
    [Arguments("7k")]
    [Arguments("1e3s")]
    [Arguments("99999999d")]
    public async Task Anything_Else_Gives_The_Default(string choice) =>
        await Assert.That(TrackChoices.SpanOf(choice, Fallback)).IsEqualTo(Fallback);
}

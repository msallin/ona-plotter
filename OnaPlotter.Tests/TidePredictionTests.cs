using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="TidePrediction"/>: which lows fall in the look-ahead,
/// when the tides-resource forecast may be used against the delta-path
/// heights (the datum check), and the station-distance flag and labels.
/// </summary>
public class TidePredictionTests
{
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static TideExtreme Low(double hours, double level) => new(Now.AddHours(hours), level, IsLow: true);
    private static TideExtreme High(double hours, double level) => new(Now.AddHours(hours), level, IsLow: false);

    private static TideForecast Forecast(params TideExtreme[] extremes) =>
        new("MLLW", "Eleuthera Island, east coast", extremes);

    // Semidiurnal day with unequal lows, as published around Eleuthera:
    // next low 0.3 m at +3 h, the following one 0.0 m at +15.4 h, then
    // 0.25 m at +27.8 h (outside a 24 h window).
    private static readonly TideForecast UnequalLows = Forecast(
        High(-3.2, 0.9), Low(3.0, 0.3), High(9.2, 1.0), Low(15.4, 0.0), High(21.6, 0.85), Low(27.8, 0.25));

    // --- LowWatersAhead / LowestLowWater -------------------------------

    [Test]
    public async Task MatchingForecast_ReturnsEveryLowInWindow()
    {
        var lows = TidePrediction.LowWatersAhead(0.3, Now.AddHours(3), UnequalLows, Now, 24);

        await Assert.That(lows.Count).IsEqualTo(2);
        await Assert.That(lows[0].TimeUtc).IsEqualTo(Now.AddHours(3));
        await Assert.That(lows[1].TimeUtc).IsEqualTo(Now.AddHours(15.4));
        // The next low is the published one; the forecast adds the rest.
        await Assert.That(lows[0].Level).IsEqualTo(0.3);
        await Assert.That(lows[1].Level).IsEqualTo(0.0);
    }

    [Test]
    public async Task MatchedForecastCopy_NeverSoftensThePublishedLow()
    {
        // The forecast's copy of the next low sits 0.09 m higher and
        // 10 min earlier (within the match tolerances); the published
        // values are what's judged.
        var f = Forecast(Low(2.9, 0.39), Low(15.4, 0.0));
        var lows = TidePrediction.LowWatersAhead(0.3, Now.AddHours(3), f, Now, 24);

        await Assert.That(lows.Count).IsEqualTo(2);
        await Assert.That(lows[0]).IsEqualTo(new LowWater(0.3, Now.AddHours(3)));
    }

    [Test]
    public async Task MatchedForecastCopyAlreadyPast_PublishedLowStillJudged()
    {
        // Published low in 5 min, its forecast copy 10 min earlier (past).
        var f = Forecast(Low(-5.0 / 60, 0.3));
        var lows = TidePrediction.LowWatersAhead(0.3, Now.AddMinutes(5), f, Now, 24);
        await Assert.That(lows.Single()).IsEqualTo(new LowWater(0.3, Now.AddMinutes(5)));
    }

    [Test]
    [Arguments(-1.0, true)]     // plugin hands over to the next low within ~1 min
    [Arguments(-2.0, false)]    // grace ends: the published low counts as passed
    [Arguments(-5.0, false)]    // plugin stalled
    public async Task PublishedLowJustPassed_GraceBeforeForecastIsDropped(double minutes, bool usable)
    {
        var f = Forecast(Low(minutes / 60, 0.3), Low(12.4, 0.0));
        var published = Now.AddMinutes(minutes);
        await Assert.That(TidePrediction.ForecastUsable(0.3, published, f, Now)).IsEqualTo(usable);
        var lows = TidePrediction.LowWatersAhead(0.3, published, f, Now, 24);
        await Assert.That(lows.Count).IsEqualTo(usable ? 1 : 0);
    }

    [Test]
    public async Task Coverage_States()
    {
        await Assert.That(TidePrediction.Coverage(0.3, Now.AddHours(3), null, Now))
            .IsEqualTo(TideCoverage.NextLowNoForecast);
        await Assert.That(TidePrediction.Coverage(0.3, Now.AddHours(3), UnequalLows, Now))
            .IsEqualTo(TideCoverage.LookAhead);
        // Resource present but in another datum (levels a metre apart).
        await Assert.That(TidePrediction.Coverage(1.3, Now.AddHours(3), UnequalLows, Now))
            .IsEqualTo(TideCoverage.NextLowForecastRejected);
        // Resource present, published low long past (plugin stalled).
        await Assert.That(TidePrediction.Coverage(0.3, Now.AddHours(-1), Forecast(Low(-1, 0.3)), Now))
            .IsEqualTo(TideCoverage.NextLowForecastRejected);
    }

    [Test]
    public async Task PublishedLowPassed_ForecastNotUsed()
    {
        // The plugin stopped updating (timeLow an hour past): heightNow is
        // frozen too, so the forecast's lows can't be judged against it.
        var f = Forecast(Low(-1, 0.3), Low(11.4, 0.0));
        var lows = TidePrediction.LowWatersAhead(0.3, Now.AddHours(-1), f, Now, 24);
        await Assert.That(lows).IsEmpty();
    }

    [Test]
    public async Task TwoUnequalLows_LowestIsTheLowerOne()
    {
        var lowest = TidePrediction.LowestLowWater(0.3, Now.AddHours(3), UnequalLows, Now, 24);

        await Assert.That(lowest).IsNotNull();
        await Assert.That(lowest!.Value.Level).IsEqualTo(0.0);
        await Assert.That(lowest.Value.TimeUtc).IsEqualTo(Now.AddHours(15.4));
    }

    [Test]
    public async Task LowBeyondHorizon_Ignored()
    {
        // A 12 h window ends before the 0.0 m low at +15.4 h.
        var lowest = TidePrediction.LowestLowWater(0.3, Now.AddHours(3), UnequalLows, Now, 12);
        await Assert.That(lowest!.Value.Level).IsEqualTo(0.3);
    }

    [Test]
    public async Task WindowBoundaries_NowExcluded_EndIncluded()
    {
        var f = Forecast(Low(0, -0.5), Low(1, 0.4), Low(24, 0.1));
        var lows = TidePrediction.LowWatersAhead(0.4, Now.AddHours(1), f, Now, 24);

        await Assert.That(lows.Select(l => l.Level).ToArray()).IsEquivalentTo(new[] { 0.4, 0.1 });
    }

    [Test]
    public async Task APublishedLowAtTheEndOfTheWindow_IsIn() =>
        await Assert.That(TidePrediction.LowWatersAhead(0.3, Now.AddHours(24), null, Now, 24).Count).IsEqualTo(1);

    [Test]
    public async Task AForecastLowBeforeThePublishedOne_ComesFirst()
    {
        var lows = TidePrediction.LowWatersAhead(0.0, Now.AddHours(15.4), UnequalLows, Now, 24);

        await Assert.That(lows.Select(l => l.Level).ToArray()).IsEquivalentTo(new[] { 0.3, 0.0 },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task EqualLows_EarliestWins()
    {
        var f = Forecast(Low(2, 0.2), Low(14, 0.2));
        var lowest = TidePrediction.LowestLowWater(0.2, Now.AddHours(2), f, Now, 24);
        await Assert.That(lowest!.Value.TimeUtc).IsEqualTo(Now.AddHours(2));
    }

    [Test]
    public async Task NoForecast_NextLowFromDeltaPaths()
    {
        var lowest = TidePrediction.LowestLowWater(0.3, Now.AddHours(3), null, Now, 24);

        await Assert.That(lowest).IsEqualTo(new LowWater(0.3, Now.AddHours(3)));
    }

    [Test]
    [Arguments(-1.0)]
    [Arguments(0.0)]
    [Arguments(24.01)]
    public async Task NoForecast_NextLowOutsideWindow_Null(double hours)
    {
        var lows = TidePrediction.LowWatersAhead(0.3, Now.AddHours(hours), null, Now, 24);
        await Assert.That(lows).IsEmpty();
    }

    [Test]
    public async Task ForecastInAnotherDatum_Ignored()
    {
        // signalk-tides-api with a measured provider on the delta paths
        // (e.g. NAP heights) and harmonic predictions above chart datum
        // in the resource: same times, levels a metre apart. Using the
        // resource would invent a metre of extra drop.
        var shifted = Forecast(Low(3, 1.3), Low(15.4, 1.0));
        var lows = TidePrediction.LowWatersAhead(0.3, Now.AddHours(3), shifted, Now, 24);

        await Assert.That(lows.Count).IsEqualTo(1);
        await Assert.That(lows[0]).IsEqualTo(new LowWater(0.3, Now.AddHours(3)));
    }

    [Test]
    public async Task ForecastFromAnotherStation_Ignored()
    {
        // Station changed and the refetch hasn't landed: the held forecast
        // has no low near the published one.
        var other = Forecast(Low(5, 0.3), Low(17.4, 0.0));
        var lowest = TidePrediction.LowestLowWater(0.3, Now.AddHours(3), other, Now, 24);
        await Assert.That(lowest).IsEqualTo(new LowWater(0.3, Now.AddHours(3)));
    }

    [Test]
    [Arguments(15.0, 0.099, true)]  // both tolerances at the limit
    [Arguments(-15.0, -0.099, true)]
    [Arguments(15.5, 0.0, false)]   // too far apart in time
    [Arguments(0.0, 0.11, false)]   // too far apart in level
    [Arguments(0.0, 0.1, true)]     // exactly 0.1 m: 0.4 - 0.3 is 0.10000000000000003
    public async Task ContainsLow_Tolerances(double minutesOff, double levelOff, bool expected)
    {
        var f = Forecast(Low(3, 0.3));
        bool match = TidePrediction.ContainsLow(f, 0.3 + levelOff, Now.AddHours(3).AddMinutes(minutesOff));
        await Assert.That(match).IsEqualTo(expected);
    }

    [Test]
    public async Task ContainsLow_AtTheToleranceAndItsRoundingSlack()
    {
        var f = Forecast(Low(3, TidePrediction.MatchLevelToleranceMeters + 1e-9));
        await Assert.That(TidePrediction.ContainsLow(f, 0, Now.AddHours(3))).IsTrue();
    }

    [Test]
    public async Task ContainsLow_HighWaterDoesNotMatch()
    {
        var f = Forecast(High(3, 0.3));
        await Assert.That(TidePrediction.ContainsLow(f, 0.3, Now.AddHours(3))).IsFalse();
    }

    [Test]
    public async Task MissingDeltaLow_NoLows()
    {
        // The delta low anchors the datum check; without it nothing is
        // trusted, as before.
        await Assert.That(TidePrediction.LowWatersAhead(null, Now.AddHours(3), UnequalLows, Now, 24)).IsEmpty();
        await Assert.That(TidePrediction.LowWatersAhead(0.3, null, UnequalLows, Now, 24)).IsEmpty();
        await Assert.That(TidePrediction.LowWatersAhead(double.NaN, Now.AddHours(3), UnequalLows, Now, 24)).IsEmpty();
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-5.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task InvalidHorizon_FallsBackToDefault(double horizon)
    {
        var lowest = TidePrediction.LowestLowWater(0.3, Now.AddHours(3), UnequalLows, Now, horizon);
        // 24 h default reaches the 0.0 m low at +15.4 h, not the one at +27.8 h.
        await Assert.That(lowest!.Value.TimeUtc).IsEqualTo(Now.AddHours(15.4));
    }

    // --- Station distance ---------------------------------------------

    [Test]
    [Arguments(null, false)]
    [Arguments(0.0, false)]
    [Arguments(30_000.0, false)]
    [Arguments(30_001.0, true)]
    [Arguments(42_000.0, true)]
    [Arguments(double.NaN, false)]
    public async Task IsStationFar(double? metres, bool expected)
    {
        await Assert.That(TidePrediction.IsStationFar(metres)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null, null)]
    [Arguments(-1.0, null)]
    [Arguments(double.NaN, null)]
    [Arguments(0.0, "0.0 km")]
    [Arguments(4_000.0, "4.0 km")]
    [Arguments(4_240.0, "4.2 km")]
    [Arguments(9_940.0, "9.9 km")]
    [Arguments(10_000.0, "10 km")]
    [Arguments(41_600.0, "42 km")]
    public async Task FormatDistance(double? metres, string? expected)
    {
        await Assert.That(TidePrediction.FormatDistance(metres, UnitSystem.NauticalMetric)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Eleuthera Island, east coast", 42_000.0, "Eleuthera Island, east coast · 42 km")]
    [Arguments("Eleuthera Island, east coast", null, "Eleuthera Island, east coast")]
    [Arguments(null, 42_000.0, "42 km")]
    [Arguments("  ", null, null)]
    public async Task StationLabel(string? name, double? metres, string? expected)
    {
        await Assert.That(TidePrediction.StationLabel(name, metres, UnitSystem.NauticalMetric)).IsEqualTo(expected);
    }

    [Test]
    public async Task FormatDistance_InTheHelmsDistances()
    {
        await Assert.That(TidePrediction.FormatDistance(42_000, UnitSystem.ImperialUs)).IsEqualTo("26 mi");
        await Assert.That(TidePrediction.FormatDistance(4_200, UnitSystem.NauticalImperialUs)).IsEqualTo("2.3 nm");
    }
}

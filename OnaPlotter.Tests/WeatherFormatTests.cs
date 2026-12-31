using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the weather display formatting: SI in, the helm's units out,
/// gust colour bands, the pressure tendency and the Beaufort scale.
/// </summary>
public class WeatherFormatTests
{
    private static readonly TimeZoneInfo UtcPlus1 =
        TimeZoneInfo.CreateCustomTimeZone("UTC+1", TimeSpan.FromHours(1), "UTC+1", "UTC+1");
    private static readonly DateTime Now = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    // --- Clock ----------------------------------------------------------

    [Test]
    public async Task Clock_SameLocalDay_IsHoursAndMinutes()
    {
        await Assert.That(WeatherFormat.Clock(Now.AddHours(7), Now, UtcPlus1)).IsEqualTo("18:00");
    }

    [Test]
    public async Task Clock_OtherLocalDay_CarriesTheDate()
    {
        await Assert.That(WeatherFormat.Clock(Now.AddHours(20), Now, UtcPlus1)).IsEqualTo("14.12 07:00");
        // 23:30Z is already the next day at UTC+1.
        await Assert.That(WeatherFormat.Clock(new DateTime(2026, 12, 13, 23, 30, 0, DateTimeKind.Utc), Now, UtcPlus1))
            .IsEqualTo("14.12 00:30");
    }

    // --- Units ----------------------------------------------------------

    [Test]
    [Arguments(7.2, "14")]
    [Arguments(0.0, "0")]
    [Arguments(0.25, "0")]
    [Arguments(25.0, "49")]
    [Arguments(null, "--")]
    [Arguments(double.NaN, "--")]
    public async Task Knots(double? ms, string expected)
    {
        await Assert.That(WeatherFormat.Wind(ms, UnitSystem.NauticalMetric)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(10.3, 7.2, "g20")]     // 20 vs 14 kn
    [Arguments(6.2, 6.2, "")]         // 12 vs 12 kn: no gust
    [Arguments(6.4, 6.2, "")]         // 12 vs 12 kn after rounding
    [Arguments(6.9, 6.2, "g13")]      // 13 vs 12 kn
    [Arguments(5.0, 6.2, "")]         // below the mean (provider noise)
    [Arguments(10.3, null, "g20")]    // no mean to compare against
    [Arguments(10.3, double.NaN, "g20")]
    [Arguments(null, 7.2, "")]
    [Arguments(double.NaN, 7.2, "")]
    [Arguments(double.PositiveInfinity, null, "")]
    public async Task Gust_OnlyAboveTheMean(double? gust, double? wind, string expected)
    {
        await Assert.That(WeatherFormat.Gust(gust, wind, UnitSystem.NauticalMetric)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(17.0, "")]            // 33.0 kn
    [Arguments(17.5, "wx-strong")]   // 34.0 kn
    [Arguments(24.6, "wx-strong")]   // 47.8 kn
    [Arguments(24.7, "wx-gale")]     // 48.0 kn
    [Arguments(null, "")]
    public async Task GustClass_Bands(double? ms, string expected)
    {
        // A light mean, so every gust here is shown.
        await Assert.That(WeatherFormat.GustClass(ms, 5.0, UnitSystem.NauticalMetric)).IsEqualTo(expected);
        await Assert.That(WeatherFormat.GustClass(ms, null, UnitSystem.NauticalMetric)).IsEqualTo(expected);
    }

    [Test]
    public async Task GustClass_BeginsAtTheKnotsOfItsBand()
    {
        await Assert.That(WeatherFormat.GustClass(34 / Unit.MsToKnots, null, UnitSystem.NauticalMetric)).IsEqualTo("wx-strong");
        await Assert.That(WeatherFormat.GustClass(48 / Unit.MsToKnots, null, UnitSystem.NauticalMetric)).IsEqualTo("wx-gale");
    }

    [Test]
    [Arguments(18.0, 18.0)]   // 35 kn mean, 35 kn gust: no gust printed
    [Arguments(25.0, 25.0)]   // gale-band mean and gust
    [Arguments(24.0, 25.0)]   // gust below the mean
    [Arguments(double.NaN, 5.0)]
    public async Task GustClass_Empty_When_The_Gust_Is_Not_Printed(double gust, double wind)
    {
        await Assert.That(WeatherFormat.Gust(gust, wind, UnitSystem.NauticalMetric)).IsEqualTo("");
        await Assert.That(WeatherFormat.GustClass(gust, wind, UnitSystem.NauticalMetric)).IsEqualTo("");
    }

    [Test]
    [Arguments(101320.0, "1013")]
    [Arguments(98760.0, "988")]
    [Arguments(null, "--")]
    public async Task Pressure(double? pa, string expected)
    {
        await Assert.That(UnitSystem.NauticalMetric.Pressure.Text(pa)).IsEqualTo(expected);
    }

    [Test]
    public async Task Waves_PrefersWindSea_FallsBackToSwell()
    {
        var t = TestClock.FixedUtcNow;
        await Assert.That(WeatherFormat.Waves(new WeatherPoint(t, WaveHeightM: 1.24, WavePeriodS: 7.1), UnitSystem.NauticalMetric)).IsEqualTo("1.2 m 7 s");
        await Assert.That(WeatherFormat.Waves(new WeatherPoint(t, WaveHeightM: 1.2), UnitSystem.NauticalMetric)).IsEqualTo("1.2 m");
        await Assert.That(WeatherFormat.Waves(new WeatherPoint(t, SwellHeightM: 0.8, SwellPeriodS: 9.6), UnitSystem.NauticalMetric)).IsEqualTo("0.8 m 10 s");
        await Assert.That(WeatherFormat.Waves(new WeatherPoint(t), UnitSystem.NauticalMetric)).IsEqualTo("");
        // A period without a height says nothing.
        await Assert.That(WeatherFormat.Waves(new WeatherPoint(t, SwellPeriodS: 9), UnitSystem.NauticalMetric)).IsEqualTo("");
    }

    [Test]
    [Arguments(0.0004, "0.4 mm")]
    [Arguments(0.01, "10.0 mm")]
    [Arguments(0.00005, "0.1 mm")] // the least that is not dry
    [Arguments(0.0123, "12.3 mm")]
    [Arguments(0.0, "")]
    [Arguments(0.00004, "")]
    [Arguments(null, "")]
    public async Task Precip(double? metres, string expected)
    {
        await Assert.That(WeatherFormat.Precip(metres)).IsEqualTo(expected);
    }

    [Test]
    public async Task WindSummary()
    {
        var t = TestClock.FixedUtcNow;
        double sw = 230 * Math.PI / 180;
        await Assert.That(WeatherFormat.WindSummary(new WeatherPoint(t, WindSpeedMs: 7.2, WindDirectionRad: sw, GustMs: 10.3), UnitSystem.NauticalMetric))
            .IsEqualTo("14\u00A0kn\u00A0230°T\u00A0g20");
        await Assert.That(WeatherFormat.WindSummary(new WeatherPoint(t, WindSpeedMs: 7.2), UnitSystem.NauticalMetric)).IsEqualTo("14\u00A0kn");
        await Assert.That(WeatherFormat.WindSummary(new WeatherPoint(t), UnitSystem.NauticalMetric)).IsEqualTo("--\u00A0kn");
        // The report: "12 kn 37° g12" - a gust equal to the mean is dropped.
        await Assert.That(WeatherFormat.WindSummary(new WeatherPoint(t, WindSpeedMs: 6.2, WindDirectionRad: 37 * Math.PI / 180, GustMs: 6.2), UnitSystem.NauticalMetric))
            .IsEqualTo("12\u00A0kn\u00A037°T");
        await Assert.That(WeatherFormat.WindSummary(new WeatherPoint(t, WindSpeedMs: 7.2, GustMs: 10.3), UnitSystem.NauticalMetric)).IsEqualTo("14\u00A0kn\u00A0g20");
        await Assert.That(WeatherFormat.WindSummary(new WeatherPoint(t, WindSpeedMs: 7.2, WindDirectionRad: double.NaN), UnitSystem.NauticalMetric)).IsEqualTo("14\u00A0kn");
    }

    [Test]
    [Arguments(101300.0, WeatherTendency.Falling, "↘\u00A01013\u00A0hPa")]
    [Arguments(101300.0, WeatherTendency.Rising, "↗\u00A01013\u00A0hPa")]
    [Arguments(101900.0, WeatherTendency.Steady, "→\u00A01019\u00A0hPa")]
    [Arguments(101300.0, null, "1013\u00A0hPa")]
    [Arguments(null, WeatherTendency.Falling, "")]
    [Arguments(double.NaN, WeatherTendency.Steady, "")]
    public async Task PressureSummary_ArrowLeads_UnitNamed(double? pa, WeatherTendency? tendency, string expected)
    {
        await Assert.That(WeatherFormat.PressureSummary(pa, tendency, UnitSystem.NauticalMetric)).IsEqualTo(expected);
    }

    // --- Tendency -------------------------------------------------------

    private static WeatherPoint P(int hour, double? hpa, WeatherTendency? given = null) =>
        new(Now.AddHours(hour), PressurePa: hpa * 100, PressureTendency: given);

    [Test]
    [Arguments(1011.9, WeatherTendency.Falling)]
    [Arguments(1012.0, WeatherTendency.Steady)]   // exactly -1 hPa: inside the dead band
    [Arguments(1014.0, WeatherTendency.Steady)]
    [Arguments(1014.1, WeatherTendency.Rising)]
    public async Task Tendency_ThreeHourDelta_WithDeadBand(double later, WeatherTendency expected)
    {
        var points = new[] { P(0, 1013), P(1, 1013), P(2, 1013), P(3, later) };
        await Assert.That(WeatherFormat.Tendency(points, Now)).IsEqualTo(expected);
    }

    [Test]
    public async Task Tendency_ProvidersOwnTendencyWins()
    {
        var points = new[] { P(0, 1013, WeatherTendency.Rising), P(3, 1005) };
        await Assert.That(WeatherFormat.Tendency(points, Now)).IsEqualTo(WeatherTendency.Rising);
    }

    [Test]
    public async Task Tendency_StartsAtTheRecordAtOrAfterFrom()
    {
        var points = new[] { P(-3, 1030), P(0, 1013), P(3, 1010) };
        await Assert.That(WeatherFormat.Tendency(points, Now)).IsEqualTo(WeatherTendency.Falling);
    }

    [Test]
    public async Task Tendency_NotEnoughData_IsNull()
    {
        await Assert.That(WeatherFormat.Tendency([P(0, 1013), P(2, 1009)], Now)).IsNull();
        await Assert.That(WeatherFormat.Tendency([P(0, null), P(3, 1009)], Now)).IsNull();
        await Assert.That(WeatherFormat.Tendency([], Now)).IsNull();
    }

    [Test]
    public async Task TendencyGlyph()
    {
        await Assert.That(WeatherFormat.TendencyGlyph(WeatherTendency.Rising)).IsEqualTo("↗");
        await Assert.That(WeatherFormat.TendencyGlyph(WeatherTendency.Falling)).IsEqualTo("↘");
        await Assert.That(WeatherFormat.TendencyGlyph(WeatherTendency.Steady)).IsEqualTo("→");
        await Assert.That(WeatherFormat.TendencyGlyph(null)).IsEqualTo("");
    }

    // --- Beaufort (the TR wind card's scale) ----------------------------

    [Test]
    [Arguments(0.29, null)]
    [Arguments(0.3, "F1 Light air")]
    [Arguments(1.5, "F2 Light breeze")]
    [Arguments(3.3, "F3 Gentle")]
    [Arguments(5.5, "F4 Moderate")]
    [Arguments(7.9, "F5 Fresh")]
    [Arguments(10.7, "F6 Strong")]
    [Arguments(13.8, "F7 Near gale")]
    [Arguments(17.1, "F8 Gale")]
    [Arguments(20.7, "F9 Strong gale")]
    [Arguments(24.4, "F10 Storm")]
    [Arguments(28.4, "F11 Violent storm")]
    [Arguments(32.6, "F12 Hurricane")]
    [Arguments(null, null)]
    [Arguments(double.NaN, null)]
    public async Task Beaufort_Boundaries(double? ms, string? expected)
    {
        await Assert.That(WeatherFormat.Beaufort(ms)).IsEqualTo(expected);
    }

    [Test]
    public async Task InImperialUnits_WindWavesAndPressureAre_AndRainStaysInMillimetres()
    {
        var units = UnitSystem.ImperialUs;
        var p = new WeatherPoint(TestClock.FixedUtcNow, WindSpeedMs: 7.2, GustMs: 10.3, WaveHeightM: 1.24, WavePeriodS: 7);
        await Assert.That(WeatherFormat.WindSummary(p, units)).IsEqualTo("16\u00A0mph\u00A0g23");
        await Assert.That(WeatherFormat.Waves(p, units)).IsEqualTo("4.1 ft 7 s");
        await Assert.That(WeatherFormat.PressureSummary(101_325, WeatherTendency.Falling, units)).IsEqualTo("↘\u00A029.92\u00A0inHg");
        await Assert.That(WeatherFormat.Precip(0.0012)).IsEqualTo("1.2 mm");
        // 34 kn is a gale in any unit.
        await Assert.That(WeatherFormat.GustClass(18, 5, units)).IsEqualTo("wx-strong");
    }
}

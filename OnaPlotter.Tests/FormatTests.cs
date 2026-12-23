using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class FormatTests
{
    [Test]
    public async Task Speed_Null_ReturnsDashes()
    {
        await Assert.That(Format.Speed(null)).IsEqualTo("--");
    }

    [Test]
    public async Task Speed_MsToKnots_OneDecimal()
    {
        // 5 m/s ~= 9.7 knots
        await Assert.That(Format.Speed(5.0)).IsEqualTo("9.7");
    }

    [Test]
    public async Task Degrees_Null_ReturnsDashes()
    {
        await Assert.That(Format.Degrees(null)).IsEqualTo("--");
    }

    [Test]
    public async Task Degrees_ConvertsAndWrapsNegative()
    {
        // -PI/2 rad = -90 deg -> wraps to 270
        await Assert.That(Format.Degrees(-Math.PI / 2)).IsEqualTo("270");
    }

    [Test]
    public async Task Degrees_RoundsToInteger()
    {
        await Assert.That(Format.Degrees(Math.PI)).IsEqualTo("180");
    }

    [Test]
    [Arguments(359.6, "0")]
    [Arguments(359.4, "359")]
    [Arguments(0.4, "0")]
    [Arguments(360.0, "0")]
    [Arguments(450.0, "90")]
    [Arguments(-0.0573, "0")]
    [Arguments(-359.6, "0")]
    [Arguments(-0.6, "359")]
    public async Task Degrees_RoundsBeforeWrapping_NeverShows360(double degrees, string expected)
    {
        // A COG just under north must read 0, not 360, matching the AIS path.
        await Assert.That(Format.Degrees(degrees / GeoMath.RadToDeg)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    public async Task Degrees_NonFinite_ReturnsDashes(double rad)
    {
        await Assert.That(Format.Degrees(rad)).IsEqualTo("--");
    }

    [Test]
    [Arguments(0.0, 0)]
    [Arguments(229.6, 230)]
    [Arguments(359.6, 0)]
    [Arguments(-90.0, 270)]
    [Arguments(450.0, 90)]
    public async Task WholeDegrees_RoundsAndWrapsLikeDegrees(double degrees, int expected)
    {
        await Assert.That(Format.WholeDegrees(degrees / GeoMath.RadToDeg)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task WholeDegrees_MissingOrNonFinite_IsNull(double? rad)
    {
        await Assert.That(Format.WholeDegrees(rad)).IsNull();
    }

    [Test]
    public async Task Nm_Under10_TwoDecimals()
    {
        // 1852m = 1.00 nm
        await Assert.That(Format.Nm(1852.0)).IsEqualTo("1.00");
    }

    [Test]
    public async Task Nm_Over10_OneDecimal()
    {
        // 20 nm = 37040 m
        await Assert.That(Format.Nm(37040.0)).IsEqualTo("20.0");
    }

    [Test]
    [Arguments(0.0, "0", "m")]
    [Arguments(500.0, "500", "m")]
    [Arguments(999.4, "999", "m")]
    [Arguments(999.6, "0.54", "nm")]
    [Arguments(999.99, "0.54", "nm")]
    [Arguments(1000.0, "0.54", "nm")]
    [Arguments(1852.0, "1.00", "nm")]
    [Arguments(18520.0, "10.00", "nm")]
    public async Task Distance_MetersUnder1000_NmFrom1000(double m, string magnitude, string unit)
    {
        await Assert.That(Format.Distance(m)).IsEqualTo(new DistanceText(magnitude, unit));
        await Assert.That(Format.Distance(m).ToString()).IsEqualTo(magnitude + " " + unit);
    }

    [Test]
    [Arguments(null)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task Distance_Missing_DashesNoUnit(double? m)
    {
        await Assert.That(Format.Distance(m)).IsEqualTo(DistanceText.Missing);
        await Assert.That(Format.Distance(m).ToString()).IsEqualTo("--");
    }

    [Test]
    public async Task Depth_OneDecimal()
    {
        await Assert.That(Format.Depth(12.345)).IsEqualTo("12.3");
    }

    [Test]
    public async Task TimeToGo_UnderHour_MinutesSeconds()
    {
        // 5m30s = 330s
        await Assert.That(Format.TimeToGo(330)).IsEqualTo("5m30s");
    }

    [Test]
    public async Task TimeToGo_OverHour_HoursMinutes()
    {
        // 1h 30m 45s = 5445s
        await Assert.That(Format.TimeToGo(5445)).IsEqualTo("1h30m");
    }

    [Test]
    [Arguments(296.0, "296", "m", "STBD", "296 m STBD")]
    [Arguments(100.0, "100", "m", "STBD", "100 m STBD")]
    [Arguments(-50.0, "50", "m", "PORT", "50 m PORT")]
    [Arguments(1852.0, "1.00", "nm", "STBD", "1.00 nm STBD")]
    [Arguments(-3704.0, "2.00", "nm", "PORT", "2.00 nm PORT")]
    [Arguments(0.0, "0", "m", "", "0 m")]
    [Arguments(0.3, "0", "m", "", "0 m")]
    [Arguments(-0.3, "0", "m", "", "0 m")]
    public async Task Xte_MagnitudeUnitSide(double m, string magnitude, string unit, string side, string text)
    {
        // The report read "296m S": no space, undimmed unit, and an "S"
        // that reads as South. Sides are spelled like the HUD's angles.
        var xte = Format.Xte(m);
        await Assert.That(xte).IsEqualTo(new XteText(magnitude, unit, side));
        await Assert.That(xte.ToString()).IsEqualTo(text);
    }

    [Test]
    [Arguments(null)]
    [Arguments(double.NaN)]
    [Arguments(double.NegativeInfinity)]
    public async Task Xte_Missing_Dashes(double? m)
    {
        await Assert.That(Format.Xte(m)).IsEqualTo(XteText.Missing);
        await Assert.That(Format.Xte(m).ToString()).IsEqualTo("--");
    }

    [Test]
    [Arguments(0.0, "xte-ok")]
    [Arguments(49.9, "xte-ok")]
    [Arguments(-49.9, "xte-ok")]
    [Arguments(50.0, "xte-warn")]
    [Arguments(-100.0, "xte-warn")]
    [Arguments(199.9, "xte-warn")]
    [Arguments(200.0, "xte-danger")]
    [Arguments(-500.0, "xte-danger")]
    public async Task XteClass_Bands(double m, string expected)
    {
        await Assert.That(Format.XteClass(m)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments(double.NaN)]
    public async Task XteClass_Missing_Empty(double? m)
    {
        await Assert.That(Format.XteClass(m)).IsEqualTo("");
    }

    [Test]
    public async Task DepthClass_Under3_Danger()
    {
        await Assert.That(Format.DepthClass(2.5)).IsEqualTo("depth-danger");
    }

    [Test]
    public async Task DepthClass_3to8_Warn()
    {
        await Assert.That(Format.DepthClass(5)).IsEqualTo("depth-warn");
    }

    [Test]
    public async Task DepthClass_Over8_Ok()
    {
        await Assert.That(Format.DepthClass(20)).IsEqualTo("depth-ok");
    }

    [Test]
    [Arguments(null, false)]
    [Arguments(-0.5, true)]
    [Arguments(0.0, true)]
    [Arguments(2.99, true)]
    [Arguments(7.99, true)]
    [Arguments(8.0, false)]
    [Arguments(120.0, false)]
    public async Task IsShallow_MatchesTheAmberAndRedTints(double? depth, bool expected)
    {
        await Assert.That(Format.IsShallow(depth)).IsEqualTo(expected);
        await Assert.That(Format.IsShallow(depth))
            .IsEqualTo(Format.DepthClass(depth) is "depth-warn" or "depth-danger");
    }

    // - LatLonDms ------------------------------------------------

    [Test]
    public async Task LatLonDms_PositiveLat_PositiveLon_NE()
    {
        await Assert.That(Format.LatLonDms(47.5, 8.5))
            .IsEqualTo("47.50000°N 8.50000°E");
    }

    [Test]
    public async Task LatLonDms_NegativeLat_NegativeLon_SW()
    {
        await Assert.That(Format.LatLonDms(-25.535966, -76.761572))
            .IsEqualTo("25.53597°S 76.76157°W");
    }

    [Test]
    public async Task LatLonDms_FivePrecisionDigits_AlwaysFiveDecimals()
    {
        // Pin five-decimal width so the popup column doesn't jitter
        // when a vessel's last digit changes.
        await Assert.That(Format.LatLonDms(0.0, 0.0))
            .IsEqualTo("0.00000°N 0.00000°E");
    }

    // - CoordDecimal ---------------------------------------------

    [Test]
    public async Task CoordDecimal_NorthEast()
    {
        // Munich, as shown in the route / polygon edit panels.
        await Assert.That(Format.CoordDecimal([48.21444, 11.57532]))
            .IsEqualTo("48.2144° N, 11.5753° E");
    }

    [Test]
    public async Task CoordDecimal_SouthWest_DropsSign()
    {
        await Assert.That(Format.CoordDecimal([-33.85, -151.2]))
            .IsEqualTo("33.8500° S, 151.2000° W");
    }

    [Test]
    public async Task CoordDecimal_ZeroIsNorthEast()
    {
        await Assert.That(Format.CoordDecimal([0, 0]))
            .IsEqualTo("0.0000° N, 0.0000° E");
    }

    [Test]
    public async Task CoordDecimal_ExtraElementsIgnored()
    {
        // GeoJSON-ish triples (lat, lon, altitude) still render.
        await Assert.That(Format.CoordDecimal([10, 20, 99]))
            .IsEqualTo("10.0000° N, 20.0000° E");
    }

    [Test]
    public async Task CoordDecimal_MissingOrShort_ReturnsEmpty()
    {
        await Assert.That(Format.CoordDecimal(null)).IsEqualTo("");
        await Assert.That(Format.CoordDecimal([])).IsEqualTo("");
        await Assert.That(Format.CoordDecimal([47.0])).IsEqualTo("");
    }

    // - RadarRange -----------------------------------------------

    [Test]
    [Arguments(int.MinValue, "-2147483648 m")]
    [Arguments(-1, "-1 m")]
    [Arguments(0, "0 m")]
    [Arguments(1, "1 m")]
    [Arguments(999, "999 m")]
    [Arguments(1000, "0.5 nm")]
    [Arguments(1852, "1.0 nm")]
    [Arguments(74080, "40.0 nm")]
    [Arguments(int.MaxValue, "1159548.4 nm")]
    public async Task RadarRange_MetresBelowOneKmElseNm(int metres, string expected)
    {
        await Assert.That(Format.RadarRange(metres)).IsEqualTo(expected);
    }

    // - DateTimeLocalInput ---------------------------------------

    [Test]
    public async Task DateTimeLocalInput_UsesInputFormatToTheMinute()
    {
        var t = new DateTime(2024, 6, 5, 7, 8, 59, DateTimeKind.Unspecified);
        await Assert.That(Format.DateTimeLocalInput(t)).IsEqualTo("2024-06-05T07:08");
    }

    [Test]
    public async Task DateTimeLocalInput_Boundaries()
    {
        await Assert.That(Format.DateTimeLocalInput(DateTime.MinValue)).IsEqualTo("0001-01-01T00:00");
        await Assert.That(Format.DateTimeLocalInput(DateTime.MaxValue)).IsEqualTo("9999-12-31T23:59");
    }

    // ETA is wall-clock local time: a helm reading "ETA 23:00" at 22:00
    // expects the same evening; past midnight the date prefix appears.
    private static readonly DateTimeOffset EvenOfJune1 =
        new(2026, 6, 1, 22, 0, 0, TimeSpan.FromHours(2));

    [Test]
    public async Task Eta_Null_ReturnsDashes()
    {
        await Assert.That(Format.Eta(null, EvenOfJune1)).IsEqualTo("--");
    }

    [Test]
    [Arguments(0, "22:00")]
    [Arguments(3600, "23:00")]
    [Arguments(7199, "23:59")]
    [Arguments(7200, "02.06 00:00")]
    [Arguments(10800, "02.06 01:00")]
    public async Task Eta_FormatsAgainstSuppliedLocalNow(double ttgSeconds, string expected)
    {
        await Assert.That(Format.Eta(ttgSeconds, EvenOfJune1)).IsEqualTo(expected);
    }

    // - RadarRange with the radar's own descriptions -----------------

    private static IReadOnlyDictionary<string, OnaPlotter.Models.RadarCapabilities?> RangeCaps(
        string radarId, int meters, string? description)
    {
        var caps = new OnaPlotter.Models.RadarCapabilities();
        caps.Controls["range"] = new OnaPlotter.Models.ControlDefinition
        {
            Descriptions = new Dictionary<string, string> { [meters.ToString()] = description! },
        };
        return new Dictionary<string, OnaPlotter.Models.RadarCapabilities?> { [radarId] = caps };
    }

    [Test]
    public async Task RadarRange_PrefersTheRadarsDescription()
    {
        var radar = new OnaPlotter.Models.RadarInfo { Id = "r1" };

        await Assert.That(Format.RadarRange(radar, 463, RangeCaps("r1", 463, "1/4 nm"))).IsEqualTo("1/4 nm");
    }

    [Test]
    public async Task RadarRange_FallsBackWhenNoDescriptionForThatValue()
    {
        var radar = new OnaPlotter.Models.RadarInfo { Id = "r1" };

        await Assert.That(Format.RadarRange(radar, 1852, RangeCaps("r1", 463, "1/4 nm"))).IsEqualTo("1.0 nm");
        await Assert.That(Format.RadarRange(radar, 463, RangeCaps("r1", 463, "  "))).IsEqualTo("463 m");
        await Assert.That(Format.RadarRange(radar, 250, RangeCaps("other", 250, "x"))).IsEqualTo("250 m");
        await Assert.That(Format.RadarRange(radar, 250,
            new Dictionary<string, OnaPlotter.Models.RadarCapabilities?> { ["r1"] = null })).IsEqualTo("250 m");
    }

    // - Interval ------------------------------------------------------

    [Test]
    [Arguments(-5, "now")]
    [Arguments(0, "now")]
    [Arguments(59 * 60, "59m")]
    [Arguments(60 * 60, "1h")]
    [Arguments(3 * 3600 + 5 * 60, "3h05")]
    [Arguments(3 * 3600 + 59, "3h")]
    public async Task Interval_FormatsTimeUntil(int seconds, string expected)
    {
        var now = TestClock.FixedUtcNow;

        await Assert.That(Format.Interval(now.AddSeconds(seconds), now)).IsEqualTo(expected);
    }

    [Test]
    public async Task Interval_PrefixAppliesToEveryValueButNow()
    {
        var now = TestClock.FixedUtcNow;

        await Assert.That(Format.Interval(now.AddMinutes(42), now, "in ")).IsEqualTo("in 42m");
        await Assert.That(Format.Interval(now.AddMinutes(125), now, "in ")).IsEqualTo("in 2h05");
        await Assert.That(Format.Interval(now.AddMinutes(120), now, "in ")).IsEqualTo("in 2h");
        await Assert.That(Format.Interval(now, now, "in ")).IsEqualTo("now");
    }
}

using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class FormatTests
{
    [Test]
    [Arguments(359.6, "0")]
    [Arguments(359.4, "359")]
    [Arguments(0.4, "0")]
    [Arguments(360.0, "0")]
    [Arguments(450.0, "90")]
    [Arguments(-0.0573, "0")]
    [Arguments(-359.6, "0")]
    [Arguments(-0.6, "359")]
    [Arguments(-90.0, "270")]
    [Arguments(180.0, "180")]
    public async Task Degrees_RoundsBeforeWrapping_NeverShows360(double degrees, string expected)
    {
        // A COG just under north must read 0, not 360, matching the AIS path.
        await Assert.That(Format.Degrees(degrees / GeoMath.RadToDeg)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    [Arguments(null)]
    public async Task Degrees_MissingOrNonFinite_ReturnsDashes(double? rad)
    {
        await Assert.That(Format.Degrees(rad)).IsEqualTo("--");
    }

    [Test]
    [Arguments(0.0, "000")]
    [Arguments(5.0, "005")]
    [Arguments(63.0, "063")]
    [Arguments(359.4, "359")]
    [Arguments(359.6, "000")]
    [Arguments(360.0, "000")]
    [Arguments(-90.0, "270")]
    public async Task Bearing_HasThreeDigits_NorthIs000(double degrees, string expected)
    {
        await Assert.That(Format.Bearing(degrees / GeoMath.RadToDeg)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(null)]
    public async Task Bearing_MissingOrNonFinite_ReturnsDashes(double? rad)
    {
        await Assert.That(Format.Bearing(rad)).IsEqualTo("--");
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
    [Arguments(null, "--")]
    [Arguments(330.0, "5m30s")]
    [Arguments(5445.0, "1h30m")]
    [Arguments(3600.0, "1h00m")]
    public async Task TimeToGo_IsInMinutes_ThenInHours(double? seconds, string expected) =>
        await Assert.That(Format.TimeToGo(seconds)).IsEqualTo(expected);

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
    [Arguments(null, "")]
    [Arguments(2.5, "depth-danger")]
    [Arguments(5.0, "depth-warn")]
    [Arguments(20.0, "depth-ok")]
    public async Task DepthClass_Bands(double? depth, string expected) =>
        await Assert.That(Format.DepthClass(depth)).IsEqualTo(expected);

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

    // - RadarRange -----------------------------------------------

    private static readonly Dictionary<string, OnaPlotter.Models.RadarCapabilities?> NoCaps = [];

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
        await Assert.That(Format.RadarRange(new OnaPlotter.Models.RadarInfo { Id = "r1" }, metres, NoCaps, UnitSystem.NauticalMetric)).IsEqualTo(expected);
    }

    // - DateTimeLocalInput ---------------------------------------

    [Test]
    [Arguments("2024-06-05T07:08:59", "2024-06-05T07:08")]
    [Arguments("0001-01-01T00:00:00", "0001-01-01T00:00")]
    [Arguments("9999-12-31T23:59:59.9999999", "9999-12-31T23:59")]
    public async Task DateTimeLocalInput_UsesInputFormatToTheMinute(string time, string expected) =>
        await Assert.That(Format.DateTimeLocalInput(DateTime.Parse(time, System.Globalization.CultureInfo.InvariantCulture)))
            .IsEqualTo(expected);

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

        await Assert.That(Format.RadarRange(radar, 463, RangeCaps("r1", 463, "1/4 nm"), UnitSystem.NauticalMetric)).IsEqualTo("1/4 nm");
    }

    [Test]
    public async Task RadarRange_FallsBackWhenNoDescriptionForThatValue()
    {
        var radar = new OnaPlotter.Models.RadarInfo { Id = "r1" };

        await Assert.That(Format.RadarRange(radar, 1852, RangeCaps("r1", 463, "1/4 nm"), UnitSystem.NauticalMetric)).IsEqualTo("1.0 nm");
        await Assert.That(Format.RadarRange(radar, 463, RangeCaps("r1", 463, "  "), UnitSystem.NauticalMetric)).IsEqualTo("463 m");
        await Assert.That(Format.RadarRange(radar, 250, RangeCaps("other", 250, "x"), UnitSystem.NauticalMetric)).IsEqualTo("250 m");
        await Assert.That(Format.RadarRange(radar, 250,
            new Dictionary<string, OnaPlotter.Models.RadarCapabilities?> { ["r1"] = null }, UnitSystem.NauticalMetric)).IsEqualTo("250 m");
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

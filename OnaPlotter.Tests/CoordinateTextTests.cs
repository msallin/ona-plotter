using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>How positions are written, everywhere.</summary>
public class CoordinateTextTests
{
    private const CoordinateFormat Dd = CoordinateFormat.Dd, Ddm = CoordinateFormat.Ddm, Dms = CoordinateFormat.Dms;

    [Test]
    [Arguments(47.6375, -3.5, Dd, "47.63750°N 003.50000°W")]
    [Arguments(47.6375, -3.5, Ddm, "47°38.250'N 003°30.000'W")]
    [Arguments(47.6375, -3.5, Dms, "47°38'15.0\"N 003°30'00.0\"W")]
    [Arguments(-25.535966, 176.761572, Dd, "25.53597°S 176.76157°E")]
    [Arguments(47.390933, 8.54, Ddm, "47°23.456'N 008°32.400'E")]
    [Arguments(0.0, 0.0, Ddm, "00°00.000'N 000°00.000'E")]
    [Arguments(90.0, 180.0, Ddm, "90°00.000'N 180°00.000'E")]
    [Arguments(-90.0, -180.0, Dms, "90°00'00.0\"S 180°00'00.0\"W")]
    // Past 180° across the antimeridian.
    [Arguments(1.0, 180.5, Ddm, "01°00.000'N 179°30.000'W")]
    [Arguments(1.0, -181.0, Ddm, "01°00.000'N 179°00.000'E")]
    public async Task A_Position_Is_Written_In_The_Helms_Format(double lat, double lon, CoordinateFormat format, string expected)
    {
        await Assert.That(CoordinateText.Position(lat, lon, format)).IsEqualTo(expected);
        await Assert.That(CoordinateText.Lat(lat, format) + " " + CoordinateText.Lon(lon, format)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(47.999995, Ddm, "48°00.000'N")] // not 47°60.000'
    [Arguments(47.99999, Dms, "48°00'00.0\"N")] // not 47°59'60.0"
    [Arguments(47.51666, Dms, "47°31'00.0\"N")]
    [Arguments(-0.0000001, Ddm, "00°00.000'N")] // rounds to the equator, which has no south
    public async Task Rounding_Carries_To_The_Next_Minute_And_Degree(double lat, CoordinateFormat format, string expected) =>
        await Assert.That(CoordinateText.Lat(lat, format)).IsEqualTo(expected);

    [Test]
    [Arguments(null, 8.0)]
    [Arguments(47.0, null)]
    [Arguments(double.NaN, 8.0)]
    [Arguments(91.0, 8.0)]
    [Arguments(47.0, double.PositiveInfinity)]
    public async Task What_Is_No_Position_Is_A_Dash(double? lat, double? lon) =>
        await Assert.That(CoordinateText.Position(lat, lon, Ddm)).IsEqualTo("--");

    // A readout repaints on a change of the units, so they change exactly when
    // the text does.
    [Test]
    [Arguments(47.6375, 1e-7)]
    [Arguments(47.6375, 3e-5)]
    [Arguments(90, 1)]
    [Arguments(180 - 1e-7, 2e-7)] // 180°00.000'E, then W
    [Arguments(180, 1e-3)]
    [Arguments(-180, 1e-7)]
    [Arguments(0, -1e-7)]
    public async Task The_Shown_Units_Change_Exactly_When_The_Text_Does(double from, double step)
    {
        foreach (var format in CoordinateFormats.All)
        {
            await Assert.That(CoordinateText.ShownLat(from, format) == CoordinateText.ShownLat(from + step, format))
                .IsEqualTo(CoordinateText.Lat(from, format) == CoordinateText.Lat(from + step, format));
            await Assert.That(CoordinateText.ShownLon(from, format) == CoordinateText.ShownLon(from + step, format))
                .IsEqualTo(CoordinateText.Lon(from, format) == CoordinateText.Lon(from + step, format));
        }
    }

    [Test]
    public async Task The_Formats_Are_Stored_And_Come_Round()
    {
        foreach (var format in CoordinateFormats.All)
        {
            await Assert.That(CoordinateFormats.Parse(CoordinateFormats.ToSetting(format))).IsEqualTo(format);
            await Assert.That(format.Next().Next().Next()).IsEqualTo(format);
        }
        await Assert.That(CoordinateFormats.All.Select(f => f.Label())).IsEquivalentTo(["DD", "DDM", "DMS"]);
        await Assert.That(CoordinateFormats.Parse("utm")).IsEqualTo(Ddm);
        await Assert.That(CoordinateFormats.Parse(null)).IsEqualTo(Ddm);
    }
}

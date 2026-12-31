using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>What the helm can type or paste as a position, and what is refused
/// rather than guessed.</summary>
public class CoordinateParserTests
{
    private const CoordinateAxis Lat = CoordinateAxis.Latitude, Lon = CoordinateAxis.Longitude;

    private static async Task ReadsAs(string text, CoordinateAxis axis, double expected)
    {
        await Assert.That(CoordinateParser.TryParse(text, axis, out double degrees, out var error)).IsTrue()
            .Because($"{text}: {error}");
        await Assert.That(degrees).IsEqualTo(expected).Within(1e-12);
        await Assert.That(error).IsEqualTo(CoordinateError.None);
    }

    [Test]
    // Decimal degrees.
    [Arguments("47.6375", 47.6375)]
    [Arguments(" 47.6375 ", 47.6375)]
    [Arguments("47,6375", 47.6375)]
    [Arguments("47", 47.0)]
    [Arguments("+47.5", 47.5)]
    [Arguments("-47.5", -47.5)]
    [Arguments("−47.5", -47.5)] // the typeset minus
    [Arguments("–47.5", -47.5)] // an en dash for it
    [Arguments("47.6375°", 47.6375)]
    [Arguments("47.6375 N", 47.6375)]
    [Arguments("47.6375n", 47.6375)]
    [Arguments("N47.6375", 47.6375)]
    [Arguments("47.5 S", -47.5)]
    [Arguments("-47.5 S", -47.5)] // the sign agrees with the letter
    [Arguments("S -47.5", -47.5)]
    [Arguments("+47.5 N", 47.5)]
    // Degrees and minutes.
    [Arguments("47 38.25", 47.6375)]
    [Arguments("47 38.25 N", 47.6375)]
    [Arguments("N 47 38.25", 47.6375)]
    [Arguments("N 47° 38.250'", 47.6375)] // Garmin, Raymarine
    [Arguments("47°38.250'N", 47.6375)]
    [Arguments("47º38,25´ N", 47.6375)] // Spanish: ordinal and acute accent
    [Arguments("47° 38,25′ N", 47.6375)] // German
    [Arguments("47-38.25N", 47.6375)] // Admiralty lists, NAVTEX
    [Arguments("47–38.25N", 47.6375)]
    [Arguments("47°38'.25 N", 47.6375)] // pilot books set the mark first
    [Arguments("47°38'·25N", 47.6375)]
    [Arguments("47°38',25 N", 47.6375)]
    [Arguments("47°38·25N", 47.6375)]
    [Arguments("-47 38.25", -47.6375)]
    [Arguments("47 0 S", -47.0)]
    [Arguments("47 59.999 N", 47 + 59.999 / 60)]
    // Degrees, minutes and seconds.
    [Arguments("47 38 15", 47.6375)]
    [Arguments("47:38:15 N", 47.6375)]
    [Arguments("47°38'15\"N", 47.6375)]
    [Arguments("47°38′15″N", 47.6375)]
    [Arguments("47°38’15”N", 47.6375)]
    [Arguments("47°38'15''N", 47.6375)] // two minute marks for the seconds
    [Arguments("47° 38' 15.0\" S", -47.6375)]
    [Arguments("47 38 15 N", 47.6375)] // no-break spaces from a web page
    // The ends of the range.
    [Arguments("90", 90.0)]
    [Arguments("90°00.000'S", -90.0)]
    [Arguments("0 S", 0.0)]
    public Task A_Latitude_Is_Read(string text, double expected) => ReadsAs(text, Lat, expected);

    [Test]
    [Arguments("3,5", 3.5)]
    [Arguments("003°30.000'W", -3.5)]
    [Arguments("W 3 30 0", -3.5)]
    [Arguments("3 30 e", 3.5)]
    [Arguments("180", 180.0)]
    [Arguments("-180", -180.0)]
    [Arguments("179°59'59.9\"E", 179 + 59 / 60.0 + 59.9 / 3600)]
    public Task A_Longitude_Is_Read(string text, double expected) => ReadsAs(text, Lon, expected);

    [Test]
    public async Task Zero_South_Is_Not_Negative_Zero()
    {
        CoordinateParser.TryParse("0 S", Lat, out double degrees, out _);
        await Assert.That(double.IsNegative(degrees)).IsFalse();
    }

    [Test]
    [Arguments("", Lat, CoordinateError.Empty)]
    [Arguments("  ", Lat, CoordinateError.Empty)]
    [Arguments("abc", Lat, CoordinateError.NotUnderstood)]
    [Arguments("N", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47..5", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47.", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47.38.250 N", Lat, CoordinateError.NotUnderstood)] // which point is the decimal one?
    [Arguments("4.7E1", Lat, CoordinateError.NotUnderstood)] // an exponent, not east
    [Arguments("N 47 S", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47 Nord", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47d38m15s N", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47 - 38", Lat, CoordinateError.NotUnderstood)] // a minus or a dash?
    [Arguments("47 -38.25", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47+38", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47 :38", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47,", Lat, CoordinateError.NotUnderstood)]
    [Arguments("٤٧", Lat, CoordinateError.NotUnderstood)]
    [Arguments("47,63,75", Lat, CoordinateError.Ambiguous)]
    [Arguments("47'38 N", Lat, CoordinateError.WrongMark)]
    [Arguments("47°38\" N", Lat, CoordinateError.WrongMark)]
    [Arguments("47°'38 N", Lat, CoordinateError.WrongMark)]
    [Arguments("' 47", Lat, CoordinateError.WrongMark)]
    [Arguments("47 38 15 2", Lat, CoordinateError.TooManyParts)]
    [Arguments("47 38.5 15", Lat, CoordinateError.FractionNotLast)]
    [Arguments("47.5 38", Lat, CoordinateError.FractionNotLast)]
    [Arguments("4738.250 N", Lat, CoordinateError.RunTogether)] // NMEA 0183
    [Arguments("0030.000 W", Lon, CoordinateError.RunTogether)] // 0°30', not 30°
    [Arguments("47 3825 N", Lat, CoordinateError.RunTogether)]
    [Arguments("47 038 N", Lat, CoordinateError.RunTogether)] // three digits of minutes
    [Arguments("47°38'.5 10\" N", Lat, CoordinateError.FractionNotLast)]
    [Arguments("47.5,3", Lat, CoordinateError.NotUnderstood)] // two numbers, not one
    [Arguments("47 60 N", Lat, CoordinateError.MinutesOver60)]
    [Arguments("47 38 60 N", Lat, CoordinateError.SecondsOver60)]
    [Arguments("90.00001", Lat, CoordinateError.OutOfRange)]
    [Arguments("90 0 1 S", Lat, CoordinateError.OutOfRange)]
    [Arguments("181", Lon, CoordinateError.OutOfRange)] // not wrapped to 179 W
    [Arguments("330.000 W", Lon, CoordinateError.OutOfRange)]
    [Arguments("-47 N", Lat, CoordinateError.HemisphereConflict)]
    [Arguments("+3 W", Lon, CoordinateError.HemisphereConflict)]
    [Arguments("3 30 W", Lat, CoordinateError.WrongAxis)]
    [Arguments("47 38 N", Lon, CoordinateError.WrongAxis)]
    [Arguments("3 30 E", Lat, CoordinateError.WrongAxis)]
    [Arguments("47 38 S", Lon, CoordinateError.WrongAxis)]
    [Arguments("3°30'O", Lon, CoordinateError.LetterO)] // Ost or Ouest
    [Arguments("o 3 30", Lon, CoordinateError.LetterO)]
    public async Task Anything_Else_Is_Refused_With_Its_Reason(string text, CoordinateAxis axis, CoordinateError expected)
    {
        await Assert.That(CoordinateParser.TryParse(text, axis, out double degrees, out var error)).IsFalse();
        await Assert.That((error, degrees)).IsEqualTo((expected, 0));
    }

    [Test]
    public async Task A_Text_Longer_Than_Any_Position_Is_Refused()
    {
        string longest = "47" + new string(' ', CoordinateParser.MaxLength - 3) + "N";
        await ReadsAs(longest, Lat, 47);
        await Assert.That(CoordinateParser.TryParse(longest[..2] + " " + longest[2..], Lat, out _, out var one)).IsFalse();
        await Assert.That(CoordinateParser.TryParsePair(new string('4', 5000), out _, out _, out var pair)).IsFalse();
        await Assert.That((one, pair)).IsEqualTo((CoordinateError.TooLong, CoordinateError.TooLong));
        // As many pieces as fit.
        await Assert.That(CoordinateParser.TryParse(new string('N', 1) + string.Concat(Enumerable.Repeat(",", 99)), Lat, out _, out var pieces)).IsFalse();
        await Assert.That(pieces).IsEqualTo(CoordinateError.NotUnderstood);
    }

    [Test]
    [Arguments("47.6375, -3.5")] // Google Maps
    [Arguments("47.6375,-3.5")]
    [Arguments("47.6375 -3.5")]
    [Arguments("47.6375\t-3.5")] // two cells of a table
    [Arguments("47,6375 -3,5")]
    [Arguments("47,6375 -3.5")] // one half from each of two sources
    [Arguments("47.6375 -3,5")]
    [Arguments("47,6375, -3,5")]
    [Arguments("47,6375; -3,5")]
    [Arguments("47.6375 / -3.5")]
    [Arguments("47.6375N3.5W")]
    [Arguments("N47.6375W3.5")]
    [Arguments("47.6375° N, 3.5° W")]
    [Arguments("47°38.250'N 003°30.000'W")]
    [Arguments("N 47° 38.250' W 003° 30.000'")]
    [Arguments("47°38'15\"N 3°30'00\"W")] // Google Maps, OpenCPN
    [Arguments("47°38'15\"N, 3°30'00\"W")]
    [Arguments("47° 38,25' N   003° 30,00' W")]
    [Arguments("47°38'·25N 003°30'·00W")]
    [Arguments("47-38.25N 003-30.00W")] // NAVTEX
    [Arguments("N 47 38 15 W 3 30 0")]
    [Arguments("47 38 15 N 3 30 W")]
    [Arguments("47 38.25 -3 30")] // the sign starts the second half
    [Arguments("47° 38.25 -3° 30")]
    [Arguments("3°30'W 47°38'15\"N")] // the letters say which is which
    [Arguments("W 3.5, N 47.6375")]
    [Arguments("47 38.25, -3 30")]
    public async Task A_Pair_Is_Read(string text)
    {
        await Assert.That(CoordinateParser.TryParsePair(text, out double lat, out double lon, out var error)).IsTrue()
            .Because($"{text}: {error}");
        await Assert.That(lat).IsEqualTo(47.6375).Within(1e-12);
        await Assert.That(lon).IsEqualTo(-3.5).Within(1e-12);
    }

    [Test]
    [Arguments("47.5 3 30", 47.5, 3.5)] // only one way to divide it
    [Arguments("47 38.25 3 30.5", 47.6375, 3 + 30.5 / 60)]
    [Arguments("47 38 15 3 30 0", 47.6375, 3.5)]
    [Arguments("47° 38' 3° 30'", 47 + 38 / 60.0, 3.5)]
    [Arguments("47, 38", 47.0, 38.0)]
    [Arguments("47.5 3,5", 47.5, 3.5)]
    [Arguments("52,5163 13,3777", 52.5163, 13.3777)] // 5163 is no degree, so the comma is a decimal one
    [Arguments("52,516 13.377", 52.516, 13.377)] // nor is 516
    [Arguments("52,5; 13,4", 52.5, 13.4)]
    [Arguments("47,3.5°", 47.0, 3.5)]
    [Arguments("47-38.25 3-30", 47.6375, 3.5)]
    [Arguments("47, 3,5", 47.0, 3.5)]
    [Arguments("54 ,10,5", 54.0, 10.5)]
    [Arguments("47,3.5", 47.0, 3.5)]
    [Arguments("-33.85 151.2", -33.85, 151.2)]
    public async Task Without_Letters_The_Latitude_Comes_First(string text, double expectedLat, double expectedLon)
    {
        await Assert.That(CoordinateParser.TryParsePair(text, out double lat, out double lon, out var error)).IsTrue()
            .Because($"{text}: {error}");
        await Assert.That(lat).IsEqualTo(expectedLat).Within(1e-12);
        await Assert.That(lon).IsEqualTo(expectedLon).Within(1e-12);
    }

    [Test]
    // Two readings or more.
    [Arguments("47 38", CoordinateError.Ambiguous)] // 47°38', or 47° and 38°
    [Arguments("47,38", CoordinateError.Ambiguous)] // 47.38, or 47 and 38
    [Arguments("47 38 3", CoordinateError.Ambiguous)]
    [Arguments("47 38 3 30", CoordinateError.Ambiguous)] // 47°38' 3°30', 47° 38°3'30" or 47°38'3" 30°
    [Arguments("47 38 15 3 30", CoordinateError.Ambiguous)]
    [Arguments("47 38,3 30", CoordinateError.Ambiguous)] // 47°38.3' 30°, or 47°38' 3°30'
    [Arguments("47,5 3", CoordinateError.Ambiguous)] // 47.5 3, or 47 5°3'
    [Arguments("47,5 3.5", CoordinateError.Ambiguous)] // 47.5 3.5, or 47 5°3.5'
    [Arguments("52,5 13.4", CoordinateError.Ambiguous)]
    [Arguments("52,5 13,4", CoordinateError.Ambiguous)]
    [Arguments("47 38,3 30.5", CoordinateError.Ambiguous)]
    [Arguments("47°38',3 30", CoordinateError.Ambiguous)] // 47°38.3' 30, or 47°38' 3°30'
    [Arguments("47 38-3.5", CoordinateError.Ambiguous)] // 47 38°3.5', or 47°38' -3.5
    [Arguments("47 3-30", CoordinateError.Ambiguous)]
    [Arguments("47.6375-3.5", CoordinateError.Ambiguous)] // a minus, or a dash between the halves
    [Arguments("47-38-3-30", CoordinateError.Ambiguous)]
    [Arguments("N 47°38'3,5°W", CoordinateError.Ambiguous)] // 47°38' 3.5°, or 47°38'3" 5°
    [Arguments("47°38'3°30'", CoordinateError.Ambiguous)]
    [Arguments("47,6375,3,5", CoordinateError.Ambiguous)] // which commas are decimal?
    [Arguments("47 61 3 30", CoordinateError.Ambiguous)] // a mistyped minute leaves no other reading
    // One reading, with something wrong in it.
    [Arguments("91, 3.5", CoordinateError.OutOfRange)]
    [Arguments("120.5, 35.2", CoordinateError.OutOfRange)] // longitude first is not guessed
    [Arguments("47°61'N 3°30'W", CoordinateError.MinutesOver60)]
    [Arguments("47N, 3.5", CoordinateError.MissingLetter)]
    [Arguments("47 N 3", CoordinateError.MissingLetter)] // 47 N and 3, or 47 and N 3
    [Arguments("47 38 3 30 W", CoordinateError.MissingLetter)]
    [Arguments("47 N 3 N", CoordinateError.WrongAxis)]
    [Arguments("3 E 4 W", CoordinateError.WrongAxis)]
    [Arguments("-47 N, 3 W", CoordinateError.HemisphereConflict)]
    [Arguments("47°38'N 3°30'O", CoordinateError.LetterO)]
    [Arguments("4738.250N 00330.000W", CoordinateError.RunTogether)]
    [Arguments("47 38.5 15, 3 30", CoordinateError.FractionNotLast)]
    [Arguments("47.6375, -3.5, 14", CoordinateError.NoPair)] // a map link's zoom
    // Not a pair.
    [Arguments("", CoordinateError.Empty)]
    [Arguments("47.6375", CoordinateError.NoPair)]
    [Arguments("47 38.25 N", CoordinateError.NoPair)]
    [Arguments("47°38.25", CoordinateError.NoPair)]
    [Arguments("$GPGLL,4738.250,N,00330.000,W", CoordinateError.NotUnderstood)]
    [Arguments("<wpt lat=\"47.6375\" lon=\"-3.5\">", CoordinateError.NotUnderstood)]
    [Arguments("30T 537000 5276000", CoordinateError.NotUnderstood)] // UTM
    [Arguments("+474815-0033000/", CoordinateError.RunTogether)] // ISO 6709
    public async Task Any_Other_Pair_Is_Refused_With_Its_Reason(string text, CoordinateError expected)
    {
        await Assert.That(CoordinateParser.TryParsePair(text, out _, out _, out var error)).IsFalse();
        await Assert.That(error).IsEqualTo(expected);
    }

    [Test]
    public async Task Every_Refusal_Has_A_Reason_For_The_Helm()
    {
        foreach (var error in Enum.GetValues<CoordinateError>())
            foreach (var axis in Enum.GetValues<CoordinateAxis>())
                await Assert.That(CoordinateErrors.Reason(error, axis).Length > 0).IsEqualTo(error != CoordinateError.None);
    }
}

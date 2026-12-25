using OnaPlotter.Components.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The position in the waypoint dialog, from the texts of its two
/// fields to the place that is saved.</summary>
public class PositionEntryTests
{
    private const CoordinateAxis Lat = CoordinateAxis.Latitude, Lon = CoordinateAxis.Longitude;

    // Has more digits than any format shows.
    private static readonly (double Lat, double Lon) s_at = (47.123456789, -3.987654321);

    private static PositionEntry NewEntry() => new(s_at, CoordinateFormat.Ddm);

    [Test]
    public async Task Looking_At_It_In_Every_Format_Does_Not_Move_It()
    {
        var entry = NewEntry();
        await Assert.That((entry.Text(Lat), entry.Text(Lon))).IsEqualTo(("47°07.407'N", "003°59.259'W"));

        foreach (var format in CoordinateFormats.All) entry.SetFormat(format);

        await Assert.That((entry.Text(Lat), entry.Text(Lon))).IsEqualTo(("47°07'24.4\"N", "003°59'15.6\"W"));
        await Assert.That(entry.Value).IsEqualTo(s_at);
    }

    [Test]
    public async Task Changing_One_Half_Leaves_The_Other_Exact_And_Putting_It_Back_Too()
    {
        var entry = NewEntry();
        string shown = entry.Text(Lat);

        entry.Enter(Lat, "48 N");
        await Assert.That(entry.Value).IsEqualTo((48, s_at.Lon));
        entry.Enter(Lat, shown);
        await Assert.That(entry.Value).IsEqualTo(s_at);
    }

    [Test]
    public async Task What_Is_Typed_Stays_Exact_When_The_Format_Changes()
    {
        var entry = NewEntry();
        entry.Enter(Lat, "47.63751234");

        entry.SetFormat(CoordinateFormat.Dms);

        await Assert.That(entry.Text(Lat)).IsEqualTo("47°38'15.0\"N");
        await Assert.That(entry.Value).IsEqualTo((47.63751234, s_at.Lon));
    }

    [Test]
    [Arguments(Lat)]
    [Arguments(Lon)]
    public async Task A_Pair_In_One_Field_Counts_For_Both(CoordinateAxis field)
    {
        var other = field == Lat ? Lon : Lat;
        var entry = NewEntry();

        entry.Enter(field, "48.61234567, -4.5");

        await Assert.That(entry.Value).IsEqualTo((48.61234567, -4.5));
        await Assert.That(entry.Text(field)).IsEqualTo("48.61234567, -4.5");
        await Assert.That(entry.Text(other)).IsEqualTo(field == Lat ? "004°30.000'W" : "48°36.741'N");
        await Assert.That(entry.IsInvalid(Lat) || entry.IsInvalid(Lon)).IsFalse();

        // Leaving the field.
        entry.SplitPair();
        await Assert.That((entry.Text(Lat), entry.Text(Lon))).IsEqualTo(("48°36.741'N", "004°30.000'W"));
        await Assert.That(entry.Value).IsEqualTo((48.61234567, -4.5));
    }

    [Test]
    public async Task A_Pair_That_Is_Typed_On_Is_No_Pair_Any_More_And_The_Other_Field_Is_As_It_Was()
    {
        var entry = NewEntry();
        entry.Enter(Lat, "48.5, 4");
        entry.Enter(Lat, "48.5, ");
        await Assert.That(entry.Value).IsNull();
        entry.Enter(Lat, "48.5");
        await Assert.That(entry.Value).IsEqualTo((48.5, s_at.Lon));
    }

    [Test]
    public async Task Typing_In_The_Other_Field_Keeps_The_Half_Of_A_Pair()
    {
        var entry = NewEntry();
        entry.Enter(Lat, "48.5, 4");
        entry.Enter(Lon, "5 W");
        await Assert.That(entry.Value).IsEqualTo((48.5, -5));
    }

    [Test]
    // One coordinate goes before a pair: this is the latitude field.
    [Arguments("47 38", null)]
    [Arguments("47,38", null)]
    [Arguments("47 61", "Minutes must be below 60")]
    [Arguments("3 30 W", "Use N or S for latitude, E or W for longitude")]
    [Arguments("91, 3.5", "Latitude goes up to 90°, longitude up to 180°")]
    [Arguments("47 38 3 30", "Can be read in more than one way. Add N or S and E or W")]
    [Arguments("47,5 3.5", "Can be read in more than one way. Add N or S and E or W")]
    [Arguments("harbour", "Not understood. Write it like 47 38.25 N")]
    [Arguments("", "Latitude is missing")]
    [Arguments(null, "Latitude is missing")]
    public async Task A_Refused_Text_Blocks_The_Position_And_Says_Why(string? text, string? reason)
    {
        var entry = NewEntry();
        entry.Enter(Lat, text);
        await Assert.That((entry.Reason, entry.IsInvalid(Lat), entry.Value is null))
            .IsEqualTo((reason, reason is not null, reason is not null));
        await Assert.That(entry.IsInvalid(Lon)).IsFalse();
        // Another format leaves it to be corrected.
        entry.SetFormat(CoordinateFormat.Dd);
        if (reason is not null) await Assert.That(entry.Text(Lat)).IsEqualTo(text ?? "");
    }

    [Test]
    public async Task A_Pasted_Position_Fills_Both_Fields()
    {
        var entry = NewEntry();
        entry.Paste(" 48°30'N 4°30'W\n");
        await Assert.That((entry.Text(Lat), entry.Text(Lon))).IsEqualTo(("48°30.000'N", "004°30.000'W"));
        await Assert.That(entry.Value).IsEqualTo((48.5, -4.5));
    }

    [Test]
    [Arguments("47,38", "Can be read in more than one way. Add N or S and E or W")]
    [Arguments("47 38.25 N", "This is not a latitude and a longitude")]
    [Arguments("", "Latitude is missing")]
    public async Task A_Paste_That_Is_No_Clear_Pair_Leaves_Nothing_Of_The_Old_Position(string text, string reason)
    {
        var entry = NewEntry();
        entry.Paste(text);
        await Assert.That((entry.Value, entry.Reason, entry.Text(Lat), entry.Text(Lon))).IsEqualTo((null, reason, text, ""));

        // The latitude corrected: the longitude is still asked for.
        entry.Enter(Lat, "47 38 N");
        await Assert.That((entry.Value, entry.Reason)).IsEqualTo((null, "Longitude is missing"));
    }

    [Test]
    public async Task A_Pasted_Page_Is_Not_Kept_In_The_Field()
    {
        var entry = NewEntry();
        entry.Paste(new string('4', 100_000));
        await Assert.That((entry.Reason, entry.Text(Lat).Length)).IsEqualTo(("Too long for a position", CoordinateParser.MaxLength + 1));
    }

    [Test]
    public async Task Without_A_Position_The_Fields_Are_Empty_And_Can_Be_Filled()
    {
        var entry = new PositionEntry(null, CoordinateFormat.Ddm);
        await Assert.That((entry.Text(Lat), entry.Text(Lon), entry.Reason)).IsEqualTo(("", "", "Latitude is missing"));
        entry.Enter(Lat, "1 N");
        entry.Enter(Lon, "2 E");
        await Assert.That(entry.Value).IsEqualTo((1, 2));
    }

    [Test]
    public async Task A_Longitude_Stored_Past_180_Stays_As_Stored()
    {
        var entry = new PositionEntry((10, 180.4), CoordinateFormat.Ddm);
        await Assert.That(entry.Text(Lon)).IsEqualTo("179°36.000'W");
        entry.Enter(Lat, "11 N");
        await Assert.That(entry.Value).IsEqualTo((11, 180.4));
    }

    [Test]
    [Arguments(48.0, -3.5, "48°00.000'N 003°30.000'W · 30.02 nm N of the boat")]
    [Arguments(47.51, -3.485, "47°30.600'N 003°29.100'W · 0.85 nm NE of the boat")]
    [Arguments(47.4995, -3.5, "47°29.970'N 003°30.000'W · 56 m S of the boat")]
    [Arguments(47.50005, -3.5, "47°30.003'N 003°30.000'W · at the boat")]
    public async Task The_Reading_Says_Where_It_Is_From_The_Boat(double lat, double lon, string expected) =>
        await Assert.That(PositionReading.Text((lat, lon), CoordinateFormat.Ddm, (47.5, -3.5))).IsEqualTo(expected);

    [Test]
    public async Task Without_A_Fix_The_Reading_Is_The_Position() =>
        await Assert.That(PositionReading.Text((48, -3.5), CoordinateFormat.Dd, null)).IsEqualTo("48.00000°N 003.50000°W");
}

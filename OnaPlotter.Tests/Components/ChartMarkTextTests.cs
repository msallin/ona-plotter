using OnaPlotter.Components.Map.Popups;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary><see cref="ChartMarkText"/>: what the popup of a chart's marks
/// says.</summary>
public class ChartMarkTextTests
{
    private static ChartMarkFacts Buoy => new(S57Shape.BuoyCan, S57Class.BoyLat);
    private static ChartMarkFacts Wreck => new(S57Shape.WreckDanger, S57Class.Wrecks);

    private static ChartMarkContent Text(params ChartMarkFacts[] marks) => ChartMarkText.Of(marks, UnitSystem.NauticalMetric);

    private static string[] Rows(ChartMarkContent content) => [.. content.Rows.Select(r => $"{r.Label}: {r.Value}")];

    [Test]
    public async Task A_Lit_Buoy_Is_Named_With_Its_Kind_Colour_Light_And_Topmark()
    {
        var content = Text(
            Buoy with { Name = "Channel 3", Category = "2", Colours = "4,1,4", Patterns = "1", Shape = "1", Status = "1" },
            new ChartMarkFacts(S57Shape.FlareGreen, S57Class.Lights)
            {
                Rhythm = "2", Group = "(2+1)", Colours = "4", PeriodS = 6, HeightM = 4.6, RangeM = 5 * 1852,
            },
            new ChartMarkFacts(S57Shape.TopTriangleUp, S57Class.TopMar) { Shape = "1", Colours = "4", Note = "Reported" });

        await Assert.That(content.Title).IsEqualTo("Channel 3");
        await Assert.That(content.Subtitle).IsEqualTo("Lateral buoy, starboard hand");
        await Assert.That(Rows(content)).IsEquivalentTo(
        [
            "Colour: Green, white, green, horizontal stripes",
            "Shape: Conical",
            "Status: Permanent",
            "Light: Flashing (2+1) green, 6 s, 4.6 m high, range 5 nm",
            "Topmark: Cone, point up, green",
            "Note: Reported",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(S57Class.BoyLat, "3", "Lateral buoy, preferred channel to starboard")]
    [Arguments(S57Class.BcnLat, "1", "Lateral beacon, port hand")]
    [Arguments(S57Class.BoyCar, "1", "North cardinal buoy")]
    [Arguments(S57Class.BcnCar, "4", "West cardinal beacon")]
    [Arguments(S57Class.BcnCar, null, "Cardinal beacon")]
    [Arguments(S57Class.BoyIsd, null, "Isolated danger buoy")]
    [Arguments(S57Class.BcnSaw, null, "Safe water beacon")]
    [Arguments(S57Class.BoySpp, "7,99", "Special purpose buoy, spoil ground")]
    [Arguments(S57Class.MorFac, "7", "Mooring buoy")]
    [Arguments(S57Class.LitVes, null, "Light vessel")]
    [Arguments(S57Class.BoyLat, "99", "Lateral buoy")]
    [Arguments(S57Class.BcnSpp, "50", "Special purpose beacon, entry prohibited")]
    [Arguments(S57Class.BcnSpp, "52", "Special purpose beacon, unknown purpose")]
    [Arguments(S57Class.BoySpp, "55,56", "Special purpose buoy, marine farm, artificial reef")]
    [Arguments(S57Class.BoyLat, "4", "Lateral buoy, preferred channel to port")]
    [Arguments(S57Class.BoyCar, "2", "East cardinal buoy")]
    [Arguments(S57Class.BoyCar, "3", "South cardinal buoy")]
    [Arguments(S57Class.BcnIsd, null, "Isolated danger beacon")]
    [Arguments(S57Class.BoySaw, null, "Safe water buoy")]
    [Arguments(S57Class.BoyInb, null, "Installation buoy")]
    [Arguments(S57Class.LitFlt, null, "Light float")]
    [Arguments(S57Class.DayMar, null, "Daymark")]
    [Arguments(S57Class.TopMar, null, "Topmark")]
    [Arguments(S57Class.BoyCar, null, "Cardinal buoy")]
    public async Task An_Aid_Without_A_Name_Has_Its_Kind_As_Title(S57Class kind, string? category, string title)
    {
        var content = Text(Buoy with { Class = kind, Category = category });

        await Assert.That(content.Title).IsEqualTo(title);
        await Assert.That(content.Subtitle).IsNull();
    }

    private static string Told(IEnumerable<int> codes, Func<string, ChartMarkFacts> mark, string label) => string.Join(" | ",
        codes.Select(code => Text(mark(code.ToString(System.Globalization.CultureInfo.InvariantCulture))).Rows
            .FirstOrDefault(r => r.Label == label).Value ?? "-"));

    [Test]
    public async Task Stripes_Are_Told_With_The_Colour() =>
        await Assert.That(Told(Enumerable.Range(1, 7), code => Buoy with { Colours = "3", Patterns = code }, "Colour")).IsEqualTo(
            "Red, horizontal stripes | Red, vertical stripes | Red, diagonal stripes | Red, squares | Red, stripes | Red, border stripe | Red");

    [Test]
    public async Task A_Beacons_Shape_Is_Told() =>
        await Assert.That(Told(Enumerable.Range(1, 8), code => Buoy with { Class = S57Class.BcnLat, Shape = code }, "Shape")).IsEqualTo(
            "Stake | Withy | Tower | Lattice | Pile | Cairn | Buoyant | -");

    [Test]
    public async Task How_The_Water_Covers_A_Hazard_Is_Told() =>
        await Assert.That(Told(Enumerable.Range(1, 8), code => Wreck with { WaterLevel = code }, "Water")).IsEqualTo(
            "Shows at high water | Always dry | Always under water | Covers and uncovers | Awash | Floods | Floating | -");

    [Test]
    public async Task A_Wrecks_Category_Is_Its_Subtitle() =>
        await Assert.That(string.Join(" | ", Enumerable.Range(1, 5).Select(code => Text(Wreck with { Category = $"{code}" }).Subtitle)))
            .IsEqualTo("Not dangerous by the chart | Dangerous wreck | Remains of a wreck | Masts showing | Hull or superstructure showing");

    // The period to a tenth; a light nothing is known of has its row all the
    // same.
    [Test]
    [Arguments(2.04, "2 s")]
    [Arguments(null, "No details")]
    public async Task A_Lights_Row_Is_There_Whatever_Is_Known(double? period, string text)
    {
        var content = Text(new ChartMarkFacts(S57Shape.FlareWhite, S57Class.Lights) { PeriodS = period });

        await Assert.That(Rows(content)).IsEquivalentTo([$"Light: {text}"]);
    }

    [Test]
    public async Task A_Sounding_By_A_Hazard_Of_Unknown_Depth_Is_Not_Called_Shallower()
    {
        var content = Text(Wreck with { SoundingM = 1.7 });

        await Assert.That(Rows(content)).IsEquivalentTo(["Depth: unknown", "Sounding: 1.7 m, beside it"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // A topmark's status and note need a row to stand under.
    [Test]
    [Arguments(null, null, "")]
    [Arguments("1", null, "Topmark: No details|Status: Permanent")]
    [Arguments(null, "Bent", "Topmark: No details|Note: Bent")]
    [Arguments("99", " ", "")]
    public async Task A_Topmark_Of_Unknown_Shape_Has_A_Row_Only_With_Something_To_Say(string? status, string? note, string rows)
    {
        var content = Text(Buoy, new ChartMarkFacts(S57Shape.TopCan, S57Class.TopMar) { Status = status, Note = note });

        await Assert.That(string.Join('|', Rows(content))).IsEqualTo(rows);
    }

    [Test]
    public async Task A_Buoys_Title_Is_Not_The_Name_Of_A_Hazard_By_It()
    {
        var content = Text(Buoy, Wreck with { Name = "Old barge" });

        await Assert.That(content.Title).IsEqualTo("Lateral buoy");
    }

    [Test]
    public async Task The_Name_Of_A_Further_Aid_Names_An_Unnamed_Buoy() =>
        await Assert.That(Text(Buoy, Buoy with { Name = "Channel 4" }).Title).IsEqualTo("Channel 4");

    [Test]
    public async Task A_Lights_Colour_Nobody_Knows_Is_Told_As_That()
    {
        var content = Text(new ChartMarkFacts(S57Shape.FlareWhite, S57Class.Lights) { Rhythm = "2", Colours = "99" });

        await Assert.That(Rows(content)).IsEquivalentTo(["Light: Flashing unknown colour"]);
    }

    [Test]
    public async Task A_Code_Nobody_Knows_Says_Nothing_But_For_A_Colour()
    {
        var content = Text(Buoy with { Colours = "99", Patterns = "99", Shape = "99", Status = "99", WaterLevel = "99" });

        await Assert.That(Rows(content)).IsEquivalentTo(["Colour: Unknown colour"]);
    }

    [Test]
    public async Task A_Light_Alone_Has_Its_Sector_And_Bearing()
    {
        var content = Text(new ChartMarkFacts(S57Shape.FlareRed, S57Class.Lights)
        {
            Rhythm = "8", Group = "()", Colours = "3", PeriodS = 2.5, SectorFromDeg = 45, SectorToDeg = 120.5, OrientationDeg = 7,
            Category = "1",
        });

        await Assert.That(content.Title).IsEqualTo("Light");
        await Assert.That(Rows(content)).IsEquivalentTo(
        [
            "Light: Occulting red, 2.5 s, directional",
            "Sector: 045° to 120.5° true, seen from seaward",
            "Bearing: 007° true, seen from seaward",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(1.8, "1.8 m", "5.9 ft")]
    [Arguments(9.1, "9.1 m", "29.8 ft")]
    [Arguments(-0.3, "dries 0.3 m", "dries 1.0 ft")]
    [Arguments(0.0, "0.0 m", "0.0 ft")]
    public async Task A_Hazards_Depth_Is_Cut_Off_In_The_Helms_Unit_As_On_The_Chart(double depth, string meters, string feet)
    {
        ChartMarkFacts[] marks = [Wreck with { DepthM = depth }];

        await Assert.That(ChartMarkText.Of(marks, UnitSystem.NauticalMetric).Rows[0]).IsEqualTo(("Depth", meters));
        await Assert.That(ChartMarkText.Of(marks, UnitSystem.NauticalImperialUs).Rows[0]).IsEqualTo(("Depth", feet));
    }

    [Test]
    public async Task A_Hazard_Tells_Its_Own_Depth_Apart_From_A_Shallower_Sounding_Beside_It()
    {
        var content = Text(Wreck with { DepthM = 10, SoundingM = 1.7, Category = "2", WaterLevel = "3", Note = "Piles" });

        await Assert.That(content.Title).IsEqualTo("Wreck");
        await Assert.That(content.Subtitle).IsEqualTo("Dangerous wreck");
        await Assert.That(Rows(content)).IsEquivalentTo(
        [
            "Depth: 10.0 m", "Sounding: 1.7 m, shallower, beside it", "Water: Always under water", "Note: Piles",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(null, "2", "unknown")]
    [Arguments(null, null, "unknown")]
    [Arguments(3.0, "2", "3.0 m, chart says depth unknown")]
    [Arguments(3.0, "3", "3.0 m, doubtful")]
    [Arguments(3.0, "4", "3.0 m, unreliable")]
    [Arguments(3.0, "7", "3.0 m, least depth unknown")]
    [Arguments(3.0, "8", "3.0 m, reported, not surveyed")]
    [Arguments(3.0, "9", "3.0 m, reported, not confirmed")]
    [Arguments(3.0, "3,8,2", "3.0 m, doubtful, reported, not surveyed, chart says depth unknown")]
    [Arguments(null, "8", "unknown, reported, not surveyed")]
    [Arguments(null, "2,4", "unknown, unreliable")]
    [Arguments(3.0, "6", "3.0 m")]
    public async Task A_Depth_That_Is_Unknown_Or_Doubtful_Is_Told_As_That(double? depth, string? quality, string text)
    {
        var content = Text(Wreck with { DepthM = depth, DepthQuality = quality });

        await Assert.That(content.Rows[0]).IsEqualTo(("Depth", text));
    }

    [Test]
    public async Task Further_Marks_Of_The_Place_Follow_With_Their_Own_Rows()
    {
        var content = Text(
            new ChartMarkFacts(S57Shape.ObstructionDanger, S57Class.Obstrn) { Name = "Pile", Category = "4" },
            new ChartMarkFacts(S57Shape.RockDeep, S57Class.UwtRoc) { DepthM = 30, Status = "18" });

        await Assert.That(content.Title).IsEqualTo("Pile");
        await Assert.That(content.Subtitle).IsEqualTo("Obstruction, crib");
        await Assert.That(Rows(content)).IsEquivalentTo(
        [
            "Depth: unknown", "Also: Rock", "Depth: 30.0 m", "Status: Existence doubtful",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(S57Shape.WreckDanger, "Wreck")]
    [Arguments(S57Shape.RockAwash, "Rock")]
    [Arguments(S57Shape.ObstructionCovers, "Obstruction")]
    [Arguments(S57Shape.AreaDepth, "Wreck or obstruction")]
    [Arguments(S57Shape.BuoyPillar, "Buoy")]
    [Arguments(S57Shape.Tower, "Beacon")]
    [Arguments(S57Shape.TopCan, "Topmark")]
    [Arguments(S57Shape.FlareWhite, "Light")]
    public async Task A_Mark_Without_Facts_Is_Told_By_Its_Symbol(S57Shape symbol, string title)
    {
        await Assert.That(Text(new ChartMarkFacts(symbol, null)).Title).IsEqualTo(title);
    }

    [Test]
    [Arguments("7", "Obscured, flashing white")]
    [Arguments("4,8", "Partially obscured, intensified, flashing white")]
    [Arguments("3", "Faint, flashing white")]
    public async Task A_Light_That_Does_Not_Show_Fully_Says_So_First(string visibility, string text)
    {
        var content = Text(new ChartMarkFacts(S57Shape.FlareWhite, S57Class.Lights) { Rhythm = "2", Colours = "1", Visibility = visibility });

        await Assert.That(Rows(content)).IsEquivalentTo([$"Light: {text}"]);
    }

    [Test]
    public async Task Status_And_Note_Stand_Under_The_Mark_They_Are_Of()
    {
        var content = Text(
            Buoy with { Status = "1", Note = "Moved" },
            new ChartMarkFacts(S57Shape.FlareRed, S57Class.Lights) { Colours = "3", Status = "5" },
            Wreck with { DepthM = 2, Status = "18" });

        await Assert.That(Rows(content)).IsEquivalentTo(
        [
            "Status: Permanent", "Note: Moved", "Light: Red", "Status: Periodic", "Also: Wreck",
            "Depth: 2.0 m", "Status: Existence doubtful",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Mark_Whose_Facts_Were_Not_Kept_Says_That_Details_Are_Missing()
    {
        var content = Text(
            new ChartMarkFacts(S57Shape.TopCan, null) { Incomplete = true },
            new ChartMarkFacts(S57Shape.WreckDanger, null) { DepthM = 3, Incomplete = true });

        await Assert.That(Rows(content)).IsEquivalentTo(
        [
            "Topmark: No details", "Details: Incomplete, the chart may say more", "Also: Wreck", "Depth: 3.0 m",
            "Details: Incomplete, the chart may say more",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Chart_Datum_Is_Named_Only_For_Depths()
    {
        var light = new ChartMarkFacts(S57Shape.FlareWhite, S57Class.Lights) { HeightM = 16.5 };

        await Assert.That(Text(light).Source).IsEqualTo("From the chart");
        await Assert.That(Text(Wreck).Source).IsEqualTo("From the chart");
        await Assert.That(Text(Wreck with { DepthM = -0.3 }).Source).IsEqualTo("From the chart, depths at chart datum");
        await Assert.That(Text(Wreck with { SoundingM = 1.5 }).Source).IsEqualTo("From the chart, depths at chart datum");
    }

    [Test]
    public async Task A_Further_Mark_Is_Told_With_Its_Name_And_A_Hazards_Category()
    {
        var content = Text(
            Buoy,
            Buoy with { Name = "Channel 4" },
            Wreck with { Category = "2", DepthM = 3, HeightM = 1.2 });

        await Assert.That(Rows(content)).IsEquivalentTo(
        [
            "Also: Channel 4, lateral buoy", "Also: Wreck", "Kind: Dangerous wreck", "Depth: 3.0 m", "Height: 1.2 m",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Daymark_Is_Called_One_And_Half_A_Sector_Is_Not_Told()
    {
        var content = Text(
            new ChartMarkFacts(S57Shape.TopCan, S57Class.DayMar) { Shape = "19" },
            new ChartMarkFacts(S57Shape.FlareRed, S57Class.Lights) { Colours = "3", SectorFromDeg = 45 });

        await Assert.That(Rows(content)).IsEquivalentTo(["Daymark: Square", "Light: Red"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Title_Is_The_Name_Else_The_Kind()
    {
        await Assert.That(ChartMarkText.TitleOf([Buoy with { Name = "Channel 3" }])).IsEqualTo("Channel 3");
        await Assert.That(ChartMarkText.TitleOf([Buoy])).IsEqualTo("Lateral buoy");
    }

    [Test]
    public async Task No_Text_Says_That_Anything_Is_Safe()
    {
        var texts = new List<string>();
        for (int code = 0; code <= 60; code++)
        {
            string text = code.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var kind in Enum.GetValues<S57Class>())
            {
                var content = Text(new ChartMarkFacts(S57Shape.WreckDeep, kind)
                {
                    Category = text, WaterLevel = text, Status = text, DepthQuality = text, DepthM = 50,
                });
                texts.AddRange([content.Title, content.Subtitle ?? "", .. Rows(content)]);
            }
        }

        await Assert.That(texts.Where(t => t.Contains("safe ", StringComparison.OrdinalIgnoreCase) && !t.Contains("Safe water")
            || System.Text.RegularExpressions.Regex.IsMatch(t, @"\bclear\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))).IsEmpty();
    }
}

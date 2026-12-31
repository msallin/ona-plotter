using System.Text;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="S57Symbols"/>: which symbol a buoy, a beacon, a topmark,
/// a light and a hazard of an electronic chart get.</summary>
public class S57SymbolsTests
{
    private const float None = float.NaN;

    private static S57Symbol? Of(S57Layer layer, int shape = 0, string colours = "", string patterns = "", int water = 0,
        int wreck = 0, int mooring = 0, float depth = None) => S57Symbols.Of(layer, new S57Attributes
        {
            Shape = shape,
            Colours = Encoding.ASCII.GetBytes(colours),
            Patterns = Encoding.ASCII.GetBytes(patterns),
            WaterLevel = water,
            Wreck = wreck,
            Mooring = mooring,
            DepthM = depth,
        });

    private static S57Shape ShapeOf(S57Layer layer, int shape = 0, int water = 0, int wreck = 0, float depth = None) =>
        Of(layer, shape, water: water, wreck: wreck, depth: depth)!.Value.Shape;

    [Test]
    public async Task A_Symbol_Keeps_What_It_Is_Made_Of()
    {
        var symbol = S57Symbol.Of(S57Shape.RockDanger, S57Pattern.BorderedSquares, 13, 6, 1).WithDepth();
        await Assert.That((symbol.Shape, symbol.Pattern, symbol.HasDepth))
            .IsEqualTo((S57Shape.RockDanger, S57Pattern.BorderedSquares, true));
        await Assert.That((symbol.Color(0), symbol.Color(1), symbol.Color(2))).IsEqualTo((13, 6, 1));
    }

    // --- Hazards ---------------------------------------------------------------------------------

    // Water level, depth, CATWRK, and what a wreck, an obstruction and a rock of
    // those look like.
    [Test]
    [Arguments(1, None, 0, S57Shape.WreckShowing, S57Shape.ObstructionDry, S57Shape.RockDry)]
    [Arguments(2, 0f, 0, S57Shape.WreckShowing, S57Shape.ObstructionDry, S57Shape.RockDry)]
    [Arguments(2, -1.2f, 0, S57Shape.WreckShowing, S57Shape.ObstructionDry, S57Shape.RockDry)]
    // Dry with water over it: a contradiction.
    [Arguments(1, 0.1f, 0, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockDanger)]
    [Arguments(4, None, 0, S57Shape.WreckDanger, S57Shape.ObstructionCovers, S57Shape.RockCovers)]
    [Arguments(4, 25f, 0, S57Shape.WreckDanger, S57Shape.ObstructionCovers, S57Shape.RockCovers)]
    [Arguments(0, 0f, 0, S57Shape.WreckDanger, S57Shape.ObstructionCovers, S57Shape.RockCovers)]
    [Arguments(3, -0f, 0, S57Shape.WreckDanger, S57Shape.ObstructionCovers, S57Shape.RockCovers)]
    [Arguments(5, None, 0, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockAwash)]
    [Arguments(5, 30f, 0, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockAwash)]
    // Deep from 20 m, under water or nothing said.
    [Arguments(0, 20f, 0, S57Shape.WreckDeep, S57Shape.ObstructionDeep, S57Shape.RockDeep)]
    [Arguments(3, 120f, 0, S57Shape.WreckDeep, S57Shape.ObstructionDeep, S57Shape.RockDeep)]
    [Arguments(3, 19.9f, 0, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockDanger)]
    [Arguments(0, 0.1f, 0, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockDanger)]
    [Arguments(6, 30f, 0, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockDanger)]
    [Arguments(7, 30f, 0, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockDanger)]
    public async Task A_Hazard_Looks_As_Its_Data_Say(int water, float depth, int wreck, S57Shape wrecked, S57Shape obstruction, S57Shape rock)
    {
        await Assert.That(ShapeOf(S57Layer.Wreck, water: water, wreck: wreck, depth: depth)).IsEqualTo(wrecked);
        await Assert.That(ShapeOf(S57Layer.Obstruction, water: water, depth: depth)).IsEqualTo(obstruction);
        await Assert.That(ShapeOf(S57Layer.Rock, water: water, depth: depth)).IsEqualTo(rock);
    }

    [Test]
    [Arguments(0)]
    [Arguments(3)]
    [Arguments(6)]
    [Arguments(7)]
    [Arguments(99)]
    public async Task A_Hazard_Of_Unknown_Depth_Is_Dangerous(int water)
    {
        await Assert.That(ShapeOf(S57Layer.Wreck, water: water)).IsEqualTo(S57Shape.WreckDanger);
        await Assert.That(ShapeOf(S57Layer.Obstruction, water: water)).IsEqualTo(S57Shape.ObstructionDanger);
        await Assert.That(ShapeOf(S57Layer.Rock, water: water)).IsEqualTo(S57Shape.RockDanger);
    }

    // CATWRK, water level, depth.
    [Test]
    [Arguments(1, 0, None, S57Shape.WreckDeep)]
    [Arguments(1, 3, None, S57Shape.WreckDeep)]
    [Arguments(1, 5, None, S57Shape.WreckDanger)]
    [Arguments(1, 3, 5f, S57Shape.WreckDanger)]
    [Arguments(1, 3, 25f, S57Shape.WreckDeep)]
    [Arguments(3, 3, 25f, S57Shape.WreckDeep)]
    // Called dangerous, or showing: a depth does not make it harmless.
    [Arguments(2, 3, 25f, S57Shape.WreckDanger)]
    [Arguments(4, 0, 25f, S57Shape.WreckDanger)]
    [Arguments(5, 3, 25f, S57Shape.WreckDanger)]
    [Arguments(4, 0, None, S57Shape.WreckShowing)]
    [Arguments(5, 5, 0f, S57Shape.WreckShowing)]
    [Arguments(5, 3, None, S57Shape.WreckDanger)]
    public async Task A_Wreck_Is_Judged_By_What_The_Chart_Calls_It_And_Its_Depth(int catwrk, int water, float depth, S57Shape shape)
    {
        await Assert.That(ShapeOf(S57Layer.Wreck, water: water, wreck: catwrk, depth: depth)).IsEqualTo(shape);
    }

    // --- Aids ------------------------------------------------------------------------------------

    [Test]
    [Arguments(1, S57Shape.BuoyCone)]
    [Arguments(2, S57Shape.BuoyCan)]
    [Arguments(3, S57Shape.BuoySphere)]
    [Arguments(4, S57Shape.BuoyPillar)]
    [Arguments(5, S57Shape.BuoySpar)]
    [Arguments(6, S57Shape.BuoyBarrel)]
    [Arguments(7, S57Shape.BuoySuper)]
    [Arguments(8, S57Shape.Buoy)]
    [Arguments(0, S57Shape.Buoy)]
    [Arguments(99, S57Shape.Buoy)]
    public async Task A_Buoy_Has_Its_Shape(int code, S57Shape shape)
    {
        await Assert.That(ShapeOf(S57Layer.Buoy, code)).IsEqualTo(shape);
    }

    [Test]
    public async Task An_Installation_Buoy_Without_A_Shape_And_A_Light_Float_Are_Super_Buoys()
    {
        await Assert.That(ShapeOf(S57Layer.InstallationBuoy)).IsEqualTo(S57Shape.BuoySuper);
        await Assert.That(ShapeOf(S57Layer.InstallationBuoy, 2)).IsEqualTo(S57Shape.BuoyCan);
        await Assert.That(ShapeOf(S57Layer.LightFloat, 2)).IsEqualTo(S57Shape.BuoySuper);
    }

    [Test]
    public async Task Only_A_Mooring_Buoy_Of_The_Mooring_Facilities_Is_A_Mark()
    {
        await Assert.That(Of(S57Layer.Mooring, mooring: 7)!.Value.Shape).IsEqualTo(S57Shape.Buoy);
        foreach (int category in (int[])[0, 1, 5]) await Assert.That(Of(S57Layer.Mooring, mooring: category)).IsNull();
    }

    [Test]
    [Arguments(1, S57Shape.Stake)]
    [Arguments(2, S57Shape.Stake)]
    [Arguments(3, S57Shape.Tower)]
    [Arguments(4, S57Shape.Tower)]
    [Arguments(5, S57Shape.Stake)]
    [Arguments(6, S57Shape.Tower)]
    [Arguments(7, S57Shape.BuoySpar)]
    [Arguments(0, S57Shape.Stake)]
    public async Task A_Beacon_Has_Its_Shape(int code, S57Shape shape)
    {
        await Assert.That(ShapeOf(S57Layer.Beacon, code)).IsEqualTo(shape);
    }

    [Test]
    [Arguments(1, S57Shape.TopTriangleUp)]
    [Arguments(24, S57Shape.TopTriangleUp)]
    [Arguments(25, S57Shape.TopTriangleDown)]
    [Arguments(3, S57Shape.TopSphere)]
    [Arguments(4, S57Shape.TopTwoSpheres)]
    [Arguments(5, S57Shape.TopCan)]
    [Arguments(7, S57Shape.TopX)]
    [Arguments(8, S57Shape.TopCross)]
    [Arguments(10, S57Shape.TopConesPoint)]
    [Arguments(11, S57Shape.TopConesBase)]
    [Arguments(12, S57Shape.TopDiamond)]
    [Arguments(19, S57Shape.TopSquare)]
    [Arguments(13, S57Shape.TopConesUp)]
    [Arguments(14, S57Shape.TopConesDown)]
    [Arguments(33, S57Shape.TopBoard)]
    [Arguments(0, S57Shape.TopBoard)]
    public async Task A_Topmark_Has_Its_Shape(int code, S57Shape shape)
    {
        await Assert.That(ShapeOf(S57Layer.Top, code)).IsEqualTo(shape);
    }

    [Test]
    // Orange border, white inside.
    [Arguments("11,1", "6", S57Pattern.Border, 11, 1, 0)]
    // White border, black and white squares.
    [Arguments("1,2,1,1,2", "6,4", S57Pattern.BorderedSquares, 1, 2, 1)]
    [Arguments("2,6", "4", S57Pattern.Squares, 2, 6, 0)]
    // Red over green.
    [Arguments("3,3,4,4", "6,1", S57Pattern.Horizontal, 3, 4, 0)]
    // Upright stripes.
    [Arguments("3,1", "2", S57Pattern.Vertical, 3, 1, 0)]
    [Arguments("3,1", "3", S57Pattern.Diagonal, 3, 1, 0)]
    [Arguments("3,4,3", "", S57Pattern.Horizontal, 3, 4, 3)]
    [Arguments("3,4", "5", S57Pattern.Horizontal, 3, 4, 0)]
    // More than three.
    [Arguments("3,4,3,4", "1", S57Pattern.Horizontal, 3, 4, 3)]
    [Arguments("3,3", "1", S57Pattern.Horizontal, 3, 0, 0)]
    [Arguments("", "", S57Pattern.Horizontal, S57Symbol.UnknownColor, 0, 0)]
    [Arguments("x", "", S57Pattern.Horizontal, S57Symbol.UnknownColor, 0, 0)]
    [Arguments("99", "", S57Pattern.Horizontal, S57Symbol.UnknownColor, 0, 0)]
    [Arguments("3,x", "1", S57Pattern.Horizontal, 3, S57Symbol.UnknownColor, 0)]
    [Arguments(",3", "", S57Pattern.Horizontal, S57Symbol.UnknownColor, 3, 0)]
    public async Task Colours_And_Pattern(string colours, string patterns, S57Pattern pattern, int c1, int c2, int c3)
    {
        var symbol = Of(S57Layer.Buoy, 2, colours, patterns)!.Value;

        await Assert.That(symbol).IsEqualTo(S57Symbol.Of(S57Shape.BuoyCan, pattern, c1, c2, c3));
        await Assert.That(symbol.IsHazard).IsFalse();
    }

    [Test]
    [Arguments("1", S57Shape.FlareWhite, 6, 0)]
    [Arguments("6", S57Shape.FlareWhite, 6, 0)]
    [Arguments("1,6", S57Shape.FlareWhite, 6, 0)]
    [Arguments("3", S57Shape.FlareRed, 3, 0)]
    [Arguments("4", S57Shape.FlareGreen, 4, 0)]
    [Arguments("11", S57Shape.FlareOther, 12, 0)]
    [Arguments("", S57Shape.FlareOther, 12, 0)]
    [Arguments("x", S57Shape.FlareOther, 12, 0)]
    [Arguments("1,4", S57Shape.FlareWhite, 6, 4)]
    [Arguments("3,4,1", S57Shape.FlareRed, 3, 4)]
    public async Task A_Light_Has_The_Flare_Of_Its_Colour(string colours, S57Shape shape, int c1, int c2)
    {
        await Assert.That(Of(S57Layer.Light, colours: colours)!.Value).IsEqualTo(S57Symbol.Of(shape, c1: c1, c2: c2));
    }

    [Test]
    public async Task An_Islet_Has_No_Colour_And_Is_No_Hazard()
    {
        var islet = Of(S57Layer.Land)!.Value;

        await Assert.That(islet).IsEqualTo(S57Symbol.Of(S57Shape.Islet));
        await Assert.That(islet.IsHazard).IsFalse();
        await Assert.That(S57Symbol.Of(S57Shape.RockDry).IsHazard).IsTrue();
    }

    [Test]
    public async Task A_Sounding_Is_Drawn_Without_A_Symbol() =>
        await Assert.That(Of(S57Layer.Sounding, depth: 3)).IsNull();

    [Test]
    public async Task Each_Shape_Stands_For_What_Its_Name_Says()
    {
        (S57Shape Shape, S57HazardState State)[] hazards =
        [
            (S57Shape.WreckDeep, S57HazardState.Deep), (S57Shape.RockDeep, S57HazardState.Deep),
            (S57Shape.ObstructionDeep, S57HazardState.Deep),
            (S57Shape.RockCovers, S57HazardState.Covers), (S57Shape.ObstructionCovers, S57HazardState.Covers),
            (S57Shape.RockAwash, S57HazardState.Awash),
            (S57Shape.WreckShowing, S57HazardState.Showing), (S57Shape.RockDry, S57HazardState.Showing),
            (S57Shape.ObstructionDry, S57HazardState.Showing),
            (S57Shape.WreckDanger, S57HazardState.Dangerous), (S57Shape.RockDanger, S57HazardState.Dangerous),
            (S57Shape.ObstructionDanger, S57HazardState.Dangerous), (S57Shape.AreaDepth, S57HazardState.Dangerous),
        ];
        var states = hazards.ToDictionary(h => h.Shape, h => h.State);
        // The start of the names of a family.
        (string Name, S57Family Family)[] families =
        [
            ("Islet", S57Family.Islet), ("Stake", S57Family.Beacon), ("Tower", S57Family.Beacon), ("Buoy", S57Family.Buoy),
            ("Top", S57Family.Topmark), ("Flare", S57Family.Flare), ("Wreck", S57Family.Wreck), ("Rock", S57Family.Rock),
            ("Obstruction", S57Family.Obstruction), ("Area", S57Family.Area),
        ];

        foreach (var shape in Enum.GetValues<S57Shape>())
        {
            var family = families.Single(f => $"{shape}".StartsWith(f.Name, StringComparison.Ordinal)).Family;
            await Assert.That(shape.Family()).IsEqualTo(family).Because($"{shape}");
            await Assert.That(shape.State()).IsEqualTo(states.GetValueOrDefault(shape)).Because($"{shape}");
        }
    }

    [Test]
    public async Task A_Hazard_Of_Known_Depth_Shows_It_Unless_It_Is_Above_The_Water()
    {
        S57Shape[] without = [S57Shape.WreckShowing, S57Shape.RockDry, S57Shape.ObstructionDry];
        foreach (var shape in Enum.GetValues<S57Shape>())
        {
            var symbol = S57Symbol.Of(shape);
            bool isArea = shape == S57Shape.AreaDepth;
            await Assert.That(S57Symbols.ShowsDepth(symbol)).IsEqualTo(isArea).Because($"{shape}");
            await Assert.That(S57Symbols.ShowsDepth(symbol.WithDepth())).IsEqualTo(symbol.IsHazard && !without.Contains(shape))
                .Because($"{shape}");
        }
    }

    [Test]
    public async Task Each_Shape_Has_A_Priority_Of_Its_Group()
    {
        // The islet lowest, then the hazards, the dangerous last, then the aids.
        (S57Shape From, S57Shape To, int Priority)[] groups =
        [
            (S57Shape.Islet, S57Shape.Islet, 0),
            (S57Shape.WreckDeep, S57Shape.ObstructionDeep, 1),
            (S57Shape.WreckShowing, S57Shape.ObstructionDry, 2),
            (S57Shape.WreckDanger, S57Shape.ObstructionDanger, 3),
            (S57Shape.Stake, S57Shape.Tower, 4),
            (S57Shape.BuoyCan, S57Shape.Buoy, 5),
            (S57Shape.TopTriangleUp, S57Shape.TopBoard, 6),
            (S57Shape.FlareWhite, S57Shape.FlareOther, 7),
            // As a dangerous one: it lies with its figure over the hazards.
            (S57Shape.AreaDepth, S57Shape.AreaDepth, 3),
        ];
        foreach (var (from, to, priority) in groups)
            for (var shape = from; shape <= to; shape++)
                await Assert.That(S57Symbols.PriorityOf(shape)).IsEqualTo(priority);
        await Assert.That(groups.Sum(g => g.To - g.From + 1)).IsEqualTo(Enum.GetValues<S57Shape>().Length);
    }
}

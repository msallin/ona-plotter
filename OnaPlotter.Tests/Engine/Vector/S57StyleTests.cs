using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using static OnaPlotter.Tests.Engine.Vector.TestRings;
using static OnaPlotter.Tests.ColorMath;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="S57Style"/> on tiles built in code: in which colour each object of
/// a chart is drawn and what lies on what. Above all, no water may ever look
/// deeper than any chart of the tile has it.
/// </summary>
public class S57StyleTests
{
    private static readonly StylePalette Colors = S57Style.LightPalette;
    private static readonly int[] Whole = Rect(0, 0, 4096, 4096);

    private static BuiltTile Build(MvtWriter tile, int zoom = 14) =>
        BuiltTile.Of(tile.ToArray(), zoom, S57Style.Style, Colors, new(DisplayTilePx: S57Style.Chart.DisplayTilePx, KeepsEveryPoint: true));

    private static MvtWriter Area(MvtWriter tile, string layer, int[] ring, params (string, object)[] tags) =>
        tile.Layer(layer, l => l.Polygon([ring], tags));

    private static (string, object)[] Tags(string key, object? value) => value is null ? [] : [(key, value)];

    // The colour on top; the first fragment drawn stays.
    private static S57Color? ColorAt(BuiltTile built, double x, double y)
    {
        foreach (var t in built.Triangles)
        {
            double a = Side(t.X0, t.Y0, t.X1, t.Y1), b = Side(t.X1, t.Y1, t.X2, t.Y2), c = Side(t.X2, t.Y2, t.X0, t.Y0);
            if ((a > 0) == (b > 0) && (b > 0) == (c > 0)) return ColorOf(t.Color);
        }
        return null;
        double Side(double x0, double y0, double x1, double y1) => (x1 - x0) * (y - y0) - (y1 - y0) * (x - x0);
    }

    private static S57Color ColorOf(Rgba color) => Enum.GetValues<S57Color>().Single(c => Colors[(byte)c] == color);

    // --- Depths ----------------------------------------------------------------------------------

    [Test]
    [Arguments(null, S57Color.VeryShallow)]
    [Arguments(-4.6, S57Color.Drying)]
    [Arguments(-0.1, S57Color.Drying)]
    [Arguments(0.0, S57Color.VeryShallow)]
    [Arguments(1.7, S57Color.VeryShallow)]
    [Arguments(1.8, S57Color.Shallow)]
    [Arguments(2.0, S57Color.Shallow)]
    [Arguments(4.9, S57Color.Shallow)]
    [Arguments(5.0, S57Color.Medium)]
    [Arguments(5.4, S57Color.Medium)]
    [Arguments(9.0, S57Color.Medium)]
    [Arguments(9.1, S57Color.Deep)]
    [Arguments(10.0, S57Color.Deep)]
    [Arguments(5000.0, S57Color.Deep)]
    public async Task Each_Depth_Has_Its_Shade_By_The_Least_One_Of_The_Area(double? least, S57Color color)
    {
        foreach (string layer in new[] { "DEPARE", "DRGARE" })
        {
            var built = Build(Area(new(), layer, Whole, [("DRVAL2", 50.0), .. Tags("DRVAL1", least)]));
            await Assert.That(built.Area(Colors[(byte)color])).IsEqualTo(1).Within(1e-9).Because(layer);
        }
    }

    [Test]
    public async Task A_Depth_Of_Any_Kind_Of_Number_Counts_And_Words_Are_None()
    {
        object[] tens = [10.0, 10f, 10, 10L];
        foreach (object ten in tens)
            await Assert.That(Build(Area(new(), "DEPARE", Whole, ("DRVAL1", ten))).Area(Colors[(byte)S57Color.Deep])).IsEqualTo(1).Within(1e-9);
        await Assert.That(Build(Area(new(), "DEPARE", Whole, ("DRVAL1", "deep"))).Area(Colors[(byte)S57Color.VeryShallow])).IsEqualTo(1).Within(1e-9);
    }

    // Two charts of one place in one tile, whose order there says nothing.
    [Test]
    public async Task Where_Charts_Overlap_The_Shallower_One_Is_Seen_In_Either_Order()
    {
        (string Layer, object? Least)[] deepestFirst =
            [("DEPARE", 20.0), ("DEPARE", 5.4), ("DEPARE", 1.8), ("DEPARE", null), ("DEPARE", -1.0), ("LNDARE", null)];
        for (int i = 0; i < deepestFirst.Length; i++)
        {
            for (int j = i + 1; j < deepestFirst.Length; j++)
            {
                foreach (var pair in new[] { (deepestFirst[i], deepestFirst[j]), (deepestFirst[j], deepestFirst[i]) })
                {
                    var tile = Area(Area(new(), pair.Item1.Layer, Whole, Tags("DRVAL1", pair.Item1.Least)), pair.Item2.Layer, Whole, Tags("DRVAL1", pair.Item2.Least));
                    var (layer, least) = deepestFirst[j];
                    var alone = Build(Area(new(), layer, Whole, Tags("DRVAL1", least)));
                    await Assert.That(ColorAt(Build(tile), 0.3, 0.6)).IsEqualTo(ColorAt(alone, 0.3, 0.6)).Because($"{pair}");
                }
            }
        }
    }

    [Test]
    public async Task A_Place_Nobody_Surveyed_Hides_Depths_But_Not_Shoals()
    {
        foreach (var (least, seen) in new[] { (20.0, S57Color.Unsurveyed), (2.0, S57Color.Unsurveyed), (0.5, S57Color.VeryShallow), (-1.0, S57Color.Drying) })
        {
            var built = Build(Area(Area(new(), "UNSARE", Whole), "DEPARE", Whole, ("DRVAL1", least)));
            await Assert.That(ColorAt(built, 0.3, 0.6)).IsEqualTo(seen);
        }
    }

    // --- What lies over the depths ---------------------------------------------------------------

    [Test]
    [Arguments("LNDARE", S57Color.Land)]
    [Arguments("LAKARE", S57Color.InlandWater)]
    [Arguments("RIVERS", S57Color.InlandWater)]
    [Arguments("CANALS", S57Color.InlandWater)]
    [Arguments("PONTON", S57Color.Structure)]
    [Arguments("DAMCON", S57Color.Structure)]
    [Arguments("SLCONS", S57Color.Structure)]
    [Arguments("DRYDOC", S57Color.Structure)]
    public async Task Land_Lies_Over_Water_Lakes_And_Structures_Over_Land(string layer, S57Color color)
    {
        var tile = Area(Area(Area(new(), layer, Rect(1000, 1000, 3000, 3000)), "LNDARE", Rect(0, 0, 4096, 3500)), "DEPARE", Whole, ("DRVAL1", -2.0));
        var built = Build(tile);
        await Assert.That(ColorAt(built, 0.4, 0.6)).IsEqualTo(color);
        await Assert.That(ColorAt(built, 0.1, 0.12)).IsEqualTo(S57Color.Land);
        await Assert.That(ColorAt(built, 0.1, 0.95)).IsEqualTo(S57Color.Drying);
    }

    // How a thing lies to the water: 1 and 2 dry, 3 under it, 4 covers and
    // uncovers, 5 awash, 6 floods at times, 7 floats.
    [Test]
    [Arguments("OBSTRN", null, S57Color.Hazard)]
    [Arguments("OBSTRN", 1, S57Color.Structure)]
    [Arguments("OBSTRN", 2, S57Color.Structure)]
    [Arguments("OBSTRN", 3, S57Color.Hazard)]
    [Arguments("OBSTRN", 4, S57Color.Drying)]
    [Arguments("OBSTRN", 5, S57Color.Hazard)]
    [Arguments("OBSTRN", 6, S57Color.Hazard)]
    [Arguments("OBSTRN", 7, S57Color.Hazard)]
    [Arguments("WRECKS", null, S57Color.Hazard)]
    [Arguments("WRECKS", 2, S57Color.Structure)]
    [Arguments("WRECKS", 4, S57Color.Drying)]
    [Arguments("SLCONS", null, S57Color.Structure)]
    [Arguments("SLCONS", 2, S57Color.Structure)]
    [Arguments("SLCONS", 3, S57Color.Hazard)]
    [Arguments("SLCONS", 4, S57Color.Drying)]
    [Arguments("SLCONS", 5, S57Color.Hazard)]
    public async Task A_Wreck_An_Obstruction_And_A_Groyne_Look_As_They_Lie_To_The_Water_And_Have_An_Edge(string layer, int? waterLevel, S57Color color)
    {
        var tile = Area(new(), "DEPARE", Whole, ("DRVAL1", 30.0));
        var built = Build(Area(tile, layer, Rect(1000, 1000, 3000, 3000), Tags("WATLEV", waterLevel)));

        await Assert.That(ColorAt(built, 0.4, 0.6)).IsEqualTo(color);
        // All four sides, in dashes for what is not simply dry.
        await Assert.That(built.LineSegments.Count).IsEqualTo(4);
        await Assert.That(built.LineSegments.All(l => (l.Dash > 0) == (color != S57Color.Structure))).IsTrue();
        await Assert.That(built.LineSegments.Select(l => ColorOf(l.Color)).Distinct()).IsEquivalentTo(
            [layer == "SLCONS" || color == S57Color.Structure ? S57Color.StructureEdge : S57Color.HazardEdge]);
    }

    // A wreck on a shoal that dries is under it, but its edge is not.
    [Test]
    public async Task The_Edge_Of_A_Hazard_Is_Seen_On_Whatever_Hides_Its_Area()
    {
        foreach (string over in new[] { "LNDARE", "DEPARE" })
        {
            var tile = Area(Area(new(), over, Whole, ("DRVAL1", -1.0)), "WRECKS", Rect(1000, 1000, 3000, 3000));
            var built = Build(tile);
            await Assert.That(ColorAt(built, 0.4, 0.6)).IsNotEqualTo(S57Color.Hazard);
            await Assert.That(built.LineSegments.Count(l => l.Color == Colors[(byte)S57Color.HazardEdge])).IsEqualTo(4);
        }
    }

    // --- Lines -----------------------------------------------------------------------------------

    [Test]
    [Arguments("DEPCNT", null, S57Color.Contour, false)]
    [Arguments("COALNE", null, S57Color.Coast, false)]
    [Arguments("LNDARE", null, S57Color.Coast, false)]
    [Arguments("SLCONS", null, S57Color.StructureEdge, false)]
    [Arguments("SLCONS", 2, S57Color.StructureEdge, false)]
    [Arguments("SLCONS", 3, S57Color.StructureEdge, true)]
    [Arguments("SLCONS", 4, S57Color.StructureEdge, true)]
    [Arguments("OBSTRN", null, S57Color.HazardEdge, true)]
    [Arguments("OBSTRN", 2, S57Color.StructureEdge, false)]
    [Arguments("OBSTRN", 3, S57Color.HazardEdge, true)]
    [Arguments("MARCUL", 3, S57Color.StructureEdge, true)]
    [Arguments("BRIDGE", null, S57Color.StructureEdge, false)]
    [Arguments("CBLOHD", null, S57Color.StructureEdge, true)]
    [Arguments("PIPOHD", null, S57Color.StructureEdge, true)]
    [Arguments("FSHFAC", null, S57Color.StructureEdge, true)]
    [Arguments("MORFAC", null, S57Color.StructureEdge, false)]
    public async Task Each_Line_Has_Its_Colour_And_Dashes(string layer, int? waterLevel, S57Color color, bool isDashed)
    {
        var built = Build(new MvtWriter().Layer(layer, l => l.Line([[0, 100, 4000, 100]], Tags("WATLEV", waterLevel))));
        await Assert.That(built.LineSegments.Count).IsEqualTo(1);
        await Assert.That((ColorOf(built.LineSegments[0].Color), built.LineSegments[0].Dash > 0)).IsEqualTo((color, isDashed));
    }

    [Test]
    public async Task The_Coast_Is_The_Strongest_Line_And_On_Top()
    {
        var style = S57Style.Style;
        await Assert.That(style.LineWriteOrder.ToArray().Select(i => style.Rules[i]).First(rule => rule.Part != StylePart.Dot).Layer).IsEqualTo("COALNE");
        double contrast = Contrast(S57Color.Coast);
        foreach (var other in new[] { S57Color.Contour, S57Color.DredgedEdge, S57Color.UnsurveyedEdge, S57Color.Enlarged })
            await Assert.That(Contrast(other)).IsLessThan(contrast).Because($"{other}");
        static double Contrast(S57Color line) => ColorMath.Contrast(Colors[(byte)line], Colors[(byte)S57Color.Deep]);
    }

    [Test]
    [Arguments("BRIDGE")]
    [Arguments("FSHFAC")]
    [Arguments("MARCUL")]
    public async Task The_Water_Under_A_Bridge_Or_A_Fish_Trap_Is_Seen(string layer)
    {
        var built = Build(Area(Area(new(), "DEPARE", Whole, ("DRVAL1", 6.0)), layer, Rect(1000, 1000, 3000, 3000)));
        await Assert.That(ColorAt(built, 0.4, 0.6)).IsEqualTo(S57Color.Medium);
        await Assert.That(built.LineSegments.Count).IsEqualTo(4);
    }

    // An islet that is a point is a mark (S57MarkReader), not one of these.
    [Test]
    [Arguments("PILPNT", S57Color.StructureEdge)]
    [Arguments("MORFAC", S57Color.StructureEdge)]
    [Arguments("OFSPLF", S57Color.StructureEdge)]
    [Arguments("PYLONS", S57Color.StructureEdge)]
    [Arguments("SLCONS", S57Color.StructureEdge)]
    [Arguments("FSHFAC", S57Color.StructureEdge)]
    [Arguments("MARCUL", S57Color.StructureEdge)]
    public async Task What_Stands_In_The_Water_And_Is_A_Point_Is_A_Dot(string layer, S57Color color)
    {
        var tile = Area(new(), "DEPARE", Whole, ("DRVAL1", 20.0)).Layer(layer, l => l.Points([1024, 2048], ("WATLEV", 2)));
        foreach (int zoom in new[] { 9, 11, 16 })
        {
            var dot = Build(tile, zoom).LineSegments.Single();
            await Assert.That((dot.X0, dot.Y0, dot.X1, dot.Y1, dot.Dash)).IsEqualTo((0.25, 0.5, 0.25, 0.5, 0f));
            await Assert.That(ColorOf(dot.Color)).IsEqualTo(color);
            await Assert.That(dot.Width).IsGreaterThanOrEqualTo(3);
        }
    }

    [Test]
    public async Task A_Dot_Stands_Out_From_All_It_Can_Lie_On()
    {
        S57Color[] fills = [S57Color.Deep, S57Color.Medium, S57Color.Shallow, S57Color.VeryShallow, S57Color.Drying, S57Color.Unsurveyed];
        foreach (var palette in new[] { S57Style.LightPalette, S57Style.DarkPalette, S57Style.NightPalette, S57Style.HighContrastPalette })
        {
            foreach (var fill in fills)
            {
                foreach (var dot in new[] { S57Color.Coast, S57Color.StructureEdge })
                    await Assert.That(Contrast(palette[(byte)dot], palette[(byte)fill])).IsGreaterThan(2).Because($"{dot} {fill}");
            }
        }
    }

    [Test]
    public async Task Points_Areas_Of_Rules_And_Layers_Unknown_Draw_Nothing()
    {
        var tile = new MvtWriter()
            .Layer("BOYLAT", l => l.Points([100, 100]))
            .Layer("WRECKS", l => l.Points([100, 100]))
            .Layer("SOUNDG", l => l.Points([100, 100], ("DEPTH", 3.0)))
            .Layer("RESARE", l => l.Polygon([Whole]))
            .Layer("depare", l => l.Polygon([Whole], ("DRVAL1", 20.0)));
        await Assert.That(Build(tile).RecordBytes).IsEqualTo(0);
    }

    // --- The chart -------------------------------------------------------------------------------

    // Nothing else may go under or shine through.
    [Test]
    public async Task The_Chart_Is_Opaque_And_Coarser_Tiles_Fill_Its_Holes()
    {
        var chart = S57Style.Chart;
        foreach (var palette in new[] { chart.Light, chart.Dark, chart.HighContrast, chart.Night })
            await Assert.That(Enum.GetValues<S57Color>().All(c => palette[(byte)c].A == 255)).IsTrue();
        await Assert.That((chart.MayFade, chart.Missing, chart.DisplayTilePx)).IsEqualTo((false, MissingTile.Coarser, 256));
        await Assert.That(chart.Light.Packed.Length).IsEqualTo(Enum.GetValues<S57Color>().Length);
        await Assert.That(VectorStyles.Find("s57")).IsSameReferenceAs(chart);
    }

    [Test]
    public async Task Each_Depth_Is_Told_From_The_Next_And_The_Order_Is_The_Same_In_Brightness()
    {
        S57Color[] depths = [S57Color.Deep, S57Color.Medium, S57Color.Shallow, S57Color.VeryShallow];
        foreach (var (palette, deepIsBright) in new[] { (S57Style.LightPalette, true), (S57Style.DarkPalette, false), (S57Style.NightPalette, false), (S57Style.HighContrastPalette, true) })
        {
            foreach (var (deeper, shallower) in depths.Zip(depths.Skip(1)))
            {
                Rgba a = palette[(byte)deeper], b = palette[(byte)shallower];
                await Assert.That(Luminance(a) > Luminance(b)).IsEqualTo(deepIsBright);
                await Assert.That(Contrast(a, b)).IsGreaterThan(1.2).Because($"{deeper} {shallower}");
            }
        }
    }

    // For a screen in the sun the steps are wider, and what nobody knows the
    // depth of looks no deeper than the shallow water.
    [Test]
    public async Task High_Contrast_Has_Wide_Steps_Between_The_Depths()
    {
        S57Color[] depths = [S57Color.Deep, S57Color.Medium, S57Color.Shallow, S57Color.VeryShallow];
        var palette = S57Style.HighContrastPalette;
        foreach (var (deeper, shallower) in depths.Zip(depths.Skip(1)))
            await Assert.That(Contrast(palette[(byte)deeper], palette[(byte)shallower])).IsGreaterThanOrEqualTo(1.4).Because($"{deeper} {shallower}");
        await Assert.That(Luminance(palette[(byte)S57Color.Unsurveyed])).IsLessThanOrEqualTo(Luminance(palette[(byte)S57Color.Shallow]));
    }

    // Night's filter leaves brightness only: there what dries and the land go on
    // where the depths end, and a hazard is as bright as the shallowest water.
    [Test]
    public async Task By_Night_Land_Is_The_Brightest_And_No_Water_Looks_Like_It()
    {
        var night = S57Style.NightPalette;
        double Bright(S57Color c) => Luminance(night[(byte)c]);
        await Assert.That(Bright(S57Color.VeryShallow) < Bright(S57Color.Drying) && Bright(S57Color.Drying) < Bright(S57Color.Land)).IsTrue();
        await Assert.That(Bright(S57Color.Hazard)).IsGreaterThanOrEqualTo(Bright(S57Color.VeryShallow));
    }

    // A wreck or an obstruction, a lake or a river without a depth can lie over the shoal of another chart in
    // the tile: it must not look deeper than the shallowest water.
    [Test]
    public async Task What_Has_No_Depth_Looks_As_Shallow_As_The_Shallowest()
    {
        foreach (var (palette, deepIsBright) in new[] { (S57Style.LightPalette, true), (S57Style.DarkPalette, false), (S57Style.NightPalette, false), (S57Style.HighContrastPalette, true) })
        {
            double Bright(S57Color c) => Luminance(palette[(byte)c]);
            foreach (var unknown in new[] { S57Color.InlandWater, S57Color.Hazard })
                await Assert.That(deepIsBright ? Bright(unknown) <= Bright(S57Color.VeryShallow) : Bright(unknown) >= Bright(S57Color.VeryShallow)).IsTrue().Because($"{unknown}");
            // It lies over what is deeper than 1.8 m only.
            await Assert.That(deepIsBright ? Bright(S57Color.Unsurveyed) < Bright(S57Color.Shallow) : Bright(S57Color.Unsurveyed) > Bright(S57Color.Shallow)).IsTrue();
        }
    }

    [Test]
    public async Task The_Lines_Over_What_Is_Enlarged_Are_Seen_On_Everything()
    {
        S57Color[] fills = [S57Color.Deep, S57Color.Medium, S57Color.Shallow, S57Color.VeryShallow, S57Color.Drying, S57Color.Land,
            S57Color.Unsurveyed, S57Color.InlandWater, S57Color.Hazard, S57Color.Structure];
        foreach (var palette in new[] { S57Style.LightPalette, S57Style.DarkPalette, S57Style.NightPalette, S57Style.HighContrastPalette })
        {
            foreach (var fill in fills)
                await Assert.That(Contrast(palette[(byte)S57Color.Enlarged], palette[(byte)fill])).IsGreaterThan(1.5).Because($"{fill}");
        }
    }
}

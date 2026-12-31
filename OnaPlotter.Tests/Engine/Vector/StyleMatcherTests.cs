using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="StyleMatcher"/> with rules that take a range of numbers, as the
/// depth areas of a nautical chart are told apart by their least depth.
/// Texts are tested with <see cref="OsmBaseStyle"/>.
/// </summary>
public class StyleMatcherTests
{
    private static StyleRule Depths(StyleRange range, params StyleTag[] except) =>
        new("DEPARE", new("DRVAL1", [], except) { Range = range }, 0, 16, StylePart.Fill, 0);

    // Deep to shallow; what is unknown is shallow.
    private static readonly VectorStyle Style = new("depths",
    [
        Depths(new(9.1f, float.PositiveInfinity)),
        Depths(new(1.8f, 9.1f)),
        Depths(new(0, 1.8f, OrMissing: true)),
        Depths(new(float.NegativeInfinity, 0)),
    ]);

    /// <summary>The rule each of the areas is drawn by; null when none can
    /// match the layer.</summary>
    private static int[]? RulesOf(VectorStyle style, params (string Key, object Value)[][] areas)
    {
        byte[] tile = new MvtWriter().Layer("DEPARE", l =>
        {
            foreach (var tags in areas) l.Polygon([[0, 0, 9, 0, 9, 9]], tags);
        }).ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        var matcher = new StyleMatcher(style);
        if (!matcher.BindLayer(tile, index, 0, 12)) return null;
        var feature = new MvtFeatureBuffer();
        return [.. areas.Select((_, i) =>
        {
            MvtDecoding.Decode(tile, index, 0, i, feature);
            return matcher.Match(tile, index, feature);
        })];
    }

    public static IEnumerable<(object Value, int Rule)> Values() =>
    [
        (9.1, 0), (9.0999, 1), (1.8, 1), (1.7999, 2), (0.0, 2), (-0.0001, 3), (-3.5, 3),
        // The same steps as 32 bit numbers, which are a little off.
        (9.1f, 0), (1.8f, 1), (1.7999f, 2),
        // Whole numbers in each of the types a tile has for them.
        (10L, 0), (9UL, 1), (5, 1), (0L, 2), (-1, 3), (-1L, 3),
        // Written as text, as some converters do with every attribute.
        ("-1.5", 3), ("12", 0), ("9.1", 0),
        // No depth at all.
        ("x", 2), ("12 m", 2), ("", 2), ("NaN", 2), ("Infinity", 2), (true, 2), (double.NaN, 2), (double.PositiveInfinity, 2), (1e300, 2),
    ];

    [Test]
    [MethodDataSource(nameof(Values))]
    public async Task A_Number_Takes_The_Rule_Whose_Range_It_Is_In(object value, int rule) =>
        await Assert.That(RulesOf(Style, [("DRVAL1", value)])!).IsEquivalentTo([rule]);

    [Test]
    public async Task A_Missing_Number_Takes_The_Rule_That_Wants_It()
    {
        await Assert.That(RulesOf(Style, [("DRVAL2", 20.0)], [("DRVAL1", 20.0)])!.SequenceEqual([2, 0])).IsTrue();
        // Also where the layer has none anywhere.
        await Assert.That(RulesOf(Style, [("DRVAL2", 20.0)], [])!.SequenceEqual([2, 2])).IsTrue();
        await Assert.That(RulesOf(new("s", [Depths(new(0, 5))]), [("DRVAL2", 20.0)])).IsNull();
    }

    [Test]
    public async Task A_Value_Features_Share_Takes_Each_The_Same_Rule() =>
        await Assert.That(RulesOf(Style, [("DRVAL1", 5.0)], [("DRVAL1", 20.0)], [("DRVAL1", 5.0)])!.SequenceEqual([1, 0, 1])).IsTrue();

    // Every layer numbers its values anew.
    [Test]
    public async Task A_Layer_Is_Matched_By_Its_Own_Values()
    {
        byte[] tile = new MvtWriter()
            .Layer("DEPARE", l => l.Polygon([[0, 0, 9, 0, 9, 9]], ("DRVAL1", 20.0)))
            .Layer("DEPARE", l => l.Polygon([[0, 0, 9, 0, 9, 9]], ("DRVAL1", -1.0)))
            .ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        var matcher = new StyleMatcher(Style);
        var feature = new MvtFeatureBuffer();
        int RuleOf(int layer)
        {
            matcher.BindLayer(tile, index, layer, 12);
            MvtDecoding.Decode(tile, index, layer, 0, feature);
            return matcher.Match(tile, index, feature);
        }

        await Assert.That((RuleOf(0), RuleOf(1))).IsEqualTo((0, 3));
    }

    // A text is kept once, however many rules name it, and each rule has its own
    // exceptions.
    [Test]
    public async Task Rules_Share_Texts_And_Keep_Their_Own_Exceptions()
    {
        StyleRule Rule(string value, StyleTag except) => new("DEPARE", new("DRVAL1", [value], except), 0, 16, StylePart.Fill, 0);
        var style = new VectorStyle("s", [Rule("deep", new("QUAPOS", "doubtful")), Rule("deep", new("STATUS", "old"))]);

        await Assert.That(RulesOf(style, [("DRVAL1", "deep")], [("DRVAL1", "deep"), ("QUAPOS", "doubtful")],
            [("DRVAL1", "deep"), ("QUAPOS", "doubtful"), ("STATUS", "old")])!.SequenceEqual([0, 1, -1])).IsTrue();
    }

    [Test]
    public async Task A_Range_Goes_With_Texts_And_Exceptions()
    {
        var style = new VectorStyle("s",
        [
            new("DEPARE", new("DRVAL1", ["deep"], new StyleTag("QUAPOS", "doubtful")) { Range = new(9, 99) }, 0, 16, StylePart.Fill, 0),
        ]);
        await Assert.That(RulesOf(style, [("DRVAL1", "deep")], [("DRVAL1", 10L)], [("DRVAL1", "shoal")], [("DRVAL1", 1L)],
            [("DRVAL1", 10L), ("QUAPOS", "doubtful")])!.SequenceEqual([0, 0, -1, -1, -1])).IsTrue();
    }
}

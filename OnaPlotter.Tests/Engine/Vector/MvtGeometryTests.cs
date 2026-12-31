using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="MvtGeometry"/>: a feature's tags, points, parts and ring roles,
/// and the commands it refuses.
/// </summary>
public class MvtGeometryTests
{
    // y down, clockwise on screen.
    private static readonly int[] Clockwise = [0, 0, 10, 0, 10, 10, 0, 10];
    private static readonly int[] CounterClockwise = [0, 10, 10, 10, 10, 0, 0, 0];

    private const int MoveTo = 1, LineTo = 2, ClosePath = 7;

    private static uint C(int id, int count) => MvtWriter.Command(id, count);

    private static DecodeFailure Decode(byte[] tile, MvtFeatureBuffer into, int feature = 0)
    {
        var index = new MvtTileIndex();
        var failure = MvtReader.Index(tile, index);
        if (failure != DecodeFailure.None) throw new InvalidOperationException($"{failure}");
        return MvtDecoding.Decode(tile, index, 0, feature, into);
    }

    private static MvtFeatureBuffer Decoded(Action<MvtLayerWriter> write, uint version = 2, int feature = 0)
    {
        var buffer = new MvtFeatureBuffer();
        var failure = Decode(new MvtWriter().Layer("l", write, version).ToArray(), buffer, feature);
        return failure == DecodeFailure.None ? buffer : throw new InvalidOperationException($"{failure}");
    }

    private static DecodeFailure Refusal(MvtGeometryType type, params uint[] geometry) =>
        Decode(new MvtWriter().Layer("l", l => l.Feature(type, geometry)).ToArray(), new MvtFeatureBuffer());

    private static DecodeFailure Refusal(byte[] feature) =>
        Decode(new MvtWriter().Layer("l", l => l.Tag("k", "v").Message(feature)).ToArray(), new MvtFeatureBuffer());

    // The parts as "x,y x,y | x,y".
    private static string Parts(MvtFeatureBuffer f) => string.Join(" | ", Enumerable.Range(0, f.PartCount).Select(p =>
        string.Join(" ", f.Part(p).ToArray().Chunk(2).Select(c => $"{c[0]},{c[1]}"))));

    [Test]
    public async Task A_Feature_With_Or_Without_An_Id_Has_The_Tags_It_Was_Written_With()
    {
        byte[] tile = new MvtWriter().Layer("transportation", l => l
            .Line([[0, 0, 5, 5]], ("class", "motorway"), ("brunnel", "tunnel"))
            .Feature(MvtGeometryType.LineString, [C(MoveTo, 1), 0, 0, C(LineTo, 1), 2, 2], [("class", "minor")], id: ulong.MaxValue))
            .ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        var feature = new MvtFeatureBuffer();

        MvtDecoding.Decode(tile, index, 0, 0, feature);
        await Assert.That(string.Join(",", feature.Tags.ToArray())).IsEqualTo("0,0,1,1");
        await Assert.That(index.ValueEquals(tile, 0, feature.Tags[3], "tunnel")).IsTrue();

        MvtDecoding.Decode(tile, index, 0, 1, feature);
        await Assert.That(string.Join(",", feature.Tags.ToArray())).IsEqualTo("0,2");
    }

    [Test]
    public async Task Lines_And_Points_Keep_Their_Coordinates_Past_The_Tile_Edge()
    {
        int[][] lines = [[-64, 5, 4160, 5, 4160, -64], [7, 7, 9, 9]];
        var line = Decoded(l => l.Line(lines));
        await Assert.That(line.Type).IsEqualTo(MvtGeometryType.LineString);
        await Assert.That(Parts(line)).IsEqualTo("-64,5 4160,5 4160,-64 | 7,7 9,9");
        await Assert.That(line.PointCount).IsEqualTo(5);
        await Assert.That(line.PartIsExterior.ToArray()).DoesNotContain(true);

        var points = Decoded(l => l.Points([3, 4, -5, 6]));
        await Assert.That(points.Type).IsEqualTo(MvtGeometryType.Point);
        await Assert.That(Parts(points)).IsEqualTo("3,4 -5,6");
    }

    [Test]
    public async Task A_Clockwise_Square_Is_Exterior_And_Its_Reverse_Interior()
    {
        await Assert.That(MvtGeometry.ShoelaceTwiceArea(Clockwise)).IsEqualTo(200);
        await Assert.That(MvtGeometry.ShoelaceTwiceArea(CounterClockwise)).IsEqualTo(-200);
        await Assert.That(Decoded(l => l.Polygon([Clockwise])).PartIsExterior[0]).IsTrue();
        await Assert.That(Decoded(l => l.Polygon([CounterClockwise])).PartIsExterior[0]).IsFalse();
    }

    [Test]
    public async Task Winding_Tells_Holes_And_The_Polygons_Of_One_Feature_Apart()
    {
        int[] hole = [2, 8, 8, 8, 8, 2, 2, 2];
        int[] second = [20, 0, 30, 0, 30, 10, 20, 10];
        var feature = Decoded(l => l.Polygon([Clockwise, hole, second]));

        await Assert.That(Parts(feature)).IsEqualTo("0,0 10,0 10,10 0,10 | 2,8 8,8 8,2 2,2 | 20,0 30,0 30,10 20,10");
        await Assert.That(string.Join(",", feature.PartStarts.ToArray())).IsEqualTo("0,4,8");
        await Assert.That(string.Join(",", feature.PartIsExterior.ToArray())).IsEqualTo("True,False,True");
        await Assert.That(feature.WindingReliable).IsTrue();
    }

    [Test]
    public async Task A_Version_1_Layer_Does_Not_Tell_Ring_Roles()
    {
        await Assert.That(Decoded(l => l.Polygon([Clockwise]), version: 1).WindingReliable).IsFalse();
    }

    [Test]
    public async Task What_Cannot_Be_Drawn_Is_Dropped()
    {
        // Repeated points go, a ring's first point repeated at its end, rings
        // of two points and of no area, and a line that never moves.
        var rings = Decoded(l => l.Polygon(
            [[0, 0, 10, 0, 10, 0, 10, 10, 0, 10, 0, 0], [5, 5, 6, 6], [1, 1, 2, 2, 3, 3], [20, 20, 30, 20, 30, 30]]));
        await Assert.That(Parts(rings)).IsEqualTo("0,0 10,0 10,10 0,10 | 20,20 30,20 30,30");
        await Assert.That(string.Join(",", rings.PartIsExterior.ToArray())).IsEqualTo("True,True");

        var lines = Decoded(l => l.Line([[4, 4, 4, 4], [1, 1, 1, 1, 2, 2]]));
        await Assert.That(Parts(lines)).IsEqualTo("1,1 2,2");
        await Assert.That(Parts(Decoded(l => l.Line([[1, 1, 2, 2], [4, 4, 4, 4]])))).IsEqualTo("1,1 2,2");

        await Assert.That(Decoded(l => l.Polygon([[5, 5, 6, 6]])).PartCount).IsEqualTo(0);
        await Assert.That(Decoded(l => l.Feature(MvtGeometryType.Polygon, [])).PartCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_Line_May_Have_Its_Points_In_Several_Commands()
    {
        var line = Decoded(l => l.Feature(MvtGeometryType.LineString, [C(MoveTo, 1), 0, 0, C(LineTo, 1), 2, 2, C(LineTo, 1), 2, 2]));
        await Assert.That(Parts(line)).IsEqualTo("0,0 1,1 2,2");
    }

    [Test]
    public async Task The_Area_Of_The_Largest_Rings_Keeps_Its_Sign()
    {
        const int far = int.MaxValue;
        // Twice their area is 2^65, past a long.
        await Assert.That(MvtGeometry.ShoelaceTwiceArea([-far, -far, far, -far, far, far, -far, far])).IsEqualTo(long.MaxValue);
        await Assert.That(MvtGeometry.ShoelaceTwiceArea([-far, far, far, far, far, -far, -far, -far])).IsEqualTo(long.MinValue);
        // A sliver along the diagonal: large products, a small sum.
        await Assert.That(MvtGeometry.ShoelaceTwiceArea([-far, -far, far, far, far - 1, far])).IsEqualTo(2L * far);
        await Assert.That(MvtGeometry.ShoelaceTwiceArea([])).IsEqualTo(0);
        // A diamond, one coordinate of each corner 0; and a square whose sides
        // end in zeros.
        await Assert.That(MvtGeometry.ShoelaceTwiceArea([far, 0, 0, far, -far, 0, 0, -far])).IsEqualTo(long.MaxValue);
        const int round = far & ~4095, past = -(round + 1);
        await Assert.That(MvtGeometry.ShoelaceTwiceArea([past, past, round, past, round, round, past, round])).IsEqualTo(long.MaxValue);
    }

    // Thin rectangles wound round many times: the coordinates of one direction
    // alone are large, and together the terms pass a long.
    [Test]
    public async Task The_Area_Of_A_Ring_Large_In_One_Direction_Stays_At_Its_End()
    {
        const int far = int.MaxValue, thin = 1 << 19;
        static int[] Wound(params int[] ring) => [.. Enumerable.Repeat(ring, 5000).SelectMany(r => r)];

        await Assert.That(MvtGeometry.ShoelaceTwiceArea(Wound(0, 0, far, 0, far, thin, 0, thin))).IsEqualTo(long.MaxValue);
        await Assert.That(MvtGeometry.ShoelaceTwiceArea(Wound(0, 0, 0, far, thin, far, thin, 0))).IsEqualTo(long.MinValue);
    }

    // Up to 2^20 the sum is taken in 64 bits, past it in 128: both are the same
    // figure.
    [Test]
    [Arguments((1 << 20) - 1)]
    [Arguments(1 << 20)]
    [Arguments((1 << 20) + 1)]
    public async Task The_Area_Is_The_Same_On_Either_Side_Of_The_Wide_Sum(int far)
    {
        // A square's is 8 half sides squared.
        await Assert.That(MvtGeometry.ShoelaceTwiceArea([-far, -far, far, -far, far, far, -far, far])).IsEqualTo(8L * far * far);
        await Assert.That(MvtGeometry.ShoelaceTwiceArea([-far, far, far, far, far, -far, -far, -far])).IsEqualTo(-8L * far * far);
    }

    [Test]
    public async Task A_Ring_Keeps_Its_Area()
    {
        var polygon = Decoded(l => l.Polygon([Clockwise, CounterClockwise]));
        await Assert.That(string.Join(",", polygon.PartTwiceArea.ToArray())).IsEqualTo("200,-200");
        var line = Decoded(l => l.Line([Clockwise]));
        await Assert.That(line.PartTwiceArea[0]).IsEqualTo(0);
    }

    [Test]
    public async Task A_Type_Nothing_Knows_Has_No_Geometry()
    {
        foreach (var type in new[] { MvtGeometryType.Unknown, (MvtGeometryType)9 })
        {
            var feature = Decoded(l => l.Feature(type, [1234567], [("class", "x")]));
            await Assert.That(feature.Type).IsEqualTo(MvtGeometryType.Unknown);
            await Assert.That(feature.PointCount).IsEqualTo(0);
            await Assert.That(feature.Tags.Length).IsEqualTo(2);
        }
    }

    public static IEnumerable<Func<(string What, MvtGeometryType Type, uint[] Geometry)>> BadCommands()
    {
        const MvtGeometryType point = MvtGeometryType.Point, line = MvtGeometryType.LineString, polygon = MvtGeometryType.Polygon;
        uint big = MvtWriter.Zigzag(int.MaxValue);
        yield return () => ("a line without its MoveTo", line, [C(LineTo, 1), 2, 2]);
        yield return () => ("a ring without its MoveTo", polygon, [C(LineTo, 2), 2, 2, 2, 2, C(ClosePath, 1)]);
        yield return () => ("ClosePath before a LineTo", polygon, [C(MoveTo, 1), 0, 0, C(ClosePath, 1)]);
        yield return () => ("ClosePath first", polygon, [C(ClosePath, 1)]);
        yield return () => ("ClosePath twice", polygon, [C(MoveTo, 1), 0, 0, C(LineTo, 2), 2, 2, 2, 0, C(ClosePath, 2)]);
        yield return () => ("a ring left open", polygon, [C(MoveTo, 1), 0, 0, C(LineTo, 2), 2, 2, 2, 0]);
        yield return () => ("a ring left for the next", polygon, [C(MoveTo, 1), 0, 0, C(LineTo, 2), 2, 2, 2, 0, C(MoveTo, 1), 0, 0]);
        yield return () => ("ClosePath in a line", line, [C(MoveTo, 1), 0, 0, C(LineTo, 1), 2, 2, C(ClosePath, 1)]);
        yield return () => ("a MoveTo of two points in a line", line, [C(MoveTo, 2), 0, 0, 2, 2]);
        yield return () => ("a MoveTo of two points in a ring", polygon, [C(MoveTo, 2), 0, 0, 2, 2]);
        yield return () => ("a line of a MoveTo alone", line, [C(MoveTo, 1), 0, 0]);
        yield return () => ("two MoveTos in a row", line, [C(MoveTo, 1), 0, 0, C(MoveTo, 1), 0, 0, C(LineTo, 1), 2, 2]);
        yield return () => ("LineTo in points", point, [C(MoveTo, 1), 0, 0, C(LineTo, 1), 2, 2]);
        yield return () => ("points in two commands", point, [C(MoveTo, 1), 0, 0, C(MoveTo, 1), 0, 0]);
        yield return () => ("a count of 0", line, [C(MoveTo, 0)]);
        yield return () => ("a LineTo of no points", line, [C(MoveTo, 1), 0, 0, C(LineTo, 0), C(LineTo, 1), 2, 2]);
        yield return () => ("command 3", line, [C(3, 1), 0, 0]);
        yield return () => ("a coordinate past 32 bits", line, [C(MoveTo, 1), big, 0, C(LineTo, 1), 2, 0]);
        yield return () => ("a coordinate past 32 bits south", line, [C(MoveTo, 1), 0, big, C(LineTo, 1), 0, 2]);
    }

    [Test]
    [MethodDataSource(nameof(BadCommands))]
    public async Task Commands_That_Are_Not_The_Types_Are_Refused(string what, MvtGeometryType type, uint[] geometry) =>
        await Assert.That(Refusal(type, geometry)).IsEqualTo(DecodeFailure.BadGeometry).Because(what);

    public static IEnumerable<Func<(string What, byte[] Feature, DecodeFailure Expected)>> BadFeatures()
    {
        const ulong past32 = 1UL << 33;
        byte[] geometry = new ProtoWriter().Varint(3, 2).Packed(4, [C(MoveTo, 1), 0, 0, C(LineTo, 1), 2, 2]).ToArray();
        yield return () => ("an odd number of tags", new ProtoWriter().Packed(2, [0]).ToArray(), DecodeFailure.BadTags);
        yield return () => ("a key past the table", new ProtoWriter().Packed(2, [1, 0]).ToArray(), DecodeFailure.BadTags);
        yield return () => ("a value past the table", new ProtoWriter().Packed(2, [0, 1]).ToArray(), DecodeFailure.BadTags);
        yield return () => ("tags in two pieces", new ProtoWriter().Packed(2, [0, 0]).Packed(2, [0, 0]).ToArray(), DecodeFailure.BadTags);
        yield return () => ("a key cut short", new ProtoWriter().Bytes(2, [0x80]).ToArray(), DecodeFailure.Truncated);
        yield return () => ("a value cut short", new ProtoWriter().Bytes(2, [0, 0x80]).ToArray(), DecodeFailure.Truncated);
        yield return () => ("tags one by one", new ProtoWriter().Varint(2, 0).Varint(2, 0).ToArray(), DecodeFailure.BadWireType);
        yield return () => ("geometry one by one", new ProtoWriter().Varint(3, 1).Varint(4, 9).ToArray(), DecodeFailure.BadWireType);
        yield return () => ("more tags than a table has keys", new ProtoWriter()
            .Bytes(2, new byte[2 * DecodeLimits.MaxTableEntries + 2]).ToArray(), DecodeFailure.BadTags);
        yield return () => ("geometry in two pieces", [.. geometry, .. geometry], DecodeFailure.BadGeometry);
        yield return () => ("a command past 32 bits", new ProtoWriter().Varint(3, 2)
            .Bytes(4, new ProtoWriter().Varint(past32 | 9).ToArray()).ToArray(), DecodeFailure.BadGeometry);
        yield return () => ("a delta past 32 bits", new ProtoWriter().Varint(3, 2)
            .Bytes(4, new ProtoWriter().Varint(9).Varint(past32).Varint(0).ToArray()).ToArray(), DecodeFailure.BadGeometry);
        yield return () => ("a command cut short", new ProtoWriter().Varint(3, 2).Bytes(4, [0x80]).ToArray(), DecodeFailure.Truncated);
        yield return () => ("a delta cut short", new ProtoWriter().Varint(3, 2).Bytes(4, [9, 0, 0x80]).ToArray(), DecodeFailure.Truncated);
        yield return () => ("a first delta cut short", new ProtoWriter().Varint(3, 1).Bytes(4, [9, 0x80, 0x80]).ToArray(), DecodeFailure.Truncated);
        yield return () => ("more points than bytes", new ProtoWriter().Varint(3, 2)
            .Packed(4, [C(MoveTo, 1), 0, 0, C(LineTo, 100), 2, 2]).ToArray(), DecodeFailure.Truncated);
        yield return () => ("more than 250 000 points", new ProtoWriter().Varint(3, 1)
            .Packed(4, [C(MoveTo, DecodeLimits.MaxFeaturePoints + 1), 0, 0]).ToArray(), DecodeFailure.FeatureTooLarge);
        yield return () => ("more points than are left of the 250 000", new ProtoWriter().Varint(3, 2)
            .Packed(4, [C(MoveTo, 1), 0, 0, C(LineTo, 2), 2, 2, 2, 2, C(LineTo, DecodeLimits.MaxFeaturePoints - 2), 2, 2]).ToArray(),
            DecodeFailure.FeatureTooLarge);
        // One of the two deltas is past them, the other 0.
        yield return () => ("a delta just past 32 bits", new ProtoWriter().Varint(3, 2)
            .Bytes(4, new ProtoWriter().Varint(9).Varint(uint.MaxValue).Varint(0).Varint(10).Varint((1UL << 32) + 20).Varint(0).ToArray())
            .ToArray(), DecodeFailure.BadGeometry);
        yield return () => ("an id that is text", new ProtoWriter().Text(1, "x").ToArray(), DecodeFailure.BadWireType);
        yield return () => ("a type that is text", new ProtoWriter().Text(3, "x").ToArray(), DecodeFailure.BadWireType);
    }

    [Test]
    [MethodDataSource(nameof(BadFeatures))]
    public async Task A_Damaged_Feature_Is_Refused(string what, byte[] feature, DecodeFailure expected) =>
        await Assert.That(Refusal(feature)).IsEqualTo(expected).Because(what);

    // Reads the tags of a feature of a layer with one key, which is wanted.
    private static (bool Read, int Value) SomeTags(byte[] feature)
    {
        byte[] tile = new MvtWriter().Layer("l", l => l.Tag("k", "v").Message(feature)).ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        Span<int> values = stackalloc int[1];
        bool read = MvtGeometry.DecodeSomeTags(tile, index, 0, 0, [0], values, new MvtFeatureBuffer());
        return (read, values[0]);
    }

    private static byte[] Tags(params byte[] tags) => new ProtoWriter().Bytes(2, tags).Varint(3, 1).ToArray();

    [Test]
    public async Task Some_Tags_Are_Read_Also_Past_A_Field_Nothing_Knows()
    {
        await Assert.That(SomeTags(Tags(0, 0))).IsEqualTo((true, 0));
        // A number of as many bytes as any table needs.
        await Assert.That(SomeTags(Tags(0x80, 0x80, 0x80, 0x00, 0x00))).IsEqualTo((true, 0));
        await Assert.That(SomeTags(new ProtoWriter().Varint(9, 1).Packed(2, [0u, 0]).Varint(3, 1).ToArray()))
            .IsEqualTo((true, 0));
    }

    public static IEnumerable<Func<(string What, byte[] Feature)>> BadTags()
    {
        yield return () => ("a number of a byte more", Tags(0x80, 0x80, 0x80, 0x80, 0x00, 0x00));
        yield return () => ("a key past the table", Tags(1, 0));
        yield return () => ("a value past the table", Tags(0, 1));
        yield return () => ("a key without a value", Tags(0));
        yield return () => ("a number cut short", Tags(0, 0, 0x80));
        yield return () => ("a type nothing knows", new ProtoWriter().Varint(3, 9).ToArray());
        yield return () => ("a field cut short", new ProtoWriter().Varint(3, 1).Key(2, 2).Varint(1).ToArray());
    }

    [Test]
    [MethodDataSource(nameof(BadTags))]
    public async Task Some_Tags_That_Do_Not_Read_Are_Told(string what, byte[] feature) =>
        await Assert.That(SomeTags(feature).Read).IsFalse().Because(what);

    [Test]
    public async Task The_Whole_Range_Of_A_Delta_Reads()
    {
        var point = Decoded(l => l.Feature(MvtGeometryType.Point, [C(MoveTo, 1), uint.MaxValue, 0]));

        await Assert.That(Parts(point)).IsEqualTo($"{int.MinValue},0");
    }

    [Test]
    public async Task A_Buffer_Is_Empty_After_A_Failure()
    {
        byte[] tile = new MvtWriter().Layer("l", l => l
            .Feature(MvtGeometryType.Polygon, MvtLayerWriter.Commands([Clockwise], close: true), [("class", "x")], id: 7)
            .Feature(MvtGeometryType.LineString, [C(MoveTo, 1), 0, 0, C(ClosePath, 1)], [("class", "x")], id: 8)).ToArray();
        var buffer = new MvtFeatureBuffer();
        await Assert.That(Decode(tile, buffer)).IsEqualTo(DecodeFailure.None);
        await Assert.That(Decode(tile, buffer, feature: 1)).IsEqualTo(DecodeFailure.BadGeometry);
        await Assert.That(buffer is { Type: MvtGeometryType.Unknown, PointCount: 0, PartCount: 0 }).IsTrue();
        await Assert.That(buffer.Tags.Length).IsEqualTo(0);

        // Refused in its tags, after its type was read.
        await Assert.That(Decode(new MvtWriter().Layer("l", l => l
            .Message(new ProtoWriter().Packed(2, [1u, 0]).Varint(3, 1).ToArray())).ToArray(), buffer)).IsEqualTo(DecodeFailure.BadTags);
        await Assert.That(buffer.Type).IsEqualTo(MvtGeometryType.Unknown);
    }
}

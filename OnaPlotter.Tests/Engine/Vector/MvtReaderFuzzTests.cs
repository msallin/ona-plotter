using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// Sound tiles with bytes flipped, cut, repeated and inserted: the reader
/// decodes what it can and names a failure for the rest, and never throws.
/// What does decode keeps the buffer's promises. <c>ONA_FUZZ_SEEDS</c> sets
/// the number of seeds.
/// </summary>
public class MvtReaderFuzzTests
{
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;

    [Test]
    public async Task Damaged_Tiles_Fail_By_Value()
    {
        var reached = new HashSet<DecodeFailure>();
        var index = new MvtTileIndex();
        var feature = new MvtFeatureBuffer();
        for (int run = 0; run < Runs; run++)
        {
            int seed = 0x3F70_0000 + run;
            var rng = new Random(seed);
            byte[] sound = Tile(rng);
            // Twenty wounds of one tile cost less than twenty tiles.
            for (int i = 0; i < 20; i++)
            {
                byte[] tile = i == 0 ? sound : Damage(rng, sound);
                string? wrong;
                try { wrong = Read(tile, index, feature, reached, isSound: i == 0); }
                catch (Exception ex) { wrong = ex.ToString(); }
                if (wrong is not null) Assert.Fail($"seed {seed}, tile {i}: {wrong}\n{Convert.ToHexString(tile)}");
            }
        }
        DecodeFailure[] expected =
        [
            DecodeFailure.None, DecodeFailure.Truncated, DecodeFailure.BadWireType, DecodeFailure.TooDeep,
            DecodeFailure.BadExtent, DecodeFailure.BadVersion, DecodeFailure.BadTags, DecodeFailure.BadGeometry,
        ];
        await Assert.That(string.Join(", ", expected.Except(reached))).IsEqualTo("");
    }

    // What is wrong with how the tile reads, or null.
    private static string? Read(byte[] tile, MvtTileIndex index, MvtFeatureBuffer feature, HashSet<DecodeFailure> reached, bool isSound)
    {
        var failure = MvtReader.Index(tile, index);
        reached.Add(failure);
        if (isSound && failure != DecodeFailure.None) return $"a sound tile: {failure}";
        for (int layer = 0; layer < index.LayerCount; layer++)
        {
            var at = index.Layer(layer);
            index.KeyIndex(tile, layer, "class");
            for (int v = 0; v < at.ValueCount; v++) index.ValueEquals(tile, layer, v, "tunnel");
            for (int f = 0; f < at.FeatureCount; f++)
            {
                failure = MvtDecoding.Decode(tile, index, layer, f, feature);
                reached.Add(failure);
                if (isSound && failure != DecodeFailure.None) return $"a sound feature: {failure}";
                if (feature.Tags.Length % 2 != 0) return "odd tags";
                for (int t = 0; t < feature.Tags.Length; t += 2)
                {
                    if (feature.Tags[t] >= at.KeyCount || feature.Tags[t + 1] >= at.ValueCount) return "tags past the tables";
                }
                int least = feature.Type switch { MvtGeometryType.Polygon => 3, MvtGeometryType.LineString => 2, _ => 1 };
                for (int p = 0; p < feature.PartCount; p++)
                {
                    int points = feature.Part(p).Length / 2;
                    if (points < least) return $"a {feature.Type} part of {points} points";
                    if (feature.PartIsExterior[p] && MvtGeometry.ShoelaceTwiceArea(feature.Part(p)) <= 0) return "an exterior ring of negative area";
                }
            }
        }
        return null;
    }

    private static byte[] Tile(Random rng)
    {
        var writer = new MvtWriter();
        for (int layers = rng.Next(1, 4); layers > 0; layers--)
        {
            writer.Layer("layer", l =>
            {
                for (int features = rng.Next(1, 6); features > 0; features--)
                {
                    int[][] parts = [.. Enumerable.Range(0, rng.Next(1, 4)).Select(_ => Part(rng))];
                    (string, object)[] tags = [("class", $"c{rng.Next(3)}"), ("rank", (long)rng.Next(5)), ("ratio", rng.NextDouble())];
                    if (rng.Next(3) == 0) l.Line(parts, tags);
                    else if (rng.Next(3) == 0) l.Points(parts[0], tags);
                    else l.Polygon(parts, tags);
                }
            }, version: (uint)rng.Next(1, 3));
        }
        return writer.ToArray();
    }

    private static int[] Part(Random rng) => [.. Enumerable.Range(0, 2 * rng.Next(2, 9)).Select(_ => rng.Next(-64, 4160))];

    internal static byte[] Damage(Random rng, byte[] sound)
    {
        var bytes = sound.ToList();
        for (int wounds = rng.Next(1, 4); wounds > 0 && bytes.Count > 0; wounds--)
        {
            int at = rng.Next(bytes.Count);
            switch (rng.Next(5))
            {
                case 0: bytes[at] = (byte)rng.Next(256); break;
                case 1: bytes[at] ^= (byte)(1 << rng.Next(8)); break;
                case 2: bytes.RemoveRange(at, Math.Min(rng.Next(1, 9), bytes.Count - at)); break;
                case 3: bytes.InsertRange(at, Enumerable.Range(0, rng.Next(1, 12)).Select(_ => (byte)rng.Next(256))); break;
                default: bytes.InsertRange(at, bytes.GetRange(at, Math.Min(rng.Next(1, 20), bytes.Count - at))); break;
            }
        }
        return [.. bytes];
    }
}

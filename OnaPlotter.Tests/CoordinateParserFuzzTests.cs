using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Any position, written in any format and by any hand, is read as
/// the place it is or refused, never as another one.</summary>
public class CoordinateParserFuzzTests
{
    private static readonly int s_seeds =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int n) ? n : 300;

    // Half of the smallest unit each format shows, in degrees.
    private static double Resolution(CoordinateFormat format) => format switch
    {
        CoordinateFormat.Dd => 0.5e-5,
        CoordinateFormat.Ddm => 0.5e-3 / 60,
        _ => 0.05 / 3600,
    } + 1e-9;

    [Test]
    public async Task What_Is_Written_Is_Read_Back()
    {
        for (int seed = 0; seed < s_seeds; seed++)
        {
            var random = new Random(seed);
            double lat = random.NextDouble() * 180 - 90, lon = random.NextDouble() * 360 - 180;
            var (latFormat, lonFormat) = (Format(random), Format(random));
            string latText = Rewrite(random, CoordinateText.Lat(lat, latFormat));
            string lonText = Rewrite(random, CoordinateText.Lon(lon, lonFormat));
            string[] separators = [" ", ", ", "; ", " / "];
            string pair = latText + separators[random.Next(separators.Length)] + lonText;

            bool isRead = CoordinateParser.TryParse(latText, CoordinateAxis.Latitude, out double lat1, out _)
                & CoordinateParser.TryParse(lonText, CoordinateAxis.Longitude, out double lon1, out _)
                & CoordinateParser.TryParsePair(pair, out double lat2, out double lon2, out var error);

            await Assert.That(isRead).IsTrue().Because($"seed {seed}: {pair}: {error}");
            await Assert.That(Math.Max(Math.Abs(lat1 - lat), Math.Abs(lat2 - lat))).IsLessThan(Resolution(latFormat))
                .Because($"seed {seed}: {pair}");
            await Assert.That(Math.Max(Math.Abs(lon1 - lon), Math.Abs(lon2 - lon))).IsLessThan(Resolution(lonFormat))
                .Because($"seed {seed}: {pair}");
        }
    }

    [Test]
    public async Task Any_Text_Is_Refused_Or_A_Place_On_The_Chart()
    {
        const string alphabet = "0123456789 0123456789 .,;:/+-°'\"NSEWO·−′″xé\t";
        for (int seed = 0; seed < s_seeds * 10; seed++)
        {
            var random = new Random(seed);
            string text = string.Create(random.Next(1, 24), random,
                (span, r) => { foreach (ref char c in span) c = alphabet[r.Next(alphabet.Length)]; });

            bool isLat = CoordinateParser.TryParse(text, CoordinateAxis.Latitude, out double lat, out var latError);
            bool isLon = CoordinateParser.TryParse(text, CoordinateAxis.Longitude, out double lon, out var lonError);
            bool isPair = CoordinateParser.TryParsePair(text, out double pairLat, out double pairLon, out var pairError);

            await Assert.That((isLat, isLon, isPair)).IsEqualTo(
                (latError == CoordinateError.None, lonError == CoordinateError.None, pairError == CoordinateError.None))
                .Because($"seed {seed}: {text}");
            await Assert.That(Math.Max(Math.Abs(lat), Math.Abs(pairLat)) <= 90 && Math.Max(Math.Abs(lon), Math.Abs(pairLon)) <= 180)
                .IsTrue().Because($"seed {seed}: {text}");
            // One text is never both one coordinate and a pair.
            await Assert.That((isLat || isLon) && isPair).IsFalse().Because($"seed {seed}: {text}");
        }
    }

    private static CoordinateFormat Format(Random random) => CoordinateFormats.All[random.Next(CoordinateFormats.All.Count)];

    // The same coordinate as another hand would write it.
    private static string Rewrite(Random random, string text)
    {
        if (random.Next(2) == 0) text = text[^1] + (random.Next(2) == 0 ? " " : "") + text[..^1];
        if (random.Next(3) == 0) text = text.Replace('°', ' ').Replace('\'', ' ').Replace("\"", "");
        else if (random.Next(3) == 0) text = text.Replace("°", "° ").Replace("'", "′ ").Replace('"', '″');
        if (random.Next(3) == 0) text = text.ToLowerInvariant();
        return text.Trim();
    }
}

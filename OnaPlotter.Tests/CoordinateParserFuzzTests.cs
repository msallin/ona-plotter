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

    /// <summary>Two halves, each in a notation of its own, joined as people
    /// join them. The numbers are small and round, so that many texts have a
    /// second reading: those must be refused, not read as another place.</summary>
    [Test]
    public async Task A_Pair_Of_Mixed_Notations_Is_The_Position_It_Was_Written_From_Or_Is_Refused()
    {
        string[] separators = [" ", " ", ",", ", ", " , ", ";", "; ", "/", " / ", "\t", "-", ""];
        int read = 0, ambiguous = 0, texts = s_seeds * 100;
        for (int seed = 0; seed < texts; seed++)
        {
            var random = new Random(seed);
            var lat = Half(random, 90, 'N', 'S');
            var lon = Half(random, 180, 'E', 'W');
            var (first, second) = lat.HasLetter && lon.HasLetter && random.Next(3) == 0 ? (lon, lat) : (lat, lon);
            string separator = separators[random.Next(separators.Length)];
            // Digits run into digits are another number, in no notation.
            if (separator == "" && char.IsAsciiDigit(first.Text[^1]) && char.IsAsciiDigit(second.Text[0])) separator = " ";
            string text = first.Text + separator + second.Text;

            if (!CoordinateParser.TryParsePair(text, out double readLat, out double readLon, out var error))
            {
                if (error == CoordinateError.Ambiguous) ambiguous++;
                continue;
            }
            read++;
            await Assert.That(Math.Abs(readLat - lat.Value) + Math.Abs(readLon - lon.Value)).IsLessThan(1e-9)
                .Because($"seed {seed}: \"{text}\" was written from {lat.Value} {lon.Value} and read as {readLat} {readLon}");
        }
        // Neither everything nor nothing is refused.
        await Assert.That(read).IsGreaterThan(texts / 4);
        await Assert.That(ambiguous).IsGreaterThan(texts / 100);
    }

    // One coordinate, and the value it was written from.
    private static (string Text, double Value, bool HasLetter) Half(Random random, int limit, char positive, char negative)
    {
        int parts = random.Next(1, 4);
        int degrees = random.Next(random.Next(3) == 0 ? limit : 12), minutes = random.Next(60), seconds = random.Next(60);
        int digits = random.Next(parts == 3 ? 2 : 5);
        int fraction = random.Next((int)Math.Pow(10, digits));
        double unit = parts switch { 1 => 1, 2 => 60, _ => 3600 };
        double value = degrees + (parts > 1 ? minutes / 60.0 : 0) + (parts > 2 ? seconds / 3600.0 : 0)
            + fraction / Math.Pow(10, digits) / unit;

        string point = digits == 0 ? "" : random.Next(5) switch { 0 or 1 => ",", 2 => "·", _ => "." };
        string decimals = digits == 0 ? "" : fraction.ToString().PadLeft(digits, '0');
        int[] numbers = [degrees, minutes, seconds];
        string text = "";
        int style = random.Next(6);
        for (int i = 0; i < parts; i++)
        {
            bool isLast = i == parts - 1;
            string number = i == 0 && random.Next(4) > 0 ? numbers[i].ToString() : numbers[i].ToString("00");
            string tail = isLast ? point + decimals : "";
            string mark = "°'\""[i].ToString();
            text += style switch
            {
                0 => number + tail + mark,
                1 => number + mark + tail, // 38'.25
                2 => number + tail + mark + (isLast ? "" : " "),
                3 => number + tail + (isLast ? "" : "-"),
                _ => number + tail + (isLast ? "" : " "),
            };
        }
        bool isNegative = random.Next(2) == 0;
        if (isNegative) value = -value;
        char letter = isNegative ? negative : positive;
        return random.Next(4) switch
        {
            0 => (text + letter, value, true),
            1 => (letter + " " + text, value, true),
            _ => ((isNegative ? "-" : "") + text, value, false),
        };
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

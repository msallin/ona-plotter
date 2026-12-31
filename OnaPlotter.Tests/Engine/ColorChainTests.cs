using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ColorChain"/> against the CSS filter chain it stands for: on
/// a reference pixel set (an 18-step cube and chart colours) the stages as
/// the renderer runs them (float32, each clamped) match a CSS evaluator
/// that clamps after every function, as Filter Effects 1 does, for the
/// chart filter over its slider range, by day, at night and with the night
/// wash;
/// they match what Chromium's filter functions did to a 16-step cube
/// (<c>fixtures/css-filter</c>, <c>OnaPlotter.UiTests/css-filter-oracle.mjs</c>)
/// within its 8-bit rounding, where one folded matrix misses by far; and
/// the night chain alone is one matrix.
/// </summary>
public class ColorChainTests
{
    // Within 0.05 of one 8-bit step: float32 narrowing, nothing more.
    private const double Tolerance = 0.05 / 255;

    private enum Fn { Contrast, Saturate, Brightness, Sepia, HueRotate, Wash }

    private static readonly (Fn Fn, double Amount)[] Night =
        [(Fn.Brightness, 0.35), (Fn.Sepia, 1), (Fn.HueRotate, -30), (Fn.Saturate, 3)];

    // app.css's #b05a40 multiplied in (it takes no amount), then the night.
    private static readonly (Fn Fn, double Amount)[] WashedNight = [(Fn.Wash, 0), .. Night];

    // Paper, land, shallow and deep water, ink, a red light, a green buoy,
    // a magenta caution line, as raster charts print them; and the cube.
    private static readonly double[][] ChartColors =
    [
        [0.98, 0.97, 0.92], [0.96, 0.89, 0.67], [0.67, 0.84, 0.94], [0.84, 0.93, 0.98],
        [0.05, 0.05, 0.08], [0.89, 0.10, 0.11], [0.10, 0.60, 0.25], [0.80, 0.20, 0.75],
    ];

    private static IEnumerable<double[]> Pixels()
    {
        foreach (var c in ChartColors) yield return c;
        for (int r = 0; r <= 255; r += 15)
            for (int g = 0; g <= 255; g += 15)
                for (int b = 0; b <= 255; b += 15)
                    yield return [r / 255.0, g / 255.0, b / 255.0];
    }

    // --- The CSS side: each function, then the clamp -----------------------------------------

    private static double[] Css((Fn Fn, double Amount)[] chain, double[] rgb)
    {
        var c = (double[])rgb.Clone();
        foreach (var (fn, a) in chain)
        {
            c = fn switch
            {
                Fn.Brightness => [c[0] * a, c[1] * a, c[2] * a],
                Fn.Wash => [c[0] * 176 / 255, c[1] * 90 / 255, c[2] * 64 / 255],
                Fn.Contrast => [(c[0] - 0.5) * a + 0.5, (c[1] - 0.5) * a + 0.5, (c[2] - 0.5) * a + 0.5],
                Fn.Saturate => Mul([
                    0.213 + 0.787 * a, 0.715 - 0.715 * a, 0.072 - 0.072 * a,
                    0.213 - 0.213 * a, 0.715 + 0.285 * a, 0.072 - 0.072 * a,
                    0.213 - 0.213 * a, 0.715 - 0.715 * a, 0.072 + 0.928 * a], c),
                Fn.Sepia => Mul([
                    0.393 + 0.607 * (1 - a), 0.769 - 0.769 * (1 - a), 0.189 - 0.189 * (1 - a),
                    0.349 - 0.349 * (1 - a), 0.686 + 0.314 * (1 - a), 0.168 - 0.168 * (1 - a),
                    0.272 - 0.272 * (1 - a), 0.534 - 0.534 * (1 - a), 0.131 + 0.869 * (1 - a)], c),
                _ => HueRotate(a, c),
            };
            for (int i = 0; i < 3; i++) c[i] = Math.Clamp(c[i], 0, 1);
        }
        return c;
    }

    private static double[] HueRotate(double degrees, double[] c)
    {
        double r = degrees * Math.PI / 180, cos = Math.Cos(r), sin = Math.Sin(r);
        return Mul([
            0.213 + cos * 0.787 - sin * 0.213, 0.715 - cos * 0.715 - sin * 0.715, 0.072 - cos * 0.072 + sin * 0.928,
            0.213 - cos * 0.213 + sin * 0.143, 0.715 + cos * 0.285 + sin * 0.140, 0.072 - cos * 0.072 - sin * 0.283,
            0.213 - cos * 0.213 - sin * 0.787, 0.715 - cos * 0.715 + sin * 0.715, 0.072 + cos * 0.928 + sin * 0.072], c);
    }

    private static double[] Mul(double[] m, double[] c) =>
        [m[0] * c[0] + m[1] * c[1] + m[2] * c[2], m[3] * c[0] + m[4] * c[1] + m[5] * c[2], m[6] * c[0] + m[7] * c[1] + m[8] * c[2]];

    // --- The renderer side: the stages in float32, each clamped (glColorMatrix.js) --------------

    internal static double[] Shader(float[] chain, int length, double[] rgb)
    {
        var s = new[] { (float)rgb[0], (float)rgb[1], (float)rgb[2], 1f };
        for (int stage = 0; stage < length / ColorMatrixLayout.Length; stage++)
        {
            var m = chain.AsSpan(stage * ColorMatrixLayout.Length, ColorMatrixLayout.Length);
            var o = new float[4];
            for (int row = 0; row < 4; row++)
                o[row] = Math.Clamp(m[row * 5] * s[0] + m[row * 5 + 1] * s[1] + m[row * 5 + 2] * s[2] + m[row * 5 + 3] * s[3] + m[row * 5 + 4], 0f, 1f);
            s = o;
        }
        return [s[0], s[1], s[2], s[3]];
    }

    private static ColorChain Compose((Fn Fn, double Amount)[] chain)
    {
        var c = new ColorChain();
        foreach (var (fn, a) in chain)
        {
            _ = fn switch
            {
                Fn.Brightness => c.Brightness(a),
                Fn.Contrast => c.Contrast(a),
                Fn.Saturate => c.Saturate(a),
                Fn.Sepia => c.Sepia(a),
                Fn.Wash => SlotColorFilters.AppendNightWash(c),
                _ => c.HueRotate(a),
            };
        }
        return c;
    }

    private static float[] Floats(ColorChain chain)
    {
        var floats = new float[ColorMatrixLayout.MaxLength];
        chain.CopyTo(floats);
        return floats;
    }

    private static double WorstError((Fn Fn, double Amount)[] chain)
    {
        var composed = Compose(chain);
        var floats = new float[ColorMatrixLayout.MaxLength];
        int length = composed.CopyTo(floats);
        double worst = 0;
        foreach (var p in Pixels())
        {
            var want = Css(chain, p);
            var got = Shader(floats, length, p);
            for (int i = 0; i < 3; i++) worst = Math.Max(worst, Math.Abs(want[i] - got[i]));
            if (got[3] != 1) return double.PositiveInfinity;
        }
        return worst;
    }

    private static (Fn, double)[] Filter(int c, int s, int b) => [(Fn.Contrast, c / 100.0), (Fn.Saturate, s / 100.0), (Fn.Brightness, b / 100.0)];

    [Test]
    public async Task The_Night_Chain_Is_One_Matrix_That_Matches_The_Css_Chain()
    {
        var night = Compose(Night);

        await Assert.That(night.Stages).IsEqualTo(1);
        await Assert.That(WorstError(Night)).IsLessThan(Tolerance);
        // The same chain the chart layers compose.
        var layers = SlotColorFilters.AppendNight(new ColorChain());
        var a = new float[ColorMatrixLayout.MaxLength];
        var b = new float[ColorMatrixLayout.MaxLength];
        await Assert.That(layers.CopyTo(a)).IsEqualTo(night.CopyTo(b));
        await Assert.That(a).IsEquivalentTo(b, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Chart_Filter_Matches_The_Css_Chain_Over_The_Slider_Range_By_Day_And_Night()
    {
        int[] cs = [50, 100, 130, 200];
        int[] ss = [50, 100, 200];
        int[] bs = [50, 95, 150];
        double worst = 0;
        string worstAt = "";
        foreach (int c in cs)
            foreach (int s in ss)
                foreach (int b in bs)
                {
                    foreach (var chain in new[] { Filter(c, s, b), [.. Filter(c, s, b), .. Night], [.. Filter(c, s, b), .. WashedNight] })
                    {
                        double e = WorstError(chain);
                        if (e > worst)
                        {
                            worst = e;
                            worstAt = $"{c}/{s}/{b}, {chain.Length} functions";
                        }
                    }
                }

        await Assert.That(worst).IsLessThan(Tolerance).Because(worstAt);
    }

    [Test]
    public async Task One_Folded_Matrix_Would_Not_Match_A_Boosted_Filter()
    {
        // Why the chain has stages: contrast(1.3) pushes near-white past 1,
        // which CSS clamps before brightness(0.95) and one product would not.
        var chain = Filter(130, 100, 95);
        var composed = Compose(chain);
        await Assert.That(composed.Stages).IsEqualTo(2);

        // Brightness folded into the contrast's matrix by hand: one matrix.
        double[] p = [0.94, 0.94, 0.94];
        double css = Css(chain, p)[0];
        double oneMatrix = 0.95 * ((0.94 - 0.5) * 1.3 + 0.5);
        await Assert.That(Math.Abs(css - oneMatrix) * 255).IsGreaterThan(4.0);
        await Assert.That(Math.Abs(css - Shader(Floats(composed), composed.Length, p)[0])).IsLessThan(Tolerance);
    }

    [Test]
    public async Task Stages_Are_As_Few_As_Stay_Exact()
    {
        await Assert.That(Compose(Filter(100, 100, 100)).Stages).IsEqualTo(0);
        await Assert.That(Compose([.. Filter(100, 100, 100), .. Night]).Stages).IsEqualTo(1);
        await Assert.That(Compose(WashedNight).Stages).IsEqualTo(1);
        // Within the cube (a cut, a desaturation, a dimming) all fold.
        await Assert.That(Compose(Filter(50, 50, 50)).Stages).IsEqualTo(1);
        await Assert.That(Compose([.. Filter(75, 90, 80), .. Night]).Stages).IsEqualTo(1);
        // Each boost clamps before what follows.
        await Assert.That(Compose(Filter(130, 100, 100)).Stages).IsEqualTo(1);
        await Assert.That(Compose(Filter(130, 100, 95)).Stages).IsEqualTo(2);
        await Assert.That(Compose(Filter(130, 110, 95)).Stages).IsEqualTo(3);
        // A dimming after the last boost takes the night into its stage.
        await Assert.That(Compose([.. Filter(130, 110, 95), .. Night]).Stages).IsEqualTo(3);
        // The longest the chart makes: three boosts, then the washed night.
        await Assert.That(Compose([.. Filter(200, 200, 150), .. WashedNight]).Stages).IsEqualTo(ColorMatrixLayout.MaxStages);
    }

    [Test]
    public async Task The_Empty_Chain_Is_The_Identity_And_A_Short_Buffer_Throws()
    {
        var empty = new ColorChain();
        var floats = new float[ColorMatrixLayout.Length];
        await Assert.That(empty.CopyTo(floats)).IsEqualTo(ColorMatrixLayout.Length);
        await Assert.That(floats).IsEquivalentTo(ColorMatrixLayout.Identity.ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Functions that change nothing add no stage; Clear starts again.
        await Assert.That(empty.Contrast(1).Saturate(1).Brightness(1).Sepia(0).HueRotate(0).Stages).IsEqualTo(0);
        var two = Compose(Filter(130, 110, 95));
        await Assert.That(() => two.CopyTo(new float[ColorMatrixLayout.Length])).Throws<ArgumentException>();
        await Assert.That(two.Clear().Stages).IsEqualTo(0);
    }

    // What the slider filter does not make: folds that carry an offset, clamps
    // that only one channel or one side needs, and more clamps than there are
    // stages.
    [Test]
    [Arguments("sepia(0.5)", 1)]
    [Arguments("brightness(0.5) contrast(0.5)", 1)]
    [Arguments("brightness(0.5) contrast(2)", 1)]
    [Arguments("contrast(0.45) sepia(1) brightness(0.5)", 1)]
    [Arguments("brightness(0.5) saturate(2) contrast(0.5)", 2)]
    [Arguments("brightness(1.000000001) brightness(0.5)", 1)]
    [Arguments("brightness(2) brightness(2) brightness(2) brightness(2) brightness(2)", ColorMatrixLayout.MaxStages)]
    public async Task A_Chain_Matches_Css_In_As_Few_Stages_As_That_Takes(string filter, int stages)
    {
        var chain = ParseCss(filter);
        var composed = Compose(chain);

        await Assert.That(composed.Stages).IsEqualTo(stages);
        await Assert.That(WorstError(chain)).IsLessThan(Tolerance);
        // The same colour on the CPU, in 8 bits.
        foreach (var c in ChartColors)
        {
            byte[] bytes = [.. c.Select(v => (byte)Math.Round(v * 255))];
            var seen = composed.Apply(new Rgba(bytes[0], bytes[1], bytes[2], 200));
            var want = Css(chain, [.. bytes.Select(v => v / 255.0)]);
            double worst = new[] { seen.R - (255 * want[0]), seen.G - (255 * want[1]), seen.B - (255 * want[2]) }.Max(Math.Abs);
            await Assert.That(worst).IsLessThan(0.5 + 1e-6);
            await Assert.That(seen.A).IsEqualTo((byte)200);
        }
    }

    [Test]
    [Arguments(1.0, 1.0, 0.5)]
    [Arguments(1.0, 0.5, 0.5)]
    [Arguments(0.5, 0.5, 1.0)]
    [Arguments(0.5, 1.0, 1.0)]
    public async Task A_Multiplied_Colour_Changes_Every_Channel_With_A_Factor(double red, double green, double blue)
    {
        var seen = new ColorChain().Multiply(red, green, blue).Apply(new Rgba(200, 200, 200, 255));

        await Assert.That(seen).IsEqualTo(new Rgba((byte)(200 * red), (byte)(200 * green), (byte)(200 * blue), 255));
    }

    [Test]
    public async Task One_Channel_Pushed_Out_Is_Clamped_Before_What_Follows()
    {
        var chain = new ColorChain().Multiply(0.5, 2, 0.5).Brightness(0.5);

        await Assert.That(chain.Stages).IsEqualTo(2);
        // Green: 400 clamps to 255 before it is halved.
        await Assert.That(chain.Apply(new Rgba(100, 200, 100, 255))).IsEqualTo(new Rgba(25, 128, 25, 255));
    }

    // --- Against Chromium -----------------------------------------------------------------------

    // Chromium rounds to 8 bits between functions: up to 3 steps over a
    // chain of seven (measured 2.3 for the night chain, 2.9 for the longest).
    private const double ChromiumTolerance = 3.5 / 255;

    private static (Fn, double)[] ParseCss(string filter)
    {
        var chain = new List<(Fn, double)>();
        foreach (var part in filter.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int open = part.IndexOf('(');
            string name = part[..open];
            string arg = part[(open + 1)..^1].Replace("deg", "", StringComparison.Ordinal);
            double a = double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture);
            chain.Add((name switch
            {
                "brightness" => Fn.Brightness,
                "contrast" => Fn.Contrast,
                "saturate" => Fn.Saturate,
                "sepia" => Fn.Sepia,
                "hue-rotate" => Fn.HueRotate,
                _ => throw new FormatException(name),
            }, a));
        }
        return [.. chain];
    }

    [Test]
    public async Task The_Stages_Match_Chromiums_Filter_Functions_Where_One_Folded_Matrix_Does_Not()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "css-filter", "chromium-canvas.json");
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        int step = json.RootElement.GetProperty("step").GetInt32();
        var steps = Enumerable.Range(0, 255 / step + 1).Select(i => i * step).ToArray();
        var floats = new float[ColorMatrixLayout.MaxLength];
        int chains = 0;
        double foldedBoosted = 0;
        foreach (var entry in json.RootElement.GetProperty("chains").EnumerateObject())
        {
            var chain = ParseCss(entry.Value.GetProperty("filter").GetString()!);
            var rgb = Convert.FromBase64String(entry.Value.GetProperty("rgb").GetString()!);
            int length = Compose(chain).CopyTo(floats);
            var folded = FoldOnce(chain);
            double worst = 0;
            int n = 0;
            foreach (int r in steps)
                foreach (int g in steps)
                    foreach (int b in steps)
                    {
                        double[] p = [r / 255.0, g / 255.0, b / 255.0];
                        var got = Shader(floats, length, p);
                        var one = Shader(folded, ColorMatrixLayout.Length, p);
                        for (int c = 0; c < 3; c++)
                        {
                            double chromium = rgb[(3 * n) + c] / 255.0;
                            worst = Math.Max(worst, Math.Abs(got[c] - chromium));
                            if (entry.Name == "boosted") foldedBoosted = Math.Max(foldedBoosted, Math.Abs(one[c] - chromium));
                        }
                        n++;
                    }
            await Assert.That(n * 3).IsEqualTo(rgb.Length);
            await Assert.That(worst).IsLessThan(ChromiumTolerance).Because(entry.Name);
            chains++;
        }
        await Assert.That(chains).IsGreaterThanOrEqualTo(6);
        await Assert.That(foldedBoosted * 255).IsGreaterThan(100.0);
    }

    // Every function folded into one matrix, the clamp only at the end.
    private static float[] FoldOnce((Fn Fn, double Amount)[] chain)
    {
        var m = new double[ColorMatrixLayout.Length];
        m[0] = m[6] = m[12] = m[18] = 1;
        var f = new float[ColorMatrixLayout.Length];
        foreach (var function in chain)
        {
            Compose([function]).CopyTo(f);
            var next = new double[ColorMatrixLayout.Length];
            for (int row = 0; row < 4; row++)
                for (int col = 0; col < 5; col++)
                {
                    double sum = col == 4 ? f[(row * 5) + 4] : 0;
                    for (int k = 0; k < 4; k++) sum += f[(row * 5) + k] * m[(k * 5) + col];
                    next[(row * 5) + col] = sum;
                }
            m = next;
        }
        return m.Select(v => (float)v).ToArray();
    }
}

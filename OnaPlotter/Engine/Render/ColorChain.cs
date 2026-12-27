namespace OnaPlotter.Engine.Render;

/// <summary>
/// A CSS filter chain (<c>brightness</c>, <c>contrast</c>, <c>saturate</c>,
/// <c>sepia</c>, <c>hue-rotate</c>, in the order given), or a colour drawn over
/// with <c>mix-blend-mode: multiply</c>, composed into the stages of a slot
/// colour chain (<see cref="ColorMatrixLayout"/>).
///
/// <para><b>Exact, folding whenever that provably is.</b> A CSS filter chain clamps
/// to 0..1 after every function (Filter Effects 1), and one function's
/// matrix applied after another's equals their product only while the
/// first leaves every colour in 0..1. So a function is folded into the
/// current stage when that stage maps the whole colour cube into the cube
/// (an affine map's range is reached at the cube's corners, which
/// <see cref="StaysInCube"/> checks row by row), and starts a new stage
/// otherwise: the renderer's clamp between stages is then the CSS clamp.
/// The night chain <c>brightness(0.35) sepia(1) hue-rotate(-30deg)
/// saturate(3)</c> folds into one stage; each of the chart filter's
/// <c>contrast</c>, <c>saturate</c> and <c>brightness</c> above 1 can push a
/// colour out and costs one stage, so the longest chain the chart uses
/// (all three boosted, then the night) is <see cref="ColorMatrixLayout.MaxStages"/>.
/// A chain that would need more folds the rest into its last stage, which
/// then clamps once where CSS would clamp more often.</para>
///
/// <para>The matrices are the Filter Effects 1 definitions of the shorthand
/// functions (the <c>feColorMatrix</c> and <c>feComponentTransfer</c>
/// equivalents), on sRGB values as the renderer samples them. Composition
/// runs in double and narrows once, in <see cref="CopyTo"/>. Reused: every
/// call writes into this instance's fixed storage and allocates nothing.
/// Not thread safe.</para>
/// </summary>
public sealed class ColorChain
{
    private const int N = ColorMatrixLayout.Length;
    // Float noise in a product whose exact range is 0..1.
    private const double CubeEpsilon = 1e-9;

    private readonly double[] _stages = new double[ColorMatrixLayout.MaxLength];
    private readonly double[] _fn = new double[N];
    private readonly double[] _product = new double[N];

    /// <summary>Stages so far; 0 is the identity (no filter).</summary>
    public int Stages { get; private set; }

    /// <summary>Floats <see cref="CopyTo"/> writes: one stage at least.</summary>
    public int Length => Math.Max(1, Stages) * N;

    /// <summary>Starts an empty chain (the identity).</summary>
    public ColorChain Clear()
    {
        Stages = 0;
        return this;
    }

    /// <summary><c>brightness(amount)</c>: each colour channel times
    /// <paramref name="amount"/> (0 or more).</summary>
    public ColorChain Brightness(double amount) => Multiply(amount, amount, amount);

    /// <summary>Each channel times its own factor (0 or more): an opaque
    /// colour over it with <c>mix-blend-mode: multiply</c>.</summary>
    public ColorChain Multiply(double red, double green, double blue)
    {
        double r = NonNegative(red), g = NonNegative(green), b = NonNegative(blue);
        if (r == 1 && g == 1 && b == 1) return this;
        Rgb(r, 0, 0, 0, g, 0, 0, 0, b);
        return Append();
    }

    /// <summary><c>contrast(amount)</c>: each channel's distance from 0.5
    /// times <paramref name="amount"/> (0 or more).</summary>
    public ColorChain Contrast(double amount)
    {
        double c = NonNegative(amount);
        if (c == 1) return this;
        Rgb(c, 0, 0, 0, c, 0, 0, 0, c);
        _fn[4] = _fn[9] = _fn[14] = 0.5 - 0.5 * c;
        return Append();
    }

    /// <summary><c>saturate(amount)</c> (0 or more; 1 changes nothing).</summary>
    public ColorChain Saturate(double amount)
    {
        double s = NonNegative(amount);
        if (s == 1) return this;
        Rgb(0.213 + 0.787 * s, 0.715 - 0.715 * s, 0.072 - 0.072 * s,
            0.213 - 0.213 * s, 0.715 + 0.285 * s, 0.072 - 0.072 * s,
            0.213 - 0.213 * s, 0.715 - 0.715 * s, 0.072 + 0.928 * s);
        return Append();
    }

    /// <summary><c>sepia(amount)</c>, <paramref name="amount"/> clamped to 0..1.</summary>
    public ColorChain Sepia(double amount)
    {
        double k = 1 - Math.Clamp(double.IsFinite(amount) ? amount : 0, 0, 1);
        if (k == 1) return this;
        Rgb(0.393 + 0.607 * k, 0.769 - 0.769 * k, 0.189 - 0.189 * k,
            0.349 - 0.349 * k, 0.686 + 0.314 * k, 0.168 - 0.168 * k,
            0.272 - 0.272 * k, 0.534 - 0.534 * k, 0.131 + 0.869 * k);
        return Append();
    }

    /// <summary><c>hue-rotate(degrees)</c>.</summary>
    public ColorChain HueRotate(double degrees)
    {
        double a = (double.IsFinite(degrees) ? degrees : 0) * Math.PI / 180;
        if (a == 0) return this;
        double cos = Math.Cos(a), sin = Math.Sin(a);
        Rgb(0.213 + cos * 0.787 - sin * 0.213, 0.715 - cos * 0.715 - sin * 0.715, 0.072 - cos * 0.072 + sin * 0.928,
            0.213 - cos * 0.213 + sin * 0.143, 0.715 + cos * 0.285 + sin * 0.140, 0.072 - cos * 0.072 - sin * 0.283,
            0.213 - cos * 0.213 - sin * 0.787, 0.715 - cos * 0.715 + sin * 0.715, 0.072 + cos * 0.928 + sin * 0.072);
        return Append();
    }

    /// <summary>The colour <paramref name="color"/> has after the chain, as the
    /// renderer computes it: stage by stage, clamped after each. Alpha is kept.</summary>
    public Rgba Apply(Rgba color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0, a = color.A / 255.0;
        for (int stage = 0; stage < Stages; stage++)
        {
            var m = _stages.AsSpan(stage * N, N);
            double nr = Channel(m, r, g, b, a), ng = Channel(m[5..], r, g, b, a), nb = Channel(m[10..], r, g, b, a);
            (r, g, b) = (nr, ng, nb);
        }
        return new Rgba(Byte(r), Byte(g), Byte(b), color.A);

        static double Channel(ReadOnlySpan<double> row, double r, double g, double b, double a) =>
            Math.Clamp(row[0] * r + row[1] * g + row[2] * b + row[3] * a + row[4], 0, 1);
        static byte Byte(double v) => (byte)Math.Round(v * 255);
    }

    /// <summary>Writes the chain, <see cref="Length"/> floats, to
    /// <paramref name="destination"/> and returns that count; the empty
    /// chain is <see cref="ColorMatrixLayout.Identity"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is
    /// shorter than <see cref="Length"/>.</exception>
    public int CopyTo(Span<float> destination)
    {
        int length = Length;
        if (destination.Length < length) throw new ArgumentException($"a chain of {Stages} stages needs {length} floats", nameof(destination));
        if (Stages == 0)
        {
            ColorMatrixLayout.Identity.CopyTo(destination);
            return length;
        }
        for (int i = 0; i < length; i++) destination[i] = (float)_stages[i];
        return length;
    }

    /// <summary>Whether the 4 x 5 <paramref name="m"/> maps every colour of
    /// the 0..1 cube (alpha included) into it: each row's least and most,
    /// over the cube's corners, within 0..1.</summary>
    public static bool StaysInCube(ReadOnlySpan<double> m)
    {
        for (int row = 0; row < ColorMatrixLayout.Rows; row++)
        {
            double lo = m[row * 5 + 4], hi = lo;
            for (int col = 0; col < 4; col++)
            {
                double v = m[row * 5 + col];
                if (v < 0) lo += v;
                else hi += v;
            }
            if (lo < -CubeEpsilon || hi > 1 + CubeEpsilon) return false;
        }
        return true;
    }

    // Folds the function in _fn into the last stage when that stage keeps
    // the cube (no clamp lost between them), else starts a stage with it.
    // A function that changes nothing returned before it got here.
    private ColorChain Append()
    {
        var last = Stages == 0 ? Span<double>.Empty : _stages.AsSpan((Stages - 1) * N, N);
        if (Stages == 0 || (Stages < ColorMatrixLayout.MaxStages && !StaysInCube(last)))
        {
            _fn.CopyTo(_stages.AsSpan(Stages * N, N));
            Stages++;
            return this;
        }
        // product = fn x last, as affine 4 x 5 maps.
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 5; c++)
            {
                double sum = c == 4 ? _fn[r * 5 + 4] : 0;
                for (int k = 0; k < 4; k++) sum += _fn[r * 5 + k] * last[k * 5 + c];
                _product[r * 5 + c] = sum;
            }
        }
        _product.CopyTo(last);
        return this;
    }

    private void Rgb(double rr, double rg, double rb, double gr, double gg, double gb, double br, double bg, double bb)
    {
        Array.Clear(_fn);
        _fn[0] = rr; _fn[1] = rg; _fn[2] = rb;
        _fn[5] = gr; _fn[6] = gg; _fn[7] = gb;
        _fn[10] = br; _fn[11] = bg; _fn[12] = bb;
        _fn[18] = 1;
    }

    private static double NonNegative(double v) => double.IsFinite(v) && v > 0 ? v : 0;
}

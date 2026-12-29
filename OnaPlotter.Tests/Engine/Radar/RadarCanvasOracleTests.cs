using System.Buffers.Binary;
using System.Text;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Radar.RadarCaptureOracleTests;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// What the helm sees: the recorded fake-radar capture replayed frame by
/// frame through the GL radar's picture (<see cref="RadarFrameProcessor"/>
/// into <see cref="RadarPolarImage"/>, painted untrimmed as the GL layer
/// paints it) and sampled as the GL radar shader samples it
/// (<see cref="RadarPolarSampler"/>, the CPU twin of <c>glPrograms.js</c>'s
/// <c>RADAR_FS</c>, trim applied there), against the canvas an independent
/// reference painter shows after the same frame
/// (<c>fixtures/radar/*.canvas.gz</c>, a recording; the painter is not in the
/// repository).
/// <para><b>The tolerance.</b> The two draw the same cells by different
/// rasters: the reference paints rays half a pixel apart into canvas pixels (the
/// last spoke over a pixel wins, and a pixel clears on its own stamp), the
/// shader looks up the one (spoke, cell) under each pixel's centre. So per
/// frame, over the pixels either one lights:</para>
/// <list type="bullet">
/// <item>every pixel the GL radar lights shows a colour the reference canvas has
/// within <see cref="Reach"/> pixel of it;</item>
/// <item>every pixel the reference canvas lights shows the colour of a (spoke,
/// cell) of the GL picture that lies under that pixel (the GL radar draws it
/// inside that pixel's square on screen, where it resolves far finer than
/// the canvas): no echo is moved, invented or lost;</item>
/// <item>of the pixels either lights, at least <see cref="MinExactShare"/>
/// over the replay, and <see cref="MinFrameExactShare"/> in every frame that
/// lights <see cref="MinLitForShare"/> or more, are the very same colour
/// (measured: 0.83 to 0.89 over the replay, 0.69 to 0.85 in the worst frame;
/// the rest are echo edges and the centre, where one canvas pixel spans many
/// spokes and the reference keeps the last painted).</item>
/// </list>
/// </summary>
public class RadarCanvasOracleTests
{
    /// <summary>The share of lit pixels, over the replay, whose colour is
    /// exactly the canvas's.</summary>
    public const double MinExactShare = 0.80;

    /// <summary>That share in each frame lighting <see cref="MinLitForShare"/>
    /// pixels or more.</summary>
    public const double MinFrameExactShare = 0.65;

    /// <summary>Lit pixels from which a frame's share counts (the first
    /// spokes light a handful near the centre).</summary>
    public const int MinLitForShare = 200;

    /// <summary>Pixels a colour may sit from its place on the reference
    /// canvas.</summary>
    public const int Reach = 1;

    private static (int Side, uint[][] Frames) LoadCanvas(string config)
    {
        string file = config == "edges" ? "synthetic-sweep-edges.edges.canvas.gz" : $"synthetic-sweep.{config}.canvas.gz";
        byte[] bytes = Gunzip(Path.Combine(FixtureDir, file));
        if (Encoding.ASCII.GetString(bytes, 0, 8) != "ONACANVS") throw new InvalidDataException("not a canvas oracle");
        uint U(int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
        if (U(8) != 1) throw new InvalidDataException("canvas oracle version");
        int side = (int)U(12), count = (int)U(16);
        var frames = new uint[count][];
        var shown = new uint[side * side];
        int o = 20;
        for (int f = 0; f < count; f++)
        {
            int changed = (int)U(o);
            o += 4;
            for (int k = 0; k < changed; k++, o += 8) shown[U(o)] = U(o + 4);
            frames[f] = (uint[])shown.Clone();
        }
        return (side, frames);
    }

    [Test]
    [Arguments("bearing")]   // no own heading: the wire bearing places every spoke
    [Arguments("heading")]   // own heading, clutter filter, sparse fill, -1.3 deg trim
    [Arguments("wire")]      // the helm trusts the wire bearing, +2 deg trim
    [Arguments("edges")]     // sparse fill over gaps, a jumping heading, a range change
    public async Task The_Radar_Shows_What_The_Reference_Canvas_Shows_Frame_By_Frame(string config)
    {
        var capture = CaptureFor(config);
        var (cfg, _) = LoadOracle(config);
        var (side, expected) = LoadCanvas(config);
        var caps = capture.Capabilities;
        var image = new RadarPolarImage(caps.SpokesPerRevolution, caps.MaxSpokeLength, cfg.HasSparseSpokes, caps.Legend, cfg.ClutterFilter);
        // The GL layer turns the picture by the trim in the shader.
        var processor = new RadarFrameProcessor("fake0", image, capture.ControlRange, new RecordingLogger<RadarFrameProcessor>())
        {
            UseWireBearing = cfg.UseWireBearing,
        };
        int trim = RadarSpokeMath.BearingTrimSpokes(cfg.TrimDeg, caps.SpokesPerRevolution);
        await Assert.That(side).IsEqualTo(2 * image.CellsPerSpoke);
        await Assert.That(expected.Length).IsEqualTo(capture.Frames.Length);

        var gl = new uint[side * side];
        var sampler = new RadarPolarSampler(image, trim);
        var stats = new RadarSocketStats();
        double worstExact = 1;
        int litFrames = 0;
        long totalLit = 0, totalExact = 0;
        for (int f = 0; f < capture.Frames.Length; f++)
        {
            processor.HeadingRad = cfg.HeadingAt(f);
            processor.HandleFrame(capture.Frames[f], ref stats);
            sampler.Sample(gl);
            var reference = expected[f];
            int lit = 0, exact = 0;
            string? stray = null;
            for (int i = 0; i < gl.Length && stray is null; i++)
            {
                if (gl[i] == 0 && reference[i] == 0) continue;
                lit++;
                if (gl[i] == reference[i])
                {
                    exact++;
                    continue;
                }
                int x = i % side, y = i / side;
                if (gl[i] != 0 && !Near(reference, side, x, y, gl[i])) stray = $"frame {f}: GL {gl[i]:x8} at ({x}, {y}) is on no reference pixel within {Reach}";
                else if (reference[i] != 0 && !UnderPixel(image, trim, x, y, reference[i])) stray = $"frame {f}: reference {reference[i]:x8} at ({x}, {y}) is no cell under that pixel";
            }
            await Assert.That(stray ?? "").IsEqualTo("");
            if (lit == 0) continue;
            litFrames++;
            totalLit += lit;
            totalExact += exact;
            if (lit >= MinLitForShare) worstExact = Math.Min(worstExact, exact / (double)lit);
        }
        await Assert.That(litFrames).IsGreaterThan(capture.Frames.Length / 2);
        await Assert.That(worstExact).IsGreaterThanOrEqualTo(MinFrameExactShare);
        await Assert.That(totalExact / (double)totalLit).IsGreaterThanOrEqualTo(MinExactShare);
    }

    // Whether a (spoke, cell) of the picture that lies under canvas pixel
    // (x, y) has `color`: on screen, where the GL radar draws far finer than
    // the canvas's pixels, the pixel's square shows that colour somewhere.
    // The square covers the spokes between its corners' bearings (plus half
    // a spoke each side, a spoke's width) and the cells between its nearest
    // and farthest point from the centre.
    private static bool UnderPixel(RadarPolarImage image, int trim, int x, int y, uint color)
    {
        int cells = image.CellsPerSpoke, n = image.Spokes;
        var rgba = image.Palette.Rgba;
        double x0 = x - cells, x1 = x0 + 1, y0 = y - cells, y1 = y0 + 1;
        double nx = Math.Clamp(0, x0, x1), ny = Math.Clamp(0, y0, y1);
        double dMin = Math.Sqrt(nx * nx + ny * ny);
        double dMax = Math.Sqrt(Math.Max(x0 * x0, x1 * x1) + Math.Max(y0 * y0, y1 * y1));
        int c0 = (int)dMin, c1 = Math.Min((int)dMax, cells - 1);
        bool centre = x0 <= 0 && x1 >= 0 && y0 <= 0 && y1 >= 0;
        // Bearings of the four corners, in spokes, unwrapped about the first.
        double first = Turns(x0, y0) * n, lo = first, hi = first;
        foreach (var (cx, cy) in (ReadOnlySpan<(double, double)>)[(x1, y0), (x0, y1), (x1, y1)])
        {
            double t = Turns(cx, cy) * n;
            t += n * Math.Round((first - t) / n);
            lo = Math.Min(lo, t);
            hi = Math.Max(hi, t);
        }
        int s0 = centre ? 0 : (int)Math.Floor(lo - 0.5), s1 = centre ? n - 1 : (int)Math.Ceiling(hi + 0.5);
        for (int s = s0; s <= s1; s++)
        {
            int row = (((s - trim) % n) + n) % n;
            var cellsOf = image.Row(row);
            for (int c = c0; c <= c1; c++)
                if (rgba[cellsOf[c]] == color) return true;
        }
        return false;
    }

    private static double Turns(double px, double py) => Math.Atan2(px, -py) / (2 * Math.PI);

    // Whether `color` is on a pixel within Reach of (x, y).
    private static bool Near(uint[] pixels, int side, int x, int y, uint color)
    {
        for (int dy = -Reach; dy <= Reach; dy++)
        {
            int yy = y + dy;
            if (yy < 0 || yy >= side) continue;
            for (int dx = -Reach; dx <= Reach; dx++)
            {
                int xx = x + dx;
                if (xx >= 0 && xx < side && pixels[yy * side + xx] == color) return true;
            }
        }
        return false;
    }
}

/// <summary>
/// The GL radar shader's sampling (<c>RADAR_FS</c> in <c>glPrograms.js</c>,
/// <c>RadarRecord</c>'s remarks) on the CPU, at each pixel centre of the
/// reference canvas (side twice the cells; the canvas knows no projection, so
/// <see cref="FromAntenna"/> has no part in it): line for line the shader's steps,
/// in double rather than float (<c>glPrograms.test.mjs</c> pins the shader's
/// lines these mirror).
/// </summary>
internal sealed class RadarPolarSampler
{
    private readonly RadarPolarImage _image;
    // The picture's cell under each pixel, the same in every frame of a
    // boat that lies still; -1 outside the circle.
    private readonly int[] _cellAt;

    public RadarPolarSampler(RadarPolarImage image, int trimSpokes)
    {
        _image = image;
        int cells = image.CellsPerSpoke, side = 2 * cells;
        _cellAt = new int[side * side];
        for (int i = 0; i < _cellAt.Length; i++)
        {
            // v_uv * (2 * extent) - extent at the pixel's centre, unmoved.
            _cellAt[i] = CellAt(image.Origins.Texels, image.Spokes, cells, trimSpokes,
                i % side + 0.5 - cells, i / side + 0.5 - cells);
        }
    }

    /// <summary>A place's cells east and south of the antenna over the
    /// ground, from those off the middle of the picture's projected square.</summary>
    public static (double X, double Y) FromAntenna(double u, double v, double centreY, int cells)
    {
        double y = v - centreY, k = centreY / ((double)cells * cells);
        return (u + k * 2 * u * y, y + k * (y * y - u * u));
    }

    /// <summary>The picture's cell (row-major) under a place so many cells
    /// east and south of the antenna, -1 for none.</summary>
    public static int CellAt(ReadOnlySpan<byte> origins, int spokes, int cells, int trimSpokes, double px, double py)
    {
        int row = 0;
        (double X, double Y) origin = (0, 0);
        double moved = 0;
        for (int i = 0; i < 6; i++)
        {
            row = RowAt(px - origin.X, py - origin.Y);
            var from = OriginOf(origins, row);
            moved = Math.Sqrt(Math.Pow(from.X - origin.X, 2) + Math.Pow(from.Y - origin.Y, 2));
            origin = from;
            if (moved == 0) break;
        }
        if (moved > 1) return -1;
        double qx = px - origin.X, qy = py - origin.Y, dist = Math.Sqrt(qx * qx + qy * qy);
        return dist >= cells ? -1 : row * cells + Math.Min((int)dist, cells - 1);

        int RowAt(double x, double y)
        {
            double turns = x == 0 && y == 0 ? 0 : Math.Atan2(x, -y) / (2 * Math.PI);
            int spoke = (int)Math.Floor(turns * spokes + 0.5);
            return (spoke - trimSpokes + 2 * spokes) % spokes;
        }

        static (double X, double Y) OriginOf(ReadOnlySpan<byte> texels, int row)
        {
            var t = texels.Slice(4 * ((row >> 6) * 64 + (row & 63)), 4);
            return ((t[0] + t[1] * 256 - 32768) / 16.0, (t[2] + t[3] * 256 - 32768) / 16.0);
        }
    }

    public void Sample(uint[] into)
    {
        var rgba = _image.Palette.Rgba;
        var picture = _image.Cells;
        for (int i = 0; i < _cellAt.Length; i++) into[i] = _cellAt[i] < 0 ? 0 : rgba[picture[_cellAt[i]]];
    }
}

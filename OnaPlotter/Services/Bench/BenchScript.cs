using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Bench;

/// <summary>One camera state of the scripted bench loop.</summary>
/// <param name="Lat">Map centre latitude, degrees.</param>
/// <param name="Lon">Map centre longitude, degrees.</param>
/// <param name="Zoom">Fractional zoom (never snapped during the loop).</param>
/// <param name="BearingDeg">Map bearing in <c>[0, 360)</c>, for
/// <see cref="IBenchApi.SetBearingAsync"/>.</param>
public readonly record struct BenchCamera(double Lat, double Lon, double Zoom, double BearingDeg);

/// <summary>
/// The bake-off scene and its scripted camera loop, as pure functions of
/// time so every engine replays exactly the same input (plan section 3.2
/// and WP-F6a). Nothing here touches JS, the clock or a random source
/// other than the fixed <see cref="Seed"/>.
///
/// <para>
/// <b>Camera loop.</b> One cycle is <see cref="CycleDuration"/> (12 s) of
/// three phases, each linear in its quantity so speeds are constant:
/// </para>
/// <list type="number">
///   <item><description>0-2 s: pan <see cref="PanPx"/> (400 px) east at
///     <see cref="BaseZoom"/>, north-up. Even cycles pan out from the
///     centre, odd cycles pan back, so a long run (soak) never drifts off
///     the scene; the full pattern repeats every two cycles (24 s).</description></item>
///   <item><description>2-6 s: zoom 13 -> 16 -> 13 (2 s each way),
///     fractional all the way.</description></item>
///   <item><description>6-12 s: bearing 0 -> 360 (60 deg/s), which ends
///     north-up again for the next pan.</description></item>
/// </list>
///
/// <para>
/// <b>Icons.</b> <see cref="IconCount"/> seeded vessels, re-pushed once
/// per <see cref="IconTick"/> (1 Hz, the AIS cadence). Each moves on a
/// circle at constant speed and turn rate, in closed form, so tick N is
/// computed directly and a 30-minute soak stays inside the scene box
/// without integrating 1800 steps.
/// </para>
///
/// <para>
/// <b>Track.</b> <see cref="TrackPointCount"/> points on a closed
/// Lissajous figure around the centre, with a speed profile that walks
/// through every <see cref="SpeedBuckets"/> bucket.
/// </para>
/// </summary>
public static class BenchScript
{
    /// <summary>Scene centre: the <c>docker/fake-data</c> defaults
    /// (<c>FAKE_CENTRE_LAT</c> / <c>FAKE_CENTRE_LON</c>), so the bench
    /// compose's 200 AIS targets and own boat sit in the same place.</summary>
    public const double CentreLat = 43.2;
    public const double CentreLon = -7.6;

    /// <summary>Seed of the scene PRNG; a different seed is a different
    /// scene and invalidates comparisons with earlier JSON.</summary>
    public const ulong Seed = 42;

    public const double BaseZoom = 13;
    public const double PeakZoom = 16;
    public const double PanPx = 400;

    /// <summary>Tile size the pan distance is measured in (CSS px at
    /// <see cref="BaseZoom"/>, 256 px tiles as every raster chart).</summary>
    public const double TileSizePx = 256;

    public static readonly TimeSpan PanDuration = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan ZoomDuration = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan RotateDuration = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan CycleDuration = PanDuration + ZoomDuration + RotateDuration;

    public const int IconCount = 200;

    /// <summary>Doubles per icon in <see cref="IconsAt(int)"/>:
    /// lat, lon, headingDeg, labelIdx.</summary>
    public const int IconStride = 4;

    public static readonly TimeSpan IconTick = TimeSpan.FromSeconds(1);

    /// <summary>Icons start uniformly inside a square of this half-size
    /// around the centre (6 nm box, the <c>FAKE_AIS_COUNT</c> extras' box).</summary>
    public const double IconBoxHalfNm = 3;

    /// <summary>Icon speed range, knots. Bounds the per-tick displacement.</summary>
    public const double IconMaxSpeedKn = 20;

    /// <summary>Icon turn-rate magnitude range, deg/s. The lower bound
    /// keeps the circle radius finite (at most ~1.2 km at 20 kn).</summary>
    public const double IconMinTurnDegPerS = 0.5;
    public const double IconMaxTurnDegPerS = 3;

    /// <summary>The two grid charts <c>scripts/make-test-chart.mjs</c>
    /// writes around the centre (the placement oracle), drawn in the scene
    /// above the built-in OSM and OpenSeaMap layers.</summary>
    public const string GridChartId = "ona-grid";
    public const string GridOverlayChartId = "ona-grid-overlay";

    /// <summary>Where the zoom-jump probe jumps from <see cref="BaseZoom"/>
    /// to <see cref="PeakZoom"/> (plan 3.2, "tiles after a 3-level zoom
    /// jump"): 0.03 deg (3.3 km) north of the centre, inside the grid
    /// charts (+-0.06 deg) and outside every view the loop showed at the
    /// peak tile zoom (the loop zooms in on the centre and on the pan's far
    /// end, about 1 km either side at zoom 16), so the jump loads tiles the
    /// run has not loaded yet.</summary>
    public static readonly BenchCamera ZoomJumpFrom = new(CentreLat + 0.03, CentreLon, BaseZoom, 0);
    public static readonly BenchCamera ZoomJumpTo = ZoomJumpFrom with { Zoom = PeakZoom };

    public const int TrackPointCount = 5000;

    /// <summary>Track Lissajous half-extent, nautical miles.</summary>
    public const double TrackHalfNm = 2.5;

    private const double MetresPerNm = 1852;
    private const double MetresPerKn = 1852.0 / 3600.0;
    private const double MetresPerDegLat = 111_320;

    /// <summary>Camera at <paramref name="t"/> since the loop started.
    /// Negative times read as 0.</summary>
    public static BenchCamera CameraAt(TimeSpan t)
    {
        double ms = Math.Max(0, t.TotalMilliseconds);
        double cycleMs = CycleDuration.TotalMilliseconds;
        long cycle = (long)Math.Floor(ms / cycleMs);
        double inCycle = ms - cycle * cycleMs;
        bool panOut = cycle % 2 == 0;

        double panMs = PanDuration.TotalMilliseconds;
        double zoomMs = ZoomDuration.TotalMilliseconds;

        double panFraction = Math.Min(1, inCycle / panMs);
        double offsetPx = PanPx * (panOut ? panFraction : 1 - panFraction);

        double zoom = BaseZoom;
        double bearing = 0;
        if (inCycle >= panMs && inCycle < panMs + zoomMs)
        {
            double half = zoomMs / 2;
            double z = inCycle - panMs;
            double up = z < half ? z / half : 2 - z / half;
            zoom = BaseZoom + (PeakZoom - BaseZoom) * up;
        }
        else if (inCycle >= panMs + zoomMs)
        {
            double r = (inCycle - panMs - zoomMs) / RotateDuration.TotalMilliseconds;
            bearing = NormaliseDeg(360 * r);
        }

        return new BenchCamera(CentreLat, CentreLon + offsetPx * PanLonDegPerPx, zoom, bearing);
    }

    // Screen px at BaseZoom -> degrees of longitude: one world width
    // (360 deg) is TileSizePx * 2^zoom px.
    private static readonly double PanLonDegPerPx = 360 / (TileSizePx * Math.Pow(2, BaseZoom));

    /// <summary>The camera loop sampled every <paramref name="step"/> over
    /// one full pattern (two cycles), packed
    /// <c>[lat, lon, zoom, bearing, ...]</c>, for a driver that replays
    /// it from a rAF loop without a C# call per frame: entry
    /// <c>floor((t mod 2 * CycleDuration) / step)</c> is the camera at t.</summary>
    public static double[] PackCameraTable(TimeSpan step)
    {
        if (step <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(step), step, "step must be positive");
        double periodMs = 2 * CycleDuration.TotalMilliseconds;
        int count = (int)Math.Ceiling(periodMs / step.TotalMilliseconds);
        var table = new double[count * 4];
        for (int i = 0; i < count; i++)
        {
            var c = CameraAt(step * i);
            table[i * 4] = c.Lat;
            table[i * 4 + 1] = c.Lon;
            table[i * 4 + 2] = c.Zoom;
            table[i * 4 + 3] = c.BearingDeg;
        }
        return table;
    }

    private static readonly string[] NameHeads =
        ["NORTH", "SEA", "ATLANTIC", "MARIA", "ESTRELA", "BLUE", "GALICIA", "CABO", "ONA", "PUNTA"];

    private static readonly string[] NameTails =
        ["STAR", "WIND", "DO MAR", "SPIRIT", "TRADER", "II", "EXPRESS", "DE ORTEGAL", "PRIMA", "LADY"];

    /// <summary>The label table for <see cref="IBenchApi.SetLabelsAsync"/>:
    /// <see cref="IconCount"/> distinct vessel-like names of varying
    /// length (label placement cost depends on width), e.g.
    /// <c>"NORTH STAR 001"</c>, <c>"CABO DE ORTEGAL 078"</c>.</summary>
    public static string[] Labels()
    {
        var labels = new string[IconCount];
        for (int i = 0; i < IconCount; i++)
        {
            string head = NameHeads[i % NameHeads.Length];
            string tail = NameTails[i / NameHeads.Length % NameTails.Length];
            labels[i] = $"{head} {tail} {i + 1:D3}";
        }
        return labels;
    }

    /// <summary>
    /// Per-icon motion drawn once from the seed, with everything that does
    /// not depend on the time worked out here. Constant speed v and turn
    /// rate w, heading h(t) = h0 + w t, clockwise from north:
    /// d(east)/dt = v sin h, d(north)/dt = v cos h. Integrated with r = v / w:
    /// east = east0 + r (cos h0 - cos h), north = north0 + r (sin h - sin h0),
    /// so a tick costs one sine and one cosine:
    /// east = <see cref="EastCentreM"/> - r cos h,
    /// north = <see cref="NorthCentreM"/> + r sin h.
    /// </summary>
    private readonly record struct IconMotion(
        double Heading0Rad, double TurnRadPerS, double RadiusM, double EastCentreM, double NorthCentreM)
    {
        public static IconMotion Of(double northM, double eastM, double heading0Rad, double speedMs, double turnRadPerS)
        {
            double r = speedMs / turnRadPerS;
            var (sin0, cos0) = Math.SinCos(heading0Rad);
            return new IconMotion(heading0Rad, turnRadPerS, r, eastM + r * cos0, northM - r * sin0);
        }
    }

    private static readonly IconMotion[] Motions = BuildMotions();

    private static IconMotion[] BuildMotions()
    {
        var rng = new SplitMix64(Seed);
        double halfM = IconBoxHalfNm * MetresPerNm;
        var motions = new IconMotion[IconCount];
        for (int i = 0; i < IconCount; i++)
        {
            double north = (rng.NextDouble() * 2 - 1) * halfM;
            double east = (rng.NextDouble() * 2 - 1) * halfM;
            double heading = rng.NextDouble() * 2 * Math.PI;
            double speed = rng.NextDouble() * IconMaxSpeedKn * MetresPerKn;
            double turnDeg = IconMinTurnDegPerS + rng.NextDouble() * (IconMaxTurnDegPerS - IconMinTurnDegPerS);
            double sign = rng.NextDouble() < 0.5 ? -1 : 1;
            motions[i] = IconMotion.Of(north, east, heading, speed, sign * turnDeg * Math.PI / 180);
        }
        return motions;
    }

    // Metres to degrees at the scene centre, for every icon of every tick.
    private const double DegLatPerNorthM = 1 / MetresPerDegLat;
    private static readonly double DegLonPerEastM = 1 / (MetresPerDegLat * Math.Cos(CentreLat * Math.PI / 180));
    private const double DegPerRad = 180 / Math.PI;

    /// <summary>Icon batch for 1 Hz tick <paramref name="tick"/> (0 = loop
    /// start), packed for <see cref="IBenchApi.SetIconsAsync"/>; icon
    /// <c>i</c> carries label index <c>i</c>. A new array per call; a
    /// driver pushing every tick reuses one buffer through
    /// <see cref="IconsAt(int, Span{double})"/>.</summary>
    public static double[] IconsAt(int tick)
    {
        var packed = new double[IconCount * IconStride];
        IconsAt(tick, packed);
        return packed;
    }

    /// <summary>Writes the icon batch for tick <paramref name="tick"/> into
    /// the first <see cref="IconCount"/> * <see cref="IconStride"/> doubles
    /// of <paramref name="destination"/>, allocating nothing.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A negative tick.</exception>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is
    /// shorter than one batch.</exception>
    public static void IconsAt(int tick, Span<double> destination)
    {
        if (tick < 0) throw new ArgumentOutOfRangeException(nameof(tick), tick, "tick must be >= 0");
        if (destination.Length < IconCount * IconStride)
            throw new ArgumentException($"needs {IconCount * IconStride} doubles, got {destination.Length}", nameof(destination));
        double t = tick * IconTick.TotalSeconds;
        var motions = Motions.AsSpan();
        for (int i = 0; i < motions.Length; i++)
        {
            ref readonly var m = ref motions[i];
            double h = m.Heading0Rad + m.TurnRadPerS * t;
            var (sin, cos) = Math.SinCos(h);
            int o = i * IconStride;
            destination[o] = CentreLat + (m.NorthCentreM + m.RadiusM * sin) * DegLatPerNorthM;
            destination[o + 1] = CentreLon + (m.EastCentreM - m.RadiusM * cos) * DegLonPerEastM;
            destination[o + 2] = NormaliseDeg(h * DegPerRad);
            destination[o + 3] = i;
        }
    }

    /// <summary>The bench track for <see cref="IBenchApi.SetTrackAsync"/>:
    /// <see cref="TrackPointCount"/> points packed <c>[lon, lat, ...]</c>
    /// and one speed bucket per point.</summary>
    public static (double[] LonLat, byte[] Bucket) Track()
    {
        double halfM = TrackHalfNm * MetresPerNm;
        double cosLat = Math.Cos(CentreLat * Math.PI / 180);
        var lonLat = new double[TrackPointCount * 2];
        var bucket = new byte[TrackPointCount];
        double maxSog = SpeedBuckets.Buckets[^1] + 1;
        for (int k = 0; k < TrackPointCount; k++)
        {
            double phase = 2 * Math.PI * k / TrackPointCount;
            double north = halfM * Math.Sin(3 * phase);
            double east = halfM * Math.Sin(2 * phase + Math.PI / 4);
            lonLat[k * 2] = CentreLon + east / (MetresPerDegLat * cosLat);
            lonLat[k * 2 + 1] = CentreLat + north / MetresPerDegLat;
            // SOG sweeps 0 .. above the top bucket seven times round the figure.
            double sog = maxSog * (0.5 - 0.5 * Math.Cos(7 * phase));
            bucket[k] = (byte)SpeedBuckets.Bucket(sog);
        }
        return (lonLat, bucket);
    }

    private static double NormaliseDeg(double deg)
    {
        double d = deg % 360;
        return d < 0 ? d + 360 : d;
    }

    /// <summary>SplitMix64: a fixed, documented generator so the scene is
    /// identical on every runtime (System.Random's seeded sequence is an
    /// implementation detail).</summary>
    private struct SplitMix64(ulong seed)
    {
        private ulong _state = seed;

        public double NextDouble()
        {
            ulong z = _state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            // Top 53 bits -> [0, 1).
            return (z >> 11) * (1.0 / (1UL << 53));
        }
    }
}

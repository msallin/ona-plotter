namespace OnaPlotter.Utilities;

/// <summary>
/// Pure decision logic for the radar overlay. Mirrors the helpers
/// in <c>OnaPlotter/wwwroot/js/radarPaint.js</c> (and the bearing trim
/// of <c>radarLayer.js</c>) so the same rules can be exercised from C#
/// tests without standing up a canvas / Leaflet stub. The Leaflet path
/// runs the JS originals per spoke; the C# radar pipeline
/// (<c>OnaPlotter.Engine.Radar</c>) runs these.
///
/// <para>Per the project rule (decisions in C#, JS as a thin
/// renderer), the C# functions here are the canonical reference for
/// the behaviour. A regression in either side that drifts the result
/// is one parameterised test away from going red.</para>
///
/// <para>Rounding follows JS <c>Math.round</c> (halves toward +∞), not
/// .NET's default banker's rounding, so a heading or trim that lands
/// on an exact half spoke picks the same spoke on both sides.</para>
/// </summary>
public static class RadarSpokeMath
{
    /// <summary>Largest helm bearing trim either way, in degrees; the
    /// JS clamps <c>setRadarBearingCorrection</c> to the same.</summary>
    public const double MaxBearingTrimDegrees = 180;
    /// <summary>RGBA quadruple, byte-valued. Public so tests can
    /// assert specific values; production callers receive plain
    /// <c>byte[4]</c> arrays from the parser.</summary>
    public readonly record struct Rgba(byte R, byte G, byte B, byte A);

    /// <summary>Fully transparent pixel; returned by the parsers
    /// for null / unrecognised inputs. Mirrors the JS
    /// <c>TRANSPARENT</c> constant.</summary>
    public static readonly Rgba Transparent = new(0, 0, 0, 0);

    /// <summary>
    /// Positive modulo into <c>[0, n)</c>. C#'s <c>%</c> preserves the
    /// dividend's sign, so <c>angle + heading offset + trim</c> (the
    /// trim can be negative) would otherwise yield a negative spoke
    /// index. Mirrors <c>wrapSpoke</c> in radarPaint.js.
    /// </summary>
    public static int WrapSpoke(int i, int n)
    {
        if (n <= 0) return 0;
        int r = i % n;
        return r < 0 ? r + n : r;
    }

    /// <summary>
    /// Convert the boat's heading (radians from true north) into the
    /// spoke-index offset that aligns a bow-relative <c>angle</c> field
    /// onto the canvas's north-up grid, in <c>0..spokesPerRevolution-1</c>.
    /// <paramref name="spokesPerRevolution"/> sets the discretisation
    /// (typical recreational radar: 2048 or 4096). The rounded offset is
    /// wrapped while still a double, so any finite heading (-π/2, or a
    /// feed's unwrapped 1e12) fits the int; the painted index, a sum
    /// wrapped again, is the JS's. A non-finite heading reads as 0; the
    /// callers treat it as no heading before they get here.
    /// <para>Example: -π/2 at 4096 spokes -> round(-1024) wrapped = 3072.</para>
    /// </summary>
    public static int HeadingToSpokeOffset(double headingRad, int spokesPerRevolution)
    {
        if (spokesPerRevolution <= 0 || !double.IsFinite(headingRad)) return 0;
        // Exact: the rounded value is an integral double, and fmod of
        // integral doubles is exact.
        double offset = RoundHalfUp(headingRad * spokesPerRevolution / (2 * Math.PI)) % spokesPerRevolution;
        return (int)(offset < 0 ? offset + spokesPerRevolution : offset);
    }

    /// <summary>
    /// JS <c>Math.round</c>: the nearest integer, a half rounding toward
    /// +∞ (2.5 -> 3, -2.5 -> -2). <c>x - floor(x)</c> is exact for every
    /// double, so this is exact where <c>Math.Floor(x + 0.5)</c> is not
    /// (0.49999999999999994 + 0.5 rounds up to 1 in binary).
    /// </summary>
    public static double RoundHalfUp(double x)
    {
        double floor = Math.Floor(x);
        return x - floor >= 0.5 ? floor + 1 : floor;
    }

    /// <summary>
    /// The helm's bearing trim (Settings, degrees) in spoke units: clamped
    /// to ±<see cref="MaxBearingTrimDegrees"/>, a non-finite value reads
    /// as 0. Mirrors <c>setRadarBearingCorrection</c> plus
    /// <c>_updateTotalAlignment</c> in radarLayer.js.
    /// <para>Example: (-1.3°, 2048 spokes) -> round(-7.396) = -7.</para>
    /// </summary>
    public static int BearingTrimSpokes(double degrees, int spokesPerRevolution)
    {
        if (spokesPerRevolution <= 0 || !double.IsFinite(degrees)) return 0;
        double clamped = Math.Clamp(degrees, -MaxBearingTrimDegrees, MaxBearingTrimDegrees);
        return (int)RoundHalfUp(clamped * spokesPerRevolution / 360);
    }

    /// <summary>
    /// Whether <see cref="ComputeSpokeIndex"/> places this spoke by its
    /// wire bearing rather than its angle: the bearing is painted when the
    /// helm trusts it, or when there is no own true heading. Mirrors
    /// <c>paintsWireBearing</c> in radarPaint.js.
    /// </summary>
    /// <param name="bearing">The spoke's wire bearing; null when absent.</param>
    /// <param name="useWireBearing">The helm trusts the wire bearing.</param>
    /// <param name="headingRad">Own true heading; null or non-finite when
    /// unknown.</param>
    public static bool PaintsWireBearing(uint? bearing, bool useWireBearing, double? headingRad)
        => PaintsWireBearing(bearing, useWireBearing, IsKnownHeading(headingRad));

    /// <inheritdoc cref="PaintsWireBearing(uint?, bool, double?)"/>
    /// <param name="headingKnown">Own true heading is known (finite).</param>
    public static bool PaintsWireBearing(uint? bearing, bool useWireBearing, bool headingKnown)
        => bearing is not null && (useWireBearing || !headingKnown);

    /// <summary>
    /// Whether a spoke's angle (and, when it is the one painted, its
    /// bearing) lies inside <c>0..spokesPerRevolution-1</c>. Wrapping an
    /// outside value would paint at a wrong bearing, e.g. a radar whose
    /// real spoke count differs from its capabilities. Mirrors
    /// <c>spokeInRange</c> in radarPaint.js.
    /// </summary>
    public static bool SpokeInRange(uint angle, uint? bearing, int spokesPerRevolution, bool usesBearing)
    {
        if (spokesPerRevolution <= 0) return false;
        uint n = (uint)spokesPerRevolution;
        return angle < n && (!usesBearing || bearing < n);
    }

    /// <summary>
    /// Which spoke index of the north-up picture a spoke paints into, in
    /// this order:
    /// <list type="number">
    /// <item>the helm trusts the wire bearing and the spoke carries one:
    /// the bearing;</item>
    /// <item>own true heading known: <c>angle + heading</c>;</item>
    /// <item>the spoke carries a bearing: the bearing (the server had a
    /// heading we lack);</item>
    /// <item>otherwise -1: the spoke cannot be placed north-up.</item>
    /// </list>
    /// Mirrors <c>computeSpokeIndex</c> in radarPaint.js, whose comment
    /// gives the reasons (mayara's bearing may be magnetic; never fall
    /// back to a magnetic heading, COG or 0; the radar's own bearing
    /// alignment is already in the wire fields, so only the helm trim
    /// <paramref name="alignmentSpokes"/> is added here). Every path wraps
    /// into <c>0..spokesPerRevolution-1</c>.
    /// <para>Example: angle 100, heading π/2 at 2048 spokes (offset 512),
    /// trim -7 -> 605.</para>
    /// </summary>
    /// <param name="headingRad">Own true heading (radians from true
    /// north); null or non-finite when unknown, as radarLayer.js's
    /// <c>setBoatState</c> reads a non-finite one.</param>
    public static int ComputeSpokeIndex(uint angle, uint? bearing, double? headingRad,
        int spokesPerRevolution, bool useWireBearing, int alignmentSpokes = 0)
        => ComputeSpokeIndexForOffset(angle, bearing, HeadingOffset(headingRad, spokesPerRevolution),
            spokesPerRevolution, useWireBearing, alignmentSpokes);

    /// <summary>
    /// <see cref="ComputeSpokeIndex"/> with own heading already turned into
    /// its spoke offset (<see cref="HeadingOffset"/>), for a caller that
    /// places many spokes under one heading: the offset is computed once
    /// per frame, not once per spoke.
    /// </summary>
    /// <param name="headingOffsetSpokes">Own true heading in spokes; null
    /// when unknown.</param>
    public static int ComputeSpokeIndexForOffset(uint angle, uint? bearing, int? headingOffsetSpokes,
        int spokesPerRevolution, bool useWireBearing, int alignmentSpokes = 0)
    {
        if (spokesPerRevolution <= 0) return -1;
        if (useWireBearing && bearing is uint trusted)
            return Wrap((long)trusted + alignmentSpokes, spokesPerRevolution);
        if (headingOffsetSpokes is int offset)
            return Wrap((long)angle + alignmentSpokes + offset, spokesPerRevolution);
        if (bearing is uint fallback)
            return Wrap((long)fallback + alignmentSpokes, spokesPerRevolution);
        return -1;
    }

    /// <summary>Own true heading as a spoke offset
    /// (<see cref="HeadingToSpokeOffset"/>); null when it is unknown (null
    /// or non-finite).</summary>
    public static int? HeadingOffset(double? headingRad, int spokesPerRevolution)
        => IsKnownHeading(headingRad) ? HeadingToSpokeOffset(headingRad!.Value, spokesPerRevolution) : null;

    private static bool IsKnownHeading(double? headingRad) => headingRad is double h && double.IsFinite(h);

    // WrapSpoke over the 64-bit sums ComputeSpokeIndex builds: a wire
    // angle is a uint32, so angle + trim + offset can pass int.MaxValue.
    private static int Wrap(long i, int n)
    {
        long r = i % n;
        return (int)(r < 0 ? r + n : r);
    }

    /// <summary>
    /// Parse a hex colour string (<c>#RRGGBB</c> or <c>#RRGGBBAA</c>)
    /// into an Rgba quadruple. Returns <see cref="Transparent"/> on
    /// any parse failure: a malformed legend entry should render as
    /// "no echo" rather than crash the frame. Matches
    /// <c>parseHexRgba</c> in radarPaint.js.
    /// </summary>
    public static Rgba ParseHexRgba(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex[0] != '#') return Transparent;
        if (hex.Length == 7)
        {
            if (TryParseHexByte(hex.AsSpan(1, 2), out byte r)
                && TryParseHexByte(hex.AsSpan(3, 2), out byte g)
                && TryParseHexByte(hex.AsSpan(5, 2), out byte b))
            {
                return new Rgba(r, g, b, 255);
            }
            return Transparent;
        }
        if (hex.Length == 9)
        {
            if (TryParseHexByte(hex.AsSpan(1, 2), out byte r)
                && TryParseHexByte(hex.AsSpan(3, 2), out byte g)
                && TryParseHexByte(hex.AsSpan(5, 2), out byte b)
                && TryParseHexByte(hex.AsSpan(7, 2), out byte a))
            {
                return new Rgba(r, g, b, a);
            }
            return Transparent;
        }
        return Transparent;
    }

    /// <summary>
    /// Decide whether the helm's clutter filter hides a legend entry.
    /// Mirrors <c>shouldSuppressLowReturn</c> in radarPaint.js. With the
    /// filter on, normal returns <c>1..mediumReturn-1</c> (the legend's
    /// own weak band, mostly sea clutter) paint transparent; with it off
    /// every return shows, because weak returns are often exactly the
    /// small craft and buoys at range. Doppler / history / target-border
    /// entries always show.
    /// </summary>
    /// <param name="pixelType">Legend pixel type: "normal" /
    /// "dopplerApproaching" / "dopplerReceding" / "history" /
    /// "targetBorder" / null. Only "normal" is ever hidden.</param>
    /// <param name="index">Byte value of the entry.</param>
    /// <param name="mediumReturn">Legend's first non-weak byte, or null
    /// when the legend has none. Below 2 the weak band is empty.</param>
    /// <param name="filterEnabled">Helm's "Hide weak radar returns".</param>
    public static bool ShouldSuppressLowReturn(
        string? pixelType, int index, int? mediumReturn, bool filterEnabled)
    {
        if (!filterEnabled || pixelType != "normal") return false;
        if (mediumReturn is not int medium || medium < 2) return false;
        return index >= 1 && index < medium;
    }

    /// <summary>
    /// Rank of a legend entry when several range cells share one canvas
    /// pixel along a spoke; the highest wins. Mirrors
    /// <c>pixelPriority</c> in radarPaint.js. Target borders and doppler
    /// always beat plain returns, a stronger normal return beats a
    /// weaker one, and history trails and doppler rain lose to any live
    /// return. Byte 0 ("no echo") ranks 0; unknown types rank as normal
    /// returns by their byte value. The renderer additionally ranks any
    /// transparent entry 0.
    /// </summary>
    public static int PixelPriority(string? pixelType, int index)
    {
        if (index == 0) return 0;
        return pixelType switch
        {
            "targetBorder" => 300,
            "dopplerApproaching" or "dopplerReceding" => 280,
            "history" or "dopplerRain" => 1,
            _ => 2 + index,
        };
    }

    private static bool TryParseHexByte(ReadOnlySpan<char> s, out byte b)
    {
        return byte.TryParse(s, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out b);
    }
}

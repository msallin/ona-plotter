namespace OnaPlotter.Utilities;

/// <summary>
/// Pure decision logic for the radar overlay. Mirrors the helpers
/// in <c>OnaPlotter/wwwroot/js/radarLayer.js</c> so the same rules
/// can be exercised from C# tests without standing up a canvas /
/// Leaflet stub. The JS originals stay because the render loop
/// reads them per-spoke at frame rate; reaching back to C# via
/// interop on every spoke would dwarf any structural win.
///
/// <para>Per the project rule (decisions in C#, JS as a thin
/// renderer), the C# functions here are the canonical reference for
/// the behaviour even though the JS continues to do the work. A
/// regression in either side that drifts the result is one
/// parameterised test away from going red.</para>
/// </summary>
public static class RadarSpokeMath
{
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
    /// index. Mirrors <c>wrapSpoke</c> in radarLayer.js.
    /// </summary>
    public static int WrapSpoke(int i, int n)
    {
        if (n <= 0) return 0;
        int r = i % n;
        return r < 0 ? r + n : r;
    }

    /// <summary>
    /// Convert the boat's heading (radians, <c>0..2π</c> from true
    /// north) into the spoke-index offset that aligns a bow-relative
    /// <c>angle</c> field onto the canvas's north-up grid.
    /// <paramref name="spokesPerRevolution"/> sets the discretisation
    /// (typical recreational radar: 2048 or 4096).
    /// </summary>
    public static int HeadingToSpokeOffset(double headingRad, int spokesPerRevolution)
    {
        if (spokesPerRevolution <= 0) return 0;
        return (int)Math.Round(headingRad * spokesPerRevolution / (2 * Math.PI));
    }

    /// <summary>
    /// Parse a hex colour string (<c>#RRGGBB</c> or <c>#RRGGBBAA</c>)
    /// into an Rgba quadruple. Returns <see cref="Transparent"/> on
    /// any parse failure: a malformed legend entry should render as
    /// "no echo" rather than crash the frame. Matches
    /// <c>parseHexRgba</c> in radarLayer.js.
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
    /// Mirrors <c>shouldSuppressLowReturn</c> in radarLayer.js. With the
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
    /// <c>pixelPriority</c> in radarLayer.js. Target borders and doppler
    /// always beat plain returns, a stronger normal return beats a
    /// weaker one, and history trails and doppler rain lose to any live
    /// return. Byte 0 ("no echo") ranks 0; unknown types rank as normal
    /// returns by their byte value. The renderer additionally ranks any
    /// transparent entry 0.
    /// </summary>
    public static byte PixelPriority(string? pixelType, int index)
    {
        if (index == 0) return 0;
        return pixelType switch
        {
            "targetBorder" => 255,
            "dopplerApproaching" or "dopplerReceding" => 200,
            "history" or "dopplerRain" => 1,
            _ => (byte)Math.Min(2 + index, 199),
        };
    }

    private static bool TryParseHexByte(ReadOnlySpan<char> s, out byte b)
    {
        return byte.TryParse(s, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out b);
    }
}

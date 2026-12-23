using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Radar;

/// <summary>
/// The byte -> colour and byte -> priority tables of one radar picture,
/// built from the radar's legend and the helm's clutter filter. A port
/// of <c>RadarPainter.setLegend</c> and the fallback palette in
/// <c>radarPaint.js</c>:
/// <list type="bullet">
/// <item>Without a legend the fallback palette applies: 0 transparent,
/// 1-4 blue (the weak band), 5-9 green, 10-15 red, 16 target border,
/// 17 doppler approaching, 18 doppler receding, 19-255 history trails
/// fading from white.</item>
/// <item>With one, <c>legend.pixels[N]</c> describes byte N; bytes past
/// a short legend keep the fallback colour but rank as plain returns
/// (the fallback's border and doppler slots mean nothing for that
/// radar). A legend over 256 entries is cut to 256: a byte has 256
/// values.</item>
/// <item>A zero-alpha entry, and with the filter on a normal return
/// below <c>mediumReturn</c>, becomes the all-zero colour and priority
/// 0: it paints nothing and never wins a cell.</item>
/// </list>
/// Colours are little-endian RGBA words (R in the low byte), the layout
/// of the JS painter's <c>Uint32Array</c> over its RGBA bytes and of an
/// RGBA8 texture row, so <see cref="Rgba"/> is the legend LUT as is.
/// </summary>
public sealed class RadarPalette
{
    /// <summary>Byte values a spoke cell can take.</summary>
    public const int Size = 256;

    // The fallback palette's first non-weak byte; the clutter filter hides
    // bytes below it.
    private const int DefaultMediumReturn = 5;

    private static readonly uint[] DefaultColours = BuildDefaultColours();

    private readonly uint[] _rgba = new uint[Size];
    private readonly ushort[] _priority = new ushort[Size];

    /// <summary>Builds the tables; see <see cref="Set"/>.</summary>
    public RadarPalette(RadarLegend? legend, bool clutterFilter) => Set(legend, clutterFilter);

    /// <summary>Colour of each byte value, as little-endian RGBA words.</summary>
    public ReadOnlySpan<uint> Rgba => _rgba;

    /// <summary>Rank of each byte value when several range cells share
    /// one picture cell (<see cref="RadarSpokeMath.PixelPriority"/>); 0
    /// paints nothing.</summary>
    public ReadOnlySpan<ushort> Priority => _priority;

    public RadarLegend? Legend { get; private set; }

    public bool ClutterFilter { get; private set; }

    /// <summary>Bumped by every <see cref="Set"/>, so a renderer knows
    /// to upload the LUT again.</summary>
    public int Version { get; private set; }

    /// <summary>Legend entries past the 256th, which no byte can name;
    /// non-zero only for a provider sending a malformed legend.</summary>
    public int LegendEntriesIgnored { get; private set; }

    /// <summary>Rebuilds both tables for <paramref name="legend"/> (null:
    /// the fallback palette) and the helm's "Hide weak radar returns".</summary>
    public void Set(RadarLegend? legend, bool clutterFilter)
    {
        Legend = legend;
        ClutterFilter = clutterFilter;
        LegendEntriesIgnored = Math.Max(0, (legend?.Pixels?.Length ?? 0) - Size);
        // A legend without a pixels array is no legend: fallback palette
        // and its weak band.
        LegendPixel?[]? pixels = legend?.Pixels;
        int mediumReturn = pixels is null ? DefaultMediumReturn : legend!.MediumReturn;
        for (int i = 0; i < Size; i++)
        {
            bool fromLegend = pixels is not null && i < pixels.Length;
            string? type;
            uint rgba;
            if (fromLegend)
            {
                LegendPixel? p = pixels![i];
                type = p?.Type;
                rgba = Word(p?.Color ?? default);
            }
            else
            {
                type = pixels is not null ? "normal" : DefaultPixelType(i);
                rgba = DefaultColours[i];
            }
            if ((rgba >> 24) == 0 || RadarSpokeMath.ShouldSuppressLowReturn(type, i, mediumReturn, clutterFilter))
                rgba = 0;
            _rgba[i] = rgba;
            _priority[i] = rgba == 0 ? (ushort)0 : (ushort)RadarSpokeMath.PixelPriority(type, i);
        }
        Version++;
    }

    private static uint Word(RadarColor c) => c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);

    // Legend pixel type of each fallback entry, so the cell reduction ranks
    // fallback bytes the same way as a server legend.
    private static string DefaultPixelType(int index) => index switch
    {
        16 => "targetBorder",
        17 => "dopplerApproaching",
        18 => "dopplerReceding",
        >= 19 => "history",
        _ => "normal",
    };

    // DEFAULT_LEGEND_PIXELS of radarPaint.js as words.
    private static uint[] BuildDefaultColours()
    {
        var words = new uint[Size];
        for (int i = 1; i <= 4; i++) words[i] = Word(new RadarColor(0x00, 0x00, 0xc8, 0xff));
        for (int i = 5; i <= 9; i++) words[i] = Word(new RadarColor(0x00, 0xc8, 0x00, 0xff));
        for (int i = 10; i <= 15; i++) words[i] = Word(new RadarColor(0xc8, 0x00, 0x00, 0xff));
        words[16] = Word(new RadarColor(0xc8, 0xc8, 0xc8, 0xff));
        words[17] = Word(new RadarColor(0xc8, 0xc8, 0x00, 0xff));
        words[18] = Word(new RadarColor(0x90, 0xd0, 0xf0, 0xff));
        // History fades from white to 30 % grey.
        for (int i = 19; i < Size; i++)
        {
            double t = Math.Min(1, (i - 19) / (double)(Size - 19));
            byte v = (byte)RadarSpokeMath.RoundHalfUp(255 * (1 - 0.7 * t));
            words[i] = Word(new RadarColor(v, v, v, 0xff));
        }
        return words;
    }
}

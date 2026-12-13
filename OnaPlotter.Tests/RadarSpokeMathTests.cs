using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the C# port of the radar overlay's pure-decision helpers
/// (<c>radarLayer.js</c> _internal). The JS originals continue to
/// run in the render loop; these tests catch a drift between the
/// two implementations before it ships.
/// </summary>
public class RadarSpokeMathTests
{
    [Test]
    [Arguments(0, 4096, 0)]
    [Arguments(100, 4096, 100)]
    [Arguments(4095, 4096, 4095)]
    [Arguments(4096, 4096, 0)]
    [Arguments(4097, 4096, 1)]
    [Arguments(-1, 4096, 4095)]
    [Arguments(-4095, 4096, 1)]
    [Arguments(-4096, 4096, 0)]
    [Arguments(-4097, 4096, 4095)]
    public async Task WrapSpoke_PositiveModuloIntoRange(int i, int n, int expected)
    {
        // C#'s `%` preserves the dividend's sign (so -1 % 4096 = -1),
        // which would turn angle + a negative trim into a negative
        // spoke index. WrapSpoke restores the mathematical [0, n) wrap.
        await Assert.That(RadarSpokeMath.WrapSpoke(i, n)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task WrapSpoke_NonPositiveN_ReturnsZero(int n)
    {
        // Defensive: spokes-per-revolution should always be > 0; a
        // legacy or buggy provider sending 0 would otherwise hit a
        // division-by-zero. Return 0 instead of throwing.
        await Assert.That(RadarSpokeMath.WrapSpoke(123, n)).IsEqualTo(0);
    }

    [Test]
    [Arguments(0.0, 4096, 0)]
    [Arguments(Math.PI / 2, 4096, 1024)]                // east -> 1024 of 4096
    [Arguments(Math.PI, 4096, 2048)]                    // south
    [Arguments(3 * Math.PI / 2, 4096, 3072)]            // west
    public async Task HeadingToSpokeOffset_CardinalCases(
        double headingRad, int spokes, int expected)
    {
        await Assert.That(RadarSpokeMath.HeadingToSpokeOffset(headingRad, spokes))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task HeadingToSpokeOffset_ZeroSpokes_ReturnsZero()
    {
        await Assert.That(RadarSpokeMath.HeadingToSpokeOffset(1.5, 0)).IsEqualTo(0);
    }

    [Test]
    public async Task ParseHexRgba_ValidRgb_Parses()
    {
        var c = RadarSpokeMath.ParseHexRgba("#FF8040");
        await Assert.That(c).IsEqualTo(new RadarSpokeMath.Rgba(0xFF, 0x80, 0x40, 0xFF));
    }

    [Test]
    public async Task ParseHexRgba_ValidRgba_Parses()
    {
        var c = RadarSpokeMath.ParseHexRgba("#11223380");
        await Assert.That(c).IsEqualTo(new RadarSpokeMath.Rgba(0x11, 0x22, 0x33, 0x80));
    }

    [Test]
    public async Task ParseHexRgba_LowerCase_Parses()
    {
        // Case-insensitive on the hex digits; same byte values out.
        var c = RadarSpokeMath.ParseHexRgba("#abcdef");
        await Assert.That(c).IsEqualTo(new RadarSpokeMath.Rgba(0xAB, 0xCD, 0xEF, 0xFF));
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("FF8040")]      // missing #
    [Arguments("#FF80")]       // too short
    [Arguments("#FF80401122")] // too long
    [Arguments("#GGHHII")]     // non-hex chars
    [Arguments("#FF8040Z0")]   // partial non-hex in alpha
    public async Task ParseHexRgba_Invalid_ReturnsTransparent(string? input)
    {
        await Assert.That(RadarSpokeMath.ParseHexRgba(input))
            .IsEqualTo(RadarSpokeMath.Transparent);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(255)]
    public async Task ShouldSuppressLowReturn_FilterOff_ShowsEveryReturn(int index)
    {
        // Default: every return the radar reports is painted.
        await Assert.That(RadarSpokeMath.ShouldSuppressLowReturn("normal", index, 5, false)).IsFalse();
    }

    [Test]
    [Arguments(0, false)]    // byte 0 is "no echo" already
    [Arguments(1, true)]
    [Arguments(4, true)]
    [Arguments(5, false)]    // mediumReturn itself shows
    [Arguments(6, false)]
    [Arguments(255, false)]
    [Arguments(-1, false)]
    public async Task ShouldSuppressLowReturn_FilterOn_HidesWeakBand(int index, bool expected)
    {
        await Assert.That(RadarSpokeMath.ShouldSuppressLowReturn("normal", index, 5, true)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("dopplerApproaching")]
    [Arguments("dopplerReceding")]
    [Arguments("history")]
    [Arguments("targetBorder")]
    [Arguments(null)]
    public async Task ShouldSuppressLowReturn_NonNormalPixel_AlwaysShows(string? type)
    {
        // An ARPA border or a doppler echo must never vanish behind
        // the clutter filter.
        await Assert.That(RadarSpokeMath.ShouldSuppressLowReturn(type, 2, 5, true)).IsFalse();
    }

    [Test]
    [Arguments(null)]
    [Arguments(int.MinValue)]
    [Arguments(0)]           // the DTO's value for a legend without mediumReturn
    [Arguments(1)]
    public async Task ShouldSuppressLowReturn_NoWeakBand_HidesNothing(int? mediumReturn)
    {
        await Assert.That(RadarSpokeMath.ShouldSuppressLowReturn("normal", 1, mediumReturn, true)).IsFalse();
    }

    [Test]
    public async Task ShouldSuppressLowReturn_MayaraLegend_HidesLowerThirdOnly()
    {
        // mayara builds 64 normal levels: mediumReturn = 21, the lower
        // third ramps up in blue. With the filter on bytes 1..20 hide;
        // byte 21 (blue fading into green) and everything stronger stay.
        await Assert.That(RadarSpokeMath.ShouldSuppressLowReturn("normal", 20, 21, true)).IsTrue();
        await Assert.That(RadarSpokeMath.ShouldSuppressLowReturn("normal", 21, 21, true)).IsFalse();
        await Assert.That(RadarSpokeMath.ShouldSuppressLowReturn("normal", 20, 21, false)).IsFalse();
        await Assert.That(RadarSpokeMath.ShouldSuppressLowReturn("normal", int.MaxValue, 21, true)).IsFalse();
    }

    [Test]
    [Arguments("normal", 0, 0)]              // no echo
    [Arguments("targetBorder", 0, 0)]        // byte 0 is no echo whatever the legend says
    [Arguments("normal", 1, 3)]
    [Arguments("normal", 15, 17)]
    [Arguments("normal", 197, 199)]          // Furuno: 252 normal levels, each above the last
    [Arguments("normal", 251, 253)]
    [Arguments("normal", 255, 257)]          // still below doppler
    [Arguments("dopplerApproaching", 17, 280)]
    [Arguments("dopplerReceding", 18, 280)]
    [Arguments("targetBorder", 16, 300)]
    [Arguments("history", 30, 1)]
    [Arguments("dopplerRain", 60, 1)]
    [Arguments(null, 9, 11)]                 // unknown type ranks as normal
    [Arguments("static", 9, 11)]
    public async Task PixelPriority_RanksLegendEntries(string? type, int index, int expected)
    {
        await Assert.That(RadarSpokeMath.PixelPriority(type, index)).IsEqualTo(expected);
    }

    [Test]
    public async Task PixelPriority_SmallTargetsBeatClutterAndTrails()
    {
        // The order that keeps a one-cell buoy or an ARPA border visible
        // when four range cells share one pixel.
        await Assert.That(RadarSpokeMath.PixelPriority("targetBorder", 16))
            .IsGreaterThan(RadarSpokeMath.PixelPriority("dopplerApproaching", 17));
        await Assert.That(RadarSpokeMath.PixelPriority("dopplerApproaching", 17))
            .IsGreaterThan(RadarSpokeMath.PixelPriority("normal", 255));
        await Assert.That(RadarSpokeMath.PixelPriority("normal", 1))
            .IsGreaterThan(RadarSpokeMath.PixelPriority("history", 30));
    }

    [Test]
    public async Task ParseHexRgba_ZeroAlpha_DistinguishedFromError()
    {
        // The Transparent constant is Rgba(0,0,0,0), but a valid
        // 8-digit parse with zero alpha should NOT collapse to
        // Transparent if RGB differ - that's the difference
        // between "parsed and intentionally transparent" and
        // "parser failed and returned the sentinel". Pin the
        // distinction so a future refactor of the parser's failure
        // path can't conflate them.
        var c = RadarSpokeMath.ParseHexRgba("#11223300");
        await Assert.That(c).IsEqualTo(new RadarSpokeMath.Rgba(0x11, 0x22, 0x33, 0x00));
        await Assert.That(c).IsNotEqualTo(RadarSpokeMath.Transparent);
    }
}

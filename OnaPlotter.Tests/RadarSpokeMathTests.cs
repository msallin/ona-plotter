using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the C# port of the radar overlay's pure-decision helpers
/// (<c>radarPaint.js</c> exports). The JS originals continue to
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
    [Arguments(-Math.PI / 2, 4096, 3072)]                   // west of north, wrapped
    [Arguments(2 * Math.PI, 4096, 0)]                       // a full turn
    [Arguments(-2 * Math.PI, 4096, 0)]
    [Arguments(1e12, 2048, 1834)]                           // an unwrapped feed's heading: no int overflow
    [Arguments(-1e12, 2048, 214)]
    [Arguments(double.NaN, 2048, 0)]
    [Arguments(double.PositiveInfinity, 2048, 0)]
    public async Task HeadingToSpokeOffset_WrapsIntoTheRevolution(double headingRad, int spokes, int expected)
    {
        await Assert.That(RadarSpokeMath.HeadingToSpokeOffset(headingRad, spokes)).IsEqualTo(expected);
    }

    [Test]
    public async Task ComputeSpokeIndexForOffset_AgreesWithThePerSpokeHeading()
    {
        // The per-frame offset path places every spoke where the per-spoke
        // heading path does, across headings, trims and both bearing rules.
        var rnd = new Random(7);
        for (int i = 0; i < 2000; i++)
        {
            int n = rnd.Next(2) == 0 ? 2048 : 360;
            uint angle = (uint)rnd.Next(n);
            uint? bearing = rnd.Next(3) == 0 ? null : (uint)rnd.Next(n);
            double? heading = rnd.Next(5) == 0 ? null : (rnd.NextDouble() - 0.5) * 20;
            bool trust = rnd.Next(2) == 0;
            int trim = rnd.Next(-40, 40);
            int expected = RadarSpokeMath.ComputeSpokeIndex(angle, bearing, heading, n, trust, trim);
            int actual = RadarSpokeMath.ComputeSpokeIndexForOffset(angle, bearing, RadarSpokeMath.HeadingOffset(heading, n), n, trust, trim);
            if (actual != expected) throw new InvalidOperationException($"#{i}: {actual} != {expected}");
            await Assert.That(RadarSpokeMath.PaintsWireBearing(bearing, trust, heading))
                .IsEqualTo(RadarSpokeMath.PaintsWireBearing(bearing, trust, heading is not null));
        }
        await Assert.That(RadarSpokeMath.HeadingOffset(null, 2048)).IsNull();
        await Assert.That(RadarSpokeMath.HeadingOffset(double.NaN, 2048)).IsNull();
        await Assert.That(RadarSpokeMath.HeadingOffset(Math.PI, 2048)).IsEqualTo(1024);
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

    [Test]
    [Arguments(2.5, 3.0)]
    [Arguments(-2.5, -2.0)]
    [Arguments(0.5, 1.0)]
    [Arguments(-0.5, 0.0)]
    [Arguments(0.49999999999999994, 0.0)]   // floor(x + 0.5) would give 1
    [Arguments(1.4999999999999998, 1.0)]
    [Arguments(-7.396, -7.0)]
    [Arguments(4503599627370497.0, 4503599627370497.0)]
    public async Task RoundHalfUp_IsJsMathRound(double x, double expected)
    {
        await Assert.That(RadarSpokeMath.RoundHalfUp(x)).IsEqualTo(expected);
    }

    [Test]
    public async Task HeadingToSpokeOffset_AHalfSpokeRoundsUp_AsTheJsDoes()
    {
        // 2.5 spokes of 2048: banker's rounding would give 2, the JS 3.
        double heading = 2.5 * 2 * Math.PI / 2048;
        await Assert.That(RadarSpokeMath.HeadingToSpokeOffset(heading, 2048)).IsEqualTo(3);
    }

    [Test]
    [Arguments(0.0, 2048, 0)]
    [Arguments(-1.3, 2048, -7)]          // -7.396
    [Arguments(90.0, 64, 16)]
    [Arguments(200.0, 64, 32)]           // clamped to 180
    [Arguments(-500.0, 64, -32)]
    [Arguments(double.NaN, 64, 0)]
    [Arguments(double.PositiveInfinity, 64, 0)]
    [Arguments(10.0, 0, 0)]
    public async Task BearingTrimSpokes_ClampsAndRounds(double degrees, int spokes, int expected)
    {
        await Assert.That(RadarSpokeMath.BearingTrimSpokes(degrees, spokes)).IsEqualTo(expected);
    }

    [Test]
    public async Task ComputeSpokeIndex_FollowsThePolicyOrder()
    {
        const int n = 64;
        // 1. Trusted wire bearing wins over own heading.
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(0, 32, Math.PI / 2, n, useWireBearing: true)).IsEqualTo(32);
        // 2. Own true heading: angle + heading (bow at 090, angle 0 -> east).
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(0, 0, Math.PI / 2, n, useWireBearing: false)).IsEqualTo(16);
        // 3. No heading: the wire bearing.
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(0, 16, null, n, useWireBearing: false)).IsEqualTo(16);
        // 4. Neither: no place.
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(16, null, null, n, useWireBearing: false)).IsEqualTo(-1);
        // Trusted bearing missing: own heading still places the spoke.
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(1, null, 0, n, useWireBearing: true)).IsEqualTo(1);
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    public async Task ComputeSpokeIndex_NonFiniteHeading_IsNoHeading(double heading)
    {
        // radarLayer.js's setBoatState reads a non-finite heading as null.
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(5, null, heading, 64, false)).IsEqualTo(-1);
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(5, 9, heading, 64, false)).IsEqualTo(9);
        await Assert.That(RadarSpokeMath.PaintsWireBearing(9, false, heading)).IsTrue();
    }

    [Test]
    public async Task ComputeSpokeIndex_TrimWrapsEveryPath()
    {
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(0, null, 0, 64, false, alignmentSpokes: -1)).IsEqualTo(63);
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(63, null, 0, 64, false, alignmentSpokes: 2)).IsEqualTo(1);
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(0, 0, null, 64, false, alignmentSpokes: -65)).IsEqualTo(63);
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(0, 63, null, 64, true, alignmentSpokes: 1)).IsEqualTo(0);
        // Realistic: 2048 spokes, bow at 090 (offset 512), trim -7.
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(100, null, Math.PI / 2, 2048, false, -7)).IsEqualTo(605);
    }

    [Test]
    public async Task ComputeSpokeIndex_Uint32Extremes_DoNotOverflow()
    {
        // uint.MaxValue = 4294967295 = 67108863 * 64 + 63.
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(uint.MaxValue, null, 0, 64, false, int.MaxValue))
            .IsEqualTo((int)(((long)uint.MaxValue + int.MaxValue) % 64));
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(0, uint.MaxValue, null, 64, false, int.MinValue))
            .IsEqualTo((int)((((long)uint.MaxValue + int.MinValue) % 64 + 64) % 64));
        await Assert.That(RadarSpokeMath.ComputeSpokeIndex(0, null, 0, 0, false)).IsEqualTo(-1);
    }

    [Test]
    [Arguments(null, false, 1.0, false)]
    [Arguments(5u, false, 1.0, false)]     // own heading wins by default
    [Arguments(5u, true, 1.0, true)]       // helm trusts the bearing
    [Arguments(5u, false, null, true)]     // no heading: the bearing places it
    [Arguments(null, true, null, false)]
    public async Task PaintsWireBearing_Cases(uint? bearing, bool trust, double? heading, bool expected)
    {
        await Assert.That(RadarSpokeMath.PaintsWireBearing(bearing, trust, heading)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0u, null, 64, false, true)]
    [Arguments(63u, null, 64, false, true)]
    [Arguments(64u, null, 64, false, false)]
    [Arguments(uint.MaxValue, null, 64, false, false)]
    [Arguments(5u, 64u, 64, false, true)]     // bearing not painted: not checked
    [Arguments(5u, 64u, 64, true, false)]
    [Arguments(5u, 63u, 64, true, true)]
    [Arguments(5u, null, 64, true, false)]    // painted bearing missing
    [Arguments(0u, null, 0, false, false)]
    public async Task SpokeInRange_Cases(uint angle, uint? bearing, int n, bool usesBearing, bool expected)
    {
        await Assert.That(RadarSpokeMath.SpokeInRange(angle, bearing, n, usesBearing)).IsEqualTo(expected);
    }
}

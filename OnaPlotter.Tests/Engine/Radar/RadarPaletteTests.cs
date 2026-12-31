using System.Text.Json;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// <see cref="RadarPalette"/>: legend colours, the clutter
/// filter, the fallback palette, zero alpha, short legends and the word
/// layout.
/// </summary>
public class RadarPaletteTests
{
    /// <summary>The paint tests' legend: 0 none, 1-2 weak blue, 3 green,
    /// 4 red, 5 border, 6 doppler, 7 history; mediumReturn 3.</summary>
    internal static RadarLegend TestLegend() => new()
    {
        MediumReturn = 3,
        Pixels =
        [
            Px("normal", 0x00, 0x00, 0x00, 0x00),
            Px("normal", 0x00, 0x00, 0xff, 0xff),
            Px("normal", 0x00, 0x00, 0xc0, 0xff),
            Px("normal", 0x00, 0xff, 0x00, 0xff),
            Px("normal", 0xff, 0x00, 0x00, 0xff),
            Px("targetBorder", 0xff, 0xff, 0xff, 0xff),
            Px("dopplerApproaching", 0xff, 0x00, 0xff, 0xff),
            Px("history", 0x80, 0x80, 0x80, 0xff),
        ],
    };

    internal static LegendPixel Px(string? type, byte r, byte g, byte b, byte a) =>
        new() { Type = type, Color = new RadarColor(r, g, b, a) };

    // Little-endian RGBA words: #ff0000ff -> 0xff0000ff, #0000ffff -> 0xffff0000.
    internal const uint Red = 0xff0000ff;
    internal const uint Blue = 0xffff0000;
    internal const uint White = 0xffffffff;

    [Test]
    public async Task LegendColours_AreLittleEndianRgbaWords()
    {
        var p = new RadarPalette(TestLegend(), clutterFilter: false);
        await Assert.That(p.Rgba[4]).IsEqualTo(Red);
        await Assert.That(p.Rgba[1]).IsEqualTo(Blue);
        await Assert.That(p.Rgba[5]).IsEqualTo(White);
        await Assert.That(p.Rgba[0]).IsEqualTo(0u);
    }

    [Test]
    public async Task EveryNormalReturnShows_ByDefault()
    {
        var p = new RadarPalette(TestLegend(), clutterFilter: false);
        await Assert.That(p.Rgba[1]).IsEqualTo(Blue);
        await Assert.That((int)p.Priority[1]).IsEqualTo(RadarSpokeMath.PixelPriority("normal", 1));
    }

    [Test]
    public async Task TheClutterFilter_HidesBytesBelowMediumReturnOnly()
    {
        var p = new RadarPalette(TestLegend(), clutterFilter: true);
        await Assert.That(p.Rgba[1]).IsEqualTo(0u);
        await Assert.That(p.Rgba[2]).IsEqualTo(0u);
        await Assert.That(p.Rgba[3]).IsNotEqualTo(0u);
        await Assert.That(p.Rgba[5]).IsNotEqualTo(0u);
        await Assert.That(p.Rgba[6]).IsNotEqualTo(0u);
        await Assert.That((int)p.Priority[1]).IsEqualTo(0);

        int version = p.Version;
        p.Set(p.Legend, clutterFilter: false);
        await Assert.That(p.Rgba[1]).IsEqualTo(Blue);
        await Assert.That(p.Version).IsEqualTo(version + 1);
    }

    [Test]
    public async Task TheFallbackPalette_TreatsBytes1To4AsWeak()
    {
        var p = new RadarPalette(null, clutterFilter: true);
        await Assert.That(p.Rgba[4]).IsEqualTo(0u);
        await Assert.That(p.Rgba[5]).IsNotEqualTo(0u);
        await Assert.That((int)p.Priority[16]).IsEqualTo(RadarSpokeMath.PixelPriority("targetBorder", 16));
        await Assert.That((int)p.Priority[17]).IsEqualTo(RadarSpokeMath.PixelPriority("dopplerApproaching", 17));
        await Assert.That((int)p.Priority[30]).IsEqualTo(RadarSpokeMath.PixelPriority("history", 30));
    }

    [Test]
    public async Task TheFallbackPalette_HasItsColours()
    {
        // As RGBA: #0000c8ff, #00c800ff, #c80000ff, #c8c8c8ff,
        // #c8c800ff, #90d0f0ff, history #ffffffff fading to #4d4d4dff.
        var p = new RadarPalette(null, clutterFilter: false);
        await Assert.That(p.Rgba[0]).IsEqualTo(0u);
        await Assert.That(p.Rgba[1]).IsEqualTo(0xffc80000u);
        await Assert.That(p.Rgba[9]).IsEqualTo(0xff00c800u);
        await Assert.That(p.Rgba[15]).IsEqualTo(0xff0000c8u);
        await Assert.That(p.Rgba[16]).IsEqualTo(0xffc8c8c8u);
        await Assert.That(p.Rgba[17]).IsEqualTo(0xff00c8c8u);
        await Assert.That(p.Rgba[18]).IsEqualTo(0xfff0d090u);
        await Assert.That(p.Rgba[19]).IsEqualTo(0xffffffffu);
        // i = 255: t = 236/237, v = round(255 * (1 - 0.7 * t)) = round(77.25) = 0x4d.
        await Assert.That(p.Rgba[255]).IsEqualTo(0xff4d4d4du);
        // Half way down the fade.
        await Assert.That(p.Rgba[137]).IsEqualTo(0xffa6a6a6u);
    }

    [Test]
    public async Task AZeroAlphaEntry_IsFullyTransparent()
    {
        var legend = new RadarLegend { Pixels = [Px("normal", 0, 0, 0, 0), Px("normal", 0x11, 0x22, 0x33, 0)] };
        var p = new RadarPalette(legend, clutterFilter: false);
        await Assert.That(p.Rgba[1]).IsEqualTo(0u);
        await Assert.That((int)p.Priority[1]).IsEqualTo(0);
    }

    [Test]
    public async Task BytesPastAShortLegend_KeepTheFallbackColourButRankAsNormal()
    {
        var p = new RadarPalette(TestLegend(), clutterFilter: false);
        await Assert.That((int)p.Priority[16]).IsEqualTo(RadarSpokeMath.PixelPriority("normal", 16));
        await Assert.That(p.Rgba[16]).IsEqualTo(0xffc8c8c8u);
    }

    [Test]
    public async Task BytesPastAShortLegend_AreWeakBelowItsMediumReturn()
    {
        var legend = TestLegend();
        legend.MediumReturn = 12;
        var p = new RadarPalette(legend, clutterFilter: true);
        await Assert.That((p.Rgba[11], p.Rgba[12] != 0)).IsEqualTo((0u, true));
    }

    // The fallback's weak band applies then, not the legend's mediumReturn.
    [Test]
    [Arguments("""{ "mediumReturn": 12 }""")]
    [Arguments("""{ "mediumReturn": 12, "pixels": null }""")]
    [Arguments("""{ "mediumReturn": 12, "pixels": [] }""")]
    public async Task ALegendWithoutPixels_IsTheFallbackPalette(string json)
    {
        var legend = JsonSerializer.Deserialize(json, SignalkJsonContext.Default.RadarLegend);
        var p = new RadarPalette(legend, clutterFilter: true);
        var fallback = new RadarPalette(null, clutterFilter: true);
        await Assert.That(p.Rgba.SequenceEqual(fallback.Rgba)).IsTrue();
        await Assert.That(p.Priority.SequenceEqual(fallback.Priority)).IsTrue();
    }

    [Test]
    public async Task ANullLegendEntry_IsTransparent()
    {
        var legend = new RadarLegend { Pixels = [Px("normal", 0, 0, 0, 0), null!, Px("normal", 1, 2, 3, 255)] };
        var p = new RadarPalette(legend, clutterFilter: false);
        await Assert.That(p.Rgba[1]).IsEqualTo(0u);
        await Assert.That(p.Rgba[2]).IsEqualTo(0xff030201u);
    }

    [Test]
    public async Task ALegendOver256Entries_IsCut()
    {
        var pixels = Enumerable.Range(0, 300).Select(i => Px("normal", (byte)i, 0, 0, 255)).ToArray();
        var p = new RadarPalette(new RadarLegend { Pixels = pixels }, clutterFilter: false);
        await Assert.That(p.Rgba.Length).IsEqualTo(256);
        await Assert.That(p.Rgba[255]).IsEqualTo(0xff0000ffu);
    }

    [Test]
    public async Task A256LevelLegend_RanksEveryLevelAboveTheLast()
    {
        // Furuno reports 252 normal levels; priorities need 16 bits.
        var pixels = new List<LegendPixel> { Px("normal", 0, 0, 0, 0) };
        for (int i = 1; i < 256; i++) pixels.Add(Px("normal", 0, 0xff, 0, 0xff));
        var p = new RadarPalette(new RadarLegend { Pixels = [.. pixels] }, clutterFilter: false);
        await Assert.That((int)p.Priority[255]).IsEqualTo(257);
        await Assert.That(p.Priority[255]).IsGreaterThan(p.Priority[197]);
    }
}

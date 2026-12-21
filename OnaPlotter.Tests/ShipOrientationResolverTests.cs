using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class ShipOrientationResolverTests
{
    private static double Rad(double deg) => deg * Math.PI / 180.0;
    private static double Deg(double rad) => rad * 180.0 / Math.PI;

    private static NavigationData NewNav(
        double? hdgTrue = null, double? hdgMag = null,
        double? cogTrue = null, double? cogMag = null,
        double? variation = null)
    {
        var d = new NavigationData();
        if (variation is double v) d.Apply("navigation.magneticVariation", v);
        if (hdgTrue is double ht) d.Apply("navigation.headingTrue", ht);
        if (hdgMag is double hm) d.Apply("navigation.headingMagnetic", hm);
        if (cogTrue is double ct) d.Apply("navigation.courseOverGroundTrue", ct);
        if (cogMag is double cm) d.Apply("navigation.courseOverGroundMagnetic", cm);
        return d;
    }

    // - Parse / ToSetting round-trip ------------------------------

    [Test]
    public async Task Parse_KnownStrings_RoundTrip()
    {
        await Assert.That(ShipOrientationResolver.Parse("headingTrue")).IsEqualTo(ShipOrientationSource.HeadingTrue);
        await Assert.That(ShipOrientationResolver.Parse("headingMagnetic")).IsEqualTo(ShipOrientationSource.HeadingMagnetic);
        await Assert.That(ShipOrientationResolver.Parse("cogTrue")).IsEqualTo(ShipOrientationSource.CogTrue);
        await Assert.That(ShipOrientationResolver.Parse("cogMagnetic")).IsEqualTo(ShipOrientationSource.CogMagnetic);
    }

    [Test]
    public async Task Parse_CaseInsensitive_AndCommonAliases()
    {
        await Assert.That(ShipOrientationResolver.Parse("HEADINGMAGNETIC")).IsEqualTo(ShipOrientationSource.HeadingMagnetic);
        await Assert.That(ShipOrientationResolver.Parse("hdgMag")).IsEqualTo(ShipOrientationSource.HeadingMagnetic);
        await Assert.That(ShipOrientationResolver.Parse("cogmag")).IsEqualTo(ShipOrientationSource.CogMagnetic);
    }

    [Test]
    public async Task Parse_UnknownOrEmpty_DefaultsToHeadingTrue()
    {
        await Assert.That(ShipOrientationResolver.Parse(null)).IsEqualTo(ShipOrientationSource.HeadingTrue);
        await Assert.That(ShipOrientationResolver.Parse("")).IsEqualTo(ShipOrientationSource.HeadingTrue);
        await Assert.That(ShipOrientationResolver.Parse("garbage")).IsEqualTo(ShipOrientationSource.HeadingTrue);
    }

    [Test]
    public async Task ToSetting_AllValues_RoundTrip()
    {
        foreach (var s in Enum.GetValues<ShipOrientationSource>())
        {
            await Assert.That(ShipOrientationResolver.Parse(ShipOrientationResolver.ToSetting(s))).IsEqualTo(s);
        }
    }

    // - ResolveTrue: the picked field, in true north ----------------

    [Test]
    public async Task ResolveTrue_PickedTrueField_ReturnsItUnchanged()
    {
        var d = NewNav(hdgTrue: 1.0, hdgMag: 1.5, cogTrue: 2.0, cogMag: 2.5, variation: Rad(10));
        await Assert.That(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingTrue, d)).IsEqualTo(1.0);
        await Assert.That(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.CogTrue, d)).IsEqualTo(2.0);
    }

    [Test]
    public async Task ResolveTrue_PickedMagneticField_IsCorrectedByVariation()
    {
        // The pick chooses the sensor, the chart stays true north:
        // magnetic 100° with 10° east variation draws at 110°.
        var d = NewNav(hdgTrue: Rad(50), hdgMag: Rad(100), cogTrue: Rad(60), cogMag: Rad(200), variation: Rad(10));
        await Assert.That(Deg(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingMagnetic, d)!.Value))
            .IsEqualTo(110).Within(1e-9);
        await Assert.That(Deg(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.CogMagnetic, d)!.Value))
            .IsEqualTo(210).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_WestVariationAcrossNorth_WrapsInto0To2Pi()
    {
        // Magnetic 5° with 10° west variation: 355° true, not -5°.
        var d = NewNav(hdgMag: Rad(5), variation: Rad(-10));
        var r = ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingMagnetic, d)!.Value;
        await Assert.That(Deg(r)).IsEqualTo(355).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_FluxgateHeadingWithVariation_DefaultPickDrawsTrue()
    {
        // Real-world: fluxgate compass (headingMagnetic only) plus a GPS
        // publishing variation, helm on the default Heading (True). The
        // icon was drawn at the magnetic heading, 10° off the true bow.
        var d = NewNav(hdgMag: Rad(100), cogTrue: Rad(95), variation: Rad(10));
        await Assert.That(Deg(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingTrue, d)!.Value))
            .IsEqualTo(110).Within(1e-9);
    }

    // - Smoothed COG means ---------------------------------------

    [Test]
    public async Task ResolveTrue_CogTruePick_UsesTheTrueMean()
    {
        var d = NewNav(cogTrue: 2.0);
        await Assert.That(ShipOrientationResolver.ResolveTrue(
            ShipOrientationSource.CogTrue, d, smoothedCogTrue: 1.95)).IsEqualTo(1.95);
    }

    [Test]
    public async Task ResolveTrue_CogMagneticPick_CorrectsTheMagneticMean()
    {
        var d = NewNav(cogMag: Rad(80), variation: Rad(-5));
        var r = ShipOrientationResolver.ResolveTrue(
            ShipOrientationSource.CogMagnetic, d, smoothedCogMagnetic: Rad(90));
        await Assert.That(Deg(r!.Value)).IsEqualTo(85).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_CogMagneticPickWithoutVariation_NeverTakesTheMagneticMeanForTrue()
    {
        // The magnetic step is skipped without a variation; the true step
        // must read the TRUE mean (or raw true COG), not the magnetic one.
        var d = NewNav(cogTrue: Rad(95), cogMag: Rad(90));
        var r = ShipOrientationResolver.ResolveTrue(
            ShipOrientationSource.CogMagnetic, d,
            smoothedCogTrue: null, smoothedCogMagnetic: Rad(90));
        await Assert.That(Deg(r!.Value)).IsEqualTo(95).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_StaleMean_FallsBackToTheRawField()
    {
        // A mean ages out while the boat lies still (null); the raw
        // value the server last published stands in.
        var d = NewNav(cogTrue: 2.0);
        await Assert.That(ShipOrientationResolver.ResolveTrue(
            ShipOrientationSource.CogTrue, d, smoothedCogTrue: null)).IsEqualTo(2.0);
    }

    [Test]
    public async Task ResolveTrue_Means_DoNotAffectHeadingPicks()
    {
        var d = NewNav(hdgTrue: 1.0);
        await Assert.That(ShipOrientationResolver.ResolveTrue(
            ShipOrientationSource.HeadingTrue, d, smoothedCogTrue: 99.0, smoothedCogMagnetic: 98.0)).IsEqualTo(1.0);
    }

    [Test]
    public async Task ResolveTrue_CogReachedAsFallback_ReadsTheLiveCog()
    {
        // Boat without a heading sensor on the default Heading (True)
        // pick: the icon follows the live COG through a turn, not the
        // 30 s mean that lags it.
        var d = NewNav(cogTrue: Rad(90), cogMag: Rad(80), variation: Rad(10));
        await Assert.That(Deg(ShipOrientationResolver.ResolveTrue(
            ShipOrientationSource.HeadingTrue, d, smoothedCogTrue: Rad(60), smoothedCogMagnetic: Rad(50))!.Value))
            .IsEqualTo(90).Within(1e-9);
        // CogTrue picked, no true COG: the magnetic fallback is live too.
        var m = NewNav(cogMag: Rad(80), variation: Rad(10));
        await Assert.That(Deg(ShipOrientationResolver.ResolveTrue(
            ShipOrientationSource.CogTrue, m, smoothedCogTrue: null, smoothedCogMagnetic: Rad(50))!.Value))
            .IsEqualTo(90).Within(1e-9);
    }

    // - Fallback chains ------------------------------------------

    [Test]
    public async Task ResolveTrue_HeadingTrueMissing_FallsBackToCorrectedHeadingMagnetic()
    {
        var d = NewNav(hdgMag: Rad(150), cogTrue: Rad(10), variation: Rad(3));
        await Assert.That(Deg(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingTrue, d)!.Value))
            .IsEqualTo(153).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_MagneticWithoutVariation_IsSkipped()
    {
        // No variation: the magnetic heading cannot be drawn on a true
        // chart, so the chain moves on to the true COG.
        var d = NewNav(hdgMag: Rad(150), cogTrue: Rad(10));
        await Assert.That(Deg(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingTrue, d)!.Value))
            .IsEqualTo(10).Within(1e-9);
        await Assert.That(Deg(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingMagnetic, d)!.Value))
            .IsEqualTo(10).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_HeadingFamilyMissing_FallsBackToCog()
    {
        var d = NewNav(cogTrue: 2.0, cogMag: 2.5, variation: 0.1);
        // HeadingTrue picked: HT -> HM -> CT -> CM. HT, HM null; lands at CT = 2.0.
        await Assert.That(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingTrue, d)).IsEqualTo(2.0);
        // HeadingMagnetic picked: HM -> HT -> CM -> CT. Lands at CM + variation.
        await Assert.That(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.HeadingMagnetic, d)!.Value)
            .IsEqualTo(2.6).Within(1e-12);
    }

    [Test]
    public async Task ResolveTrue_CogPickedButOnlyHdgPublished_FallsThroughCorrectly()
    {
        // CogMagnetic picked: CM -> CT -> HM -> HT. With hdgMag only,
        // the chain stops at HM, corrected.
        var d = NewNav(hdgMag: 1.5, variation: 0.25);
        await Assert.That(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.CogMagnetic, d)).IsEqualTo(1.75);
        // CogTrue picked: CT -> CM -> HT -> HM.
        await Assert.That(ShipOrientationResolver.ResolveTrue(ShipOrientationSource.CogTrue, d)).IsEqualTo(1.75);
    }

    [Test]
    public async Task ResolveTrue_OnlyMagneticFieldsWithoutVariation_IsNull()
    {
        // Nothing resolves to true north: no angle, rather than one off
        // by the variation.
        var d = NewNav(hdgMag: 1.5, cogMag: 2.5);
        foreach (var s in Enum.GetValues<ShipOrientationSource>())
        {
            await Assert.That(ShipOrientationResolver.ResolveTrue(s, d)).IsNull();
        }
    }

    [Test]
    public async Task ResolveTrue_NoneOfTheFieldsPublished_ReturnsNull()
    {
        var d = NewNav(variation: 0.1);
        foreach (var s in Enum.GetValues<ShipOrientationSource>())
        {
            await Assert.That(ShipOrientationResolver.ResolveTrue(s, d)).IsNull();
        }
    }

    [Test]
    public async Task ResolveTrue_UndefinedSource_UsesTheDefaultChain()
    {
        var d = NewNav(hdgTrue: 1.0, cogTrue: 2.0);
        await Assert.That(ShipOrientationResolver.ResolveTrue((ShipOrientationSource)99, d)).IsEqualTo(1.0);
    }
}

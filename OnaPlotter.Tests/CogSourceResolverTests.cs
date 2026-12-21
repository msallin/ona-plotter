using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The COG pick in its three readings: <see cref="CogSourceResolver.Resolve"/>
/// and <see cref="CogSourceResolver.ResolveReading"/> for readouts (the
/// helm's reference, with the T / M of the value shown) and
/// <see cref="CogSourceResolver.ResolveTrue"/> for what the chart draws.
/// </summary>
public class CogSourceResolverTests
{
    private static double Rad(double deg) => deg * Math.PI / 180.0;
    private static double Deg(double rad) => rad * 180.0 / Math.PI;

    private static NavigationData NewNav(double? cogTrue = null, double? cogMag = null, double? variation = null)
    {
        var d = new NavigationData();
        if (cogTrue is double t) d.Apply("navigation.courseOverGroundTrue", t);
        if (cogMag is double m) d.Apply("navigation.courseOverGroundMagnetic", m);
        if (variation is double v) d.Apply("navigation.magneticVariation", v);
        return d;
    }

    // - Parse / ToSetting ----------------------------------------

    [Test]
    public async Task ToSetting_AllValues_RoundTrip()
    {
        foreach (var s in Enum.GetValues<CogSource>())
        {
            await Assert.That(CogSourceResolver.Parse(CogSourceResolver.ToSetting(s))).IsEqualTo(s);
        }
    }

    [Test]
    public async Task Parse_UnknownOrEmpty_DefaultsToTrueSmoothed()
    {
        await Assert.That(CogSourceResolver.Parse(null)).IsEqualTo(CogSource.TrueSmoothed);
        await Assert.That(CogSourceResolver.Parse("garbage")).IsEqualTo(CogSource.TrueSmoothed);
        await Assert.That(CogSourceResolver.Parse(" MagLive ")).IsEqualTo(CogSource.MagneticRealtime);
    }

    // - Readout: Resolve / ResolveReading ------------------------

    [Test]
    public async Task ResolveReading_EachPick_ReturnsItsFieldAndReference()
    {
        var d = NewNav(cogTrue: 1.0, cogMag: 1.2, variation: 0.2);
        await Assert.That(CogSourceResolver.ResolveReading(CogSource.TrueSmoothed, d, 0.9, 1.1))
            .IsEqualTo(new DirectionReading(0.9, NorthReference.True));
        await Assert.That(CogSourceResolver.ResolveReading(CogSource.TrueRealtime, d, 0.9, 1.1))
            .IsEqualTo(new DirectionReading(1.0, NorthReference.True));
        await Assert.That(CogSourceResolver.ResolveReading(CogSource.MagneticSmoothed, d, 0.9, 1.1))
            .IsEqualTo(new DirectionReading(1.1, NorthReference.Magnetic));
        await Assert.That(CogSourceResolver.ResolveReading(CogSource.MagneticRealtime, d, 0.9, 1.1))
            .IsEqualTo(new DirectionReading(1.2, NorthReference.Magnetic));
    }

    [Test]
    public async Task ResolveReading_MagneticPickOnATrueOnlyServer_SaysTrue()
    {
        // The helm reads magnetic, the server publishes only true COG: the
        // number shown is true and its label must say so.
        var d = NewNav(cogTrue: 1.0);
        await Assert.That(CogSourceResolver.ResolveReading(CogSource.MagneticSmoothed, d, null, null))
            .IsEqualTo(new DirectionReading(1.0, NorthReference.True));
    }

    [Test]
    public async Task Resolve_IsTheReadingsValue_NeverCorrected()
    {
        // The readout stays in the helm's reference: no variation applied.
        var d = NewNav(cogMag: 1.2, variation: 0.2);
        await Assert.That(CogSourceResolver.Resolve(CogSource.MagneticRealtime, d, null, null)).IsEqualTo(1.2);
    }

    [Test]
    public async Task Resolve_NothingPublished_IsNull()
    {
        var d = NewNav(variation: 0.2);
        foreach (var s in Enum.GetValues<CogSource>())
        {
            await Assert.That(CogSourceResolver.Resolve(s, d, null, null)).IsNull();
            await Assert.That(CogSourceResolver.ResolveReading(s, d, null, null)).IsNull();
            await Assert.That(CogSourceResolver.ResolveTrue(s, d, null, null)).IsNull();
        }
    }

    // - Geometry: ResolveTrue ------------------------------------

    [Test]
    public async Task ResolveTrue_TruePick_IsUnchanged()
    {
        var d = NewNav(cogTrue: 1.0, cogMag: 1.2, variation: 0.2);
        await Assert.That(CogSourceResolver.ResolveTrue(CogSource.TrueSmoothed, d, 0.9, 1.1)).IsEqualTo(0.9);
        await Assert.That(CogSourceResolver.ResolveTrue(CogSource.TrueRealtime, d, 0.9, 1.1)).IsEqualTo(1.0);
    }

    [Test]
    public async Task ResolveTrue_MagneticPick_IsCorrectedByVariation()
    {
        // Helm on magnetic COG (the migrated preferMagneticCourse
        // default): magnetic mean 100°, variation 5° west -> 95° true.
        var d = NewNav(cogMag: Rad(101), variation: Rad(-5));
        await Assert.That(Deg(CogSourceResolver.ResolveTrue(CogSource.MagneticSmoothed, d, null, Rad(100))!.Value))
            .IsEqualTo(95).Within(1e-9);
        await Assert.That(Deg(CogSourceResolver.ResolveTrue(CogSource.MagneticRealtime, d, null, Rad(100))!.Value))
            .IsEqualTo(96).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_MagneticWithoutVariation_SkipsToTrue()
    {
        var d = NewNav(cogTrue: Rad(95), cogMag: Rad(90));
        await Assert.That(Deg(CogSourceResolver.ResolveTrue(CogSource.MagneticSmoothed, d, null, Rad(90))!.Value))
            .IsEqualTo(95).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_OnlyMagneticWithoutVariation_IsNull()
    {
        // Nothing drawn rather than a vector off by the variation.
        var d = NewNav(cogMag: Rad(90));
        foreach (var s in Enum.GetValues<CogSource>())
        {
            await Assert.That(CogSourceResolver.ResolveTrue(s, d, null, Rad(90))).IsNull();
        }
    }

    [Test]
    public async Task ResolveTrue_TruePickWithoutTrueCog_FallsBackToCorrectedMagnetic()
    {
        var d = NewNav(cogMag: Rad(358), variation: Rad(4));
        await Assert.That(Deg(CogSourceResolver.ResolveTrue(CogSource.TrueSmoothed, d, null, null)!.Value))
            .IsEqualTo(2).Within(1e-9);
    }

    [Test]
    public async Task ResolveTrue_StaleMean_FallsBackToTheRawField()
    {
        // The true mean has aged out (stationary): the raw true COG the
        // server last published is drawn.
        var d = NewNav(cogTrue: 1.0);
        await Assert.That(CogSourceResolver.ResolveTrue(CogSource.TrueSmoothed, d, null, null)).IsEqualTo(1.0);
    }
}

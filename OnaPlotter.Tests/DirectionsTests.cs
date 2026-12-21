using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="Directions"/>, the one place that converts, compares
/// and labels directions between true and magnetic north.
/// </summary>
public class DirectionsTests
{
    private const double D = Math.PI / 180;

    private static DirectionReading T(double deg) => new(deg * D, NorthReference.True);
    private static DirectionReading M(double deg) => new(deg * D, NorthReference.Magnetic);

    // - Normalize / conversions --------------------------------------

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(-0.1, 2 * Math.PI - 0.1)]
    [Arguments(2 * Math.PI, 0.0)]
    [Arguments(4 * Math.PI + 1, 1.0)]
    [Arguments(-1e-17, 0.0)]          // shifted remainder rounds to 2π: north
    public async Task Normalize_WrapsInto0To2Pi(double rad, double expected)
    {
        var r = Directions.Normalize(rad);
        await Assert.That(r).IsEqualTo(expected).Within(1e-12);
        await Assert.That(r).IsGreaterThanOrEqualTo(0.0);
        await Assert.That(r).IsLessThan(2 * Math.PI);
    }

    [Test]
    [Arguments(350.0, 15.0, 5.0)]
    [Arguments(10.0, -15.0, 355.0)]
    [Arguments(100.0, 0.0, 100.0)]
    public async Task MagneticToTrue_AddsTheVariation(double mag, double variation, double expected)
    {
        await Assert.That(Directions.MagneticToTrue(mag * D, variation * D) / D).IsEqualTo(expected).Within(1e-9);
    }

    [Test]
    [Arguments(5.0, 15.0, 350.0)]
    [Arguments(355.0, -15.0, 10.0)]
    public async Task TrueToMagnetic_SubtractsTheVariation(double tru, double variation, double expected)
    {
        await Assert.That(Directions.TrueToMagnetic(tru * D, variation * D) / D).IsEqualTo(expected).Within(1e-9);
    }

    [Test]
    public async Task Convert_SameReference_IsUnchangedWithOrWithoutVariation()
    {
        await Assert.That(Directions.Convert(T(10), NorthReference.True, null)).IsEqualTo(T(10));
        await Assert.That(Directions.Convert(M(10), NorthReference.Magnetic, 5 * D)).IsEqualTo(M(10));
    }

    [Test]
    public async Task Convert_AcrossReferences_UsesTheVariation()
    {
        var toTrue = Directions.Convert(M(100), NorthReference.True, 10 * D)!.Value;
        await Assert.That(toTrue.Reference).IsEqualTo(NorthReference.True);
        await Assert.That(toTrue.Rad / D).IsEqualTo(110).Within(1e-9);
        var toMag = Directions.Convert(T(110), NorthReference.Magnetic, 10 * D)!.Value;
        await Assert.That(toMag.Reference).IsEqualTo(NorthReference.Magnetic);
        await Assert.That(toMag.Rad / D).IsEqualTo(100).Within(1e-9);
    }

    [Test]
    public async Task Convert_AcrossReferencesWithoutVariation_IsNull()
    {
        await Assert.That(Directions.Convert(M(100), NorthReference.True, null)).IsNull();
        await Assert.That(Directions.Convert(T(100), NorthReference.Magnetic, null)).IsNull();
    }

    // - SignedDifference ---------------------------------------------

    [Test]
    public async Task SignedDifference_SameReference_IsShortestWayRound()
    {
        await Assert.That(Directions.SignedDifference(T(100), T(90), null)!.Value / D).IsEqualTo(10).Within(1e-9);
        await Assert.That(Directions.SignedDifference(T(5), T(355), null)!.Value / D).IsEqualTo(10).Within(1e-9);
        await Assert.That(Directions.SignedDifference(T(355), T(5), null)!.Value / D).IsEqualTo(-10).Within(1e-9);
        // Exactly opposite reads +180, inside (-180, 180].
        await Assert.That(Directions.SignedDifference(T(270), T(90), null)!.Value / D).IsEqualTo(180).Within(1e-9);
    }

    [Test]
    public async Task SignedDifference_AcrossReferences_ComparesInOne()
    {
        // COG 105°T against HDG 100°M with +10° variation: COG is 95°M.
        await Assert.That(Directions.SignedDifference(T(105), M(100), 10 * D)!.Value / D).IsEqualTo(-5).Within(1e-9);
        await Assert.That(Directions.SignedDifference(M(100), T(105), 10 * D)!.Value / D).IsEqualTo(5).Within(1e-9);
    }

    [Test]
    public async Task SignedDifference_AcrossReferencesWithoutVariation_IsNull()
    {
        await Assert.That(Directions.SignedDifference(T(105), M(100), null)).IsNull();
    }

    // - Show / ShownReference / Text -----------------------------------

    [Test]
    public async Task Show_PreferMagneticWithVariation_IsMagnetic()
    {
        var r = Directions.Show(95 * D, preferMagnetic: true, variationRad: 10 * D)!.Value;
        await Assert.That(r.Reference).IsEqualTo(NorthReference.Magnetic);
        await Assert.That(r.Rad / D).IsEqualTo(85).Within(1e-9);
    }

    [Test]
    public async Task Show_PreferMagneticWithoutVariation_IsTrue()
    {
        // A magnetic number without a variation would be a guess.
        await Assert.That(Directions.Show(95 * D, preferMagnetic: true, variationRad: null)).IsEqualTo(T(95));
        await Assert.That(Directions.Show(95 * D, preferMagnetic: true, variationRad: double.NaN)).IsEqualTo(T(95));
    }

    [Test]
    public async Task Show_PreferTrue_IsTrueEvenWithAVariation()
    {
        await Assert.That(Directions.Show(95 * D, preferMagnetic: false, variationRad: 10 * D)).IsEqualTo(T(95));
    }

    [Test]
    public async Task Show_WrapsAcrossNorth()
    {
        // 5°T with 10° east variation is 355°M.
        var r = Directions.Show(5 * D, preferMagnetic: true, variationRad: 10 * D)!.Value;
        await Assert.That(r.Rad / D).IsEqualTo(355).Within(1e-9);
    }

    [Test]
    public async Task Show_NullOrNonFinite_IsNull()
    {
        await Assert.That(Directions.Show(null, true, 0.1)).IsNull();
        await Assert.That(Directions.Show(double.NaN, true, 0.1)).IsNull();
        await Assert.That(Directions.Show(double.PositiveInfinity, false, null)).IsNull();
    }

    [Test]
    public async Task ShownReference_AndItsWireForm()
    {
        var mag = Directions.ShownReference(true, 12 * D);
        await Assert.That(mag.Reference).IsEqualTo(NorthReference.Magnetic);
        await Assert.That(mag.ToWire().Suffix).IsEqualTo("M");
        await Assert.That(mag.ToWire().OffsetDeg).IsEqualTo(-12).Within(1e-9);
        var tru = Directions.ShownReference(true, null);
        await Assert.That(tru.ToWire()).IsEqualTo(new ShownReferenceWire("T", 0));
        await Assert.That(Directions.ShownReference(false, 12 * D).ToWire()).IsEqualTo(new ShownReferenceWire("T", 0));
    }

    [Test]
    public async Task Text_RoundsLikeTheHudAndCarriesTheReference()
    {
        await Assert.That(Directions.Text(M(99.6))).IsEqualTo("100°M");
        await Assert.That(Directions.Text(T(359.6))).IsEqualTo("0°T");
        await Assert.That(Directions.Text(null)).IsEqualTo("--°");
    }

    // - Review round: allocation-free labels, quantised reference ---------

    [Test]
    public async Task Text_EveryWholeDegree_BothReferences()
    {
        for (int deg = 0; deg < 360; deg++)
        {
            await Assert.That(Directions.Text(T(deg))).IsEqualTo($"{deg}°T");
            await Assert.That(Directions.Text(M(deg))).IsEqualTo($"{deg}°M");
        }
    }

    [Test]
    public async Task Text_IsInterned_SameInstanceEveryCall()
    {
        await Assert.That(ReferenceEquals(Directions.Text(M(123.2)), Directions.Text(M(122.6)))).IsTrue();
    }

    [Test]
    public async Task Text_UndefinedReference_Throws()
    {
        await Assert.That(() => Directions.Text(new DirectionReading(0, (NorthReference)9)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Labels_For200Targets_AllocateNothing()
    {
        // An AIS push labels COG / HDG / BRG for every target, the frame
        // the popup readout: none of it may build strings.
        var labeller = new TargetLabeller(Directions.ShownReference(true, 12 * D));
        Action labelOneTarget = labeller.LabelNext;

        // One call labels one target; 200 calls a busy harbour's push.
        long allocated = Allocations.MinOf(labelOneTarget, iterations: 200, warmUp: 500, rounds: 5);

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(labeller.Sink).IsGreaterThan(0);
    }

    /// <summary>The per-target work of a push: COG, HDG and BRG text plus
    /// both resolvers. A class so the measured delegate captures nothing
    /// new per call; <see cref="Sink"/> keeps the results observable.</summary>
    private sealed class TargetLabeller(ShownReference shown)
    {
        private readonly NavigationData _nav = NavWithBothCogs();
        private int _i;
        public long Sink { get; private set; }

        public void LabelNext()
        {
            double rad = (_i++ % 200) * 0.031;
            Sink += shown.Text(rad).Length + shown.Text(rad + 1).Length + shown.Text(rad + 2).Length;
            Sink += CogSourceResolver.ResolveTrue(CogSource.MagneticSmoothed, _nav, null, null) is null ? 0 : 1;
            Sink += ShipOrientationResolver.ResolveTrue(ShipOrientationSource.CogMagnetic, _nav) is null ? 0 : 1;
        }

        private static NavigationData NavWithBothCogs()
        {
            var nav = new NavigationData();
            nav.Apply("navigation.courseOverGroundTrue", 1.0);
            nav.Apply("navigation.courseOverGroundMagnetic", 1.2);
            return nav;
        }
    }

    [Test]
    [Arguments(-0.4, "0°T")]
    [Arguments(-0.5, "0°T")]      // wrapped to 359.5 first, then rounded half up: 0 (directionLabel.js agrees)
    [Arguments(-0.6, "359°T")]
    [Arguments(359.5, "0°T")]
    [Arguments(359.4, "359°T")]
    [Arguments(89.5, "90°T")]
    [Arguments(450.0, "90°T")]
    public async Task Text_OfShow_MatchesTheJsProbeValues(double trueDeg, string expected)
    {
        await Assert.That(Directions.ShownReference(false, null).Text(trueDeg * D)).IsEqualTo(expected);
    }

    [Test]
    public async Task ShownReference_QuantisesTheVariationTo0_01Deg()
    {
        // Float noise on a variation published every second must not count
        // as a new reference (every AIS popup would be rebuilt).
        var a = Directions.ShownReference(true, 12.3 * D);
        var b = Directions.ShownReference(true, 12.3 * D + 1e-9);
        await Assert.That(a).IsEqualTo(b);
        await Assert.That(a.OffsetRad / D).IsEqualTo(-12.3).Within(1e-9);
        var c = Directions.ShownReference(true, 12.304 * D);
        await Assert.That(c.OffsetRad / D).IsEqualTo(-12.30).Within(1e-9);
        var d = Directions.ShownReference(true, 12.306 * D);
        await Assert.That(d.OffsetRad / D).IsEqualTo(-12.31).Within(1e-9);
    }

    [Test]
    public async Task Reading_NullOrNonFinite_IsNull()
    {
        await Assert.That(Directions.Reading(null, NorthReference.True)).IsNull();
        await Assert.That(Directions.Reading(double.NaN, NorthReference.Magnetic)).IsNull();
        await Assert.That(Directions.Reading(1.0, NorthReference.Magnetic)).IsEqualTo(M(1.0 / D));
    }
}

using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the presentation rules <see cref="AisLayerController"/> stamps on
/// every AIS payload: name fallbacks, colour precedence, label and
/// overlay visibility, popup rounding.
/// </summary>
public class AisVesselPresentationTests
{
    // - DisplayName (chart label) ---------------------------------

    [Test]
    [Arguments("Aurora", "244123456", false, "Aurora")]
    [Arguments("Aurora", "244123456", true, "★ Aurora")]
    [Arguments(null, "244123456", false, "244123456")]
    [Arguments("", "244123456", true, "★ 244123456")]
    public async Task DisplayName_NameThenMmsi_BuddyStarred(string? name, string? mmsi, bool buddy, string expected)
    {
        await Assert.That(AisVesselPresentation.DisplayName(name, mmsi, buddy)).IsEqualTo(expected);
    }

    [Test]
    public async Task DisplayName_NoNameNoMmsi_IsNull()
    {
        // Radar ARPA tracks have neither: no label is drawn.
        await Assert.That(AisVesselPresentation.DisplayName(null, "", true)).IsNull();
    }

    // - Name and title -------------------------------------------

    [Test]
    [Arguments("Aurora", "ZZZ1", "244123456", "Aurora")]
    [Arguments(null, "ZZZ1", "244123456", "ZZZ1")]
    [Arguments(" ", "", "244123456", "MMSI 244123456")]
    [Arguments(null, null, " ", null)]
    public async Task NameOf_NameCallsignMmsi(string? name, string? callsign, string? mmsi, string? expected)
    {
        await Assert.That(AisVesselPresentation.NameOf(name, callsign, mmsi)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Aurora", false, "Aurora")]
    [Arguments("Aurora", true, "★ Aurora")]
    [Arguments(null, false, "Unknown")]
    [Arguments(null, true, "★ Unknown")]
    public async Task Title_IsTheNameOrUnknown_BuddyStarred(string? name, bool buddy, string expected)
    {
        await Assert.That(AisVesselPresentation.Title(name, null, null, buddy)).IsEqualTo(expected);
    }

    // - Subtitle -------------------------------------------------

    [Test]
    public async Task Subtitle_AllParts()
    {
        // Typical class A target with full static data.
        await Assert.That(AisVesselPresentation.Subtitle("538071935", "V7A6238", "Sailing", 12.5, 4.2, Unit.Meters))
            .IsEqualTo("MMSI 538071935 · Call V7A6238 · Sailing · 12.5 × 4.2 m");
    }

    [Test]
    [Arguments(12.5, 4.2, "12.5 × 4.2 m")]
    [Arguments(32.0, null, "L 32.0 m")]
    [Arguments(null, 6.24, "B 6.2 m")]
    [Arguments(null, null, null)]
    [Arguments(double.NaN, double.PositiveInfinity, null)]
    public async Task Dimensions_NameWhatIsKnown(double? loa, double? beam, string? expected) =>
        await Assert.That(AisVesselPresentation.Dimensions(loa, beam, Unit.Meters)).IsEqualTo(expected);

    [Test]
    public async Task Subtitle_NonFiniteDimensionsIgnored_NothingKnownIsNull()
    {
        await Assert.That(AisVesselPresentation.Subtitle(null, "", null, double.NaN, double.PositiveInfinity, Unit.Meters)).IsNull();
    }

    // - Colour roles ---------------------------------------------

    [Test]
    [Arguments(false, false, false, AisTone.Ship)]
    [Arguments(false, false, true, AisTone.Danger)]
    [Arguments(false, true, false, AisTone.Buddy)]
    [Arguments(false, true, true, AisTone.Danger)]
    [Arguments(true, false, false, AisTone.Radar)]
    [Arguments(true, false, true, AisTone.Danger)]
    [Arguments(true, true, false, AisTone.Radar)]
    public async Task MarkerTone_AlarmThenRadarThenBuddyThenShip(bool radar, bool buddy, bool alarm, AisTone expected)
    {
        await Assert.That(AisVesselPresentation.MarkerTone(radar, buddy, alarm)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false, false, AisTone.Ship)]
    [Arguments(false, true, AisTone.Buddy)]
    [Arguments(true, false, AisTone.Radar)]
    [Arguments(true, true, AisTone.Radar)]
    public async Task VectorTone_NeverDanger(bool radar, bool buddy, AisTone expected)
    {
        await Assert.That(AisVesselPresentation.VectorTone(radar, buddy)).IsEqualTo(expected);
    }

    // - Label --------------------------------------------------------

    [Test]
    [Arguments(10, false)] // fresh
    [Arguments(900, true)] // a buddy keeps its label when stale
    public async Task Label_NamedTarget_Declutters(int ageSeconds, bool buddy)
    {
        await Assert.That(AisVesselPresentation.Label(true, ageSeconds, 300, false, buddy)).IsEqualTo(AisLabel.Declutter);
    }

    [Test]
    public async Task Label_HiddenAtAndPastInactiveThreshold()
    {
        await Assert.That(AisVesselPresentation.Label(true, 299.9, 300, false, false)).IsEqualTo(AisLabel.Declutter);
        await Assert.That(AisVesselPresentation.Label(true, 300, 300, false, false)).IsEqualTo(AisLabel.Hidden);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(299.9)]
    [Arguments(300.0)]
    [Arguments(86_400.0)]
    public async Task Label_Beacon_Always_HoweverOld(double ageSeconds)
    {
        // A SART in a life raft, fresh or last heard a day ago: its name
        // stays through harbour mode, labels off and the overview zoom.
        await Assert.That(AisVesselPresentation.Label(true, ageSeconds, 300, true, false)).IsEqualTo(AisLabel.Always);
        await Assert.That(AisVesselPresentation.Label(true, ageSeconds, 300, true, true)).IsEqualTo(AisLabel.Always);
    }

    [Test]
    public async Task Label_NoName_Hidden()
    {
        await Assert.That(AisVesselPresentation.Label(false, 0, 300, true, true)).IsEqualTo(AisLabel.Hidden);
        await Assert.That(AisVesselPresentation.Label(false, 0, 300, false, false)).IsEqualTo(AisLabel.Hidden);
    }

    // - CPA overlay ----------------------------------------------

    [Test]
    [Arguments(Cpa.Threat.Alarm, AisCpaOverlay.Alarm)]
    [Arguments(Cpa.Threat.Warn, AisCpaOverlay.Warn)]
    [Arguments(Cpa.Threat.None, AisCpaOverlay.None)]
    public async Task CpaOverlay_FollowsThreatForClosingTarget(Cpa.Threat threat, AisCpaOverlay expected)
    {
        await Assert.That(AisVesselPresentation.CpaOverlay(threat, 4.0, true)).IsEqualTo(expected);
    }

    [Test]
    public async Task CpaOverlay_NoneWhenNotClosingOrNoPoint()
    {
        await Assert.That(AisVesselPresentation.CpaOverlay(Cpa.Threat.Alarm, 0.0, true)).IsEqualTo(AisCpaOverlay.None);
        await Assert.That(AisVesselPresentation.CpaOverlay(Cpa.Threat.Alarm, -1.0, true)).IsEqualTo(AisCpaOverlay.None);
        await Assert.That(AisVesselPresentation.CpaOverlay(Cpa.Threat.Alarm, null, true)).IsEqualTo(AisCpaOverlay.None);
        await Assert.That(AisVesselPresentation.CpaOverlay(Cpa.Threat.Alarm, 4.0, false)).IsEqualTo(AisCpaOverlay.None);
    }

    // - Rotation + rounding --------------------------------------

    [Test]
    public async Task RotationRad_CogThenHeading_SartUnrotated()
    {
        await Assert.That(AisVesselPresentation.RotationRad(false, 1.0, 2.0)).IsEqualTo(1.0);
        await Assert.That(AisVesselPresentation.RotationRad(false, null, 2.0)).IsEqualTo(2.0);
        await Assert.That(AisVesselPresentation.RotationRad(false, null, null)).IsNull();
        await Assert.That(AisVesselPresentation.RotationRad(true, 1.0, 2.0)).IsNull();
        await Assert.That(AisVesselPresentation.RotationRad(false, null, double.NaN)).IsNull();
        await Assert.That(AisVesselPresentation.RotationRad(false, null, double.PositiveInfinity)).IsNull();
    }


    [Test]
    public async Task Round_AwayFromZero_NullAndNonFiniteToNull()
    {
        await Assert.That(AisVesselPresentation.Round(0.125, 2)).IsEqualTo(0.13);
        await Assert.That(AisVesselPresentation.Round(2.5, 0)).IsEqualTo(3.0);
        await Assert.That(AisVesselPresentation.Round(null, 1)).IsNull();
        await Assert.That(AisVesselPresentation.Round(double.PositiveInfinity, 1)).IsNull();
    }

    [Test]
    public async Task Subtitle_InFeet() =>
        await Assert.That(AisVesselPresentation.Subtitle(null, null, null, 12.5, 4.2, Unit.Feet)).IsEqualTo("41.0 × 13.8 ft");
}

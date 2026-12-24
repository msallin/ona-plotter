using OnaPlotter.Models;

namespace OnaPlotter.Tests.Models;

/// <summary>
/// Unit tests for the auto-toggle decision rule. The rule is the
/// only behaviour Map.razor relies on, so pinning every cell of the
/// (status, overlayOn, userDisabled) truth table here lets the
/// callsite stay a thin loop with no test scaffolding required.
///
/// Behaviour summary the rule implements:
///   - Transmit + overlay-off + not-user-disabled  -> Enable (auto-tick)
///   - Transmit + overlay-off + user-disabled       -> NoOp   (sticky off honoured)
///   - Transmit + overlay-on                        -> NoOp   (already painting)
///   - Standby  + overlay-on                        -> Disable (tear down empty canvas)
///   - Standby  + overlay-off                       -> NoOp   (nothing to do)
///   - Null status (live state unreadable)            -> NoOp   (never toggles)
///   - Warming / preparing                          -> NoOp   (open overlay waits for spokes)
///   - Any other non-transmit status treated as standby.
/// </summary>
public class RadarOverlayAutoToggleTests
{
    [Test]
    public async Task Transmit_With_Overlay_Off_And_No_User_Override_Enables()
    {
        var action = RadarOverlayAutoToggle.Decide("transmit", overlayOn: false, userDisabled: false);
        await Assert.That(action).IsEqualTo(RadarOverlayAction.Enable);
    }

    [Test]
    [Arguments("transmit", false, true)] // a deliberate untick sticks while the radar transmits
    [Arguments("transmit", true, false)] // already on
    [Arguments("standby", false, false)] // already off
    public async Task NothingToDo(string status, bool on, bool disabled)
    {
        var action = RadarOverlayAutoToggle.Decide(status, overlayOn: on, userDisabled: disabled);
        await Assert.That(action).IsEqualTo(RadarOverlayAction.NoOp);
    }

    /// <summary>The overlay comes back on the next transmit without a new tick, and no
    /// reconnect loop runs on a stream without data.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)] // the sticky off only blocks the automatic on
    public async Task Standby_With_Overlay_On_Disables(bool userDisabled)
    {
        var action = RadarOverlayAutoToggle.Decide("standby", overlayOn: true, userDisabled: userDisabled);
        await Assert.That(action).IsEqualTo(RadarOverlayAction.Disable);
    }

    [Test]
    public async Task Status_Comparison_Is_Case_Insensitive()
    {
        // Spec says "transmit" lowercase but providers have been
        // observed shouting it ("TRANSMIT") and title-casing it.
        await Assert.That(RadarOverlayAutoToggle.Decide("TRANSMIT", false, false))
            .IsEqualTo(RadarOverlayAction.Enable);
        await Assert.That(RadarOverlayAutoToggle.Decide("Transmit", false, false))
            .IsEqualTo(RadarOverlayAction.Enable);
    }

    [Test]
    public async Task Null_Status_Never_Toggles()
    {
        // A /state read that failed on flaky wifi (or a provider
        // without state) mustn't start an overlay, nor tear down the
        // radar picture the helm is looking at.
        await Assert.That(RadarOverlayAutoToggle.Decide(null, false, false))
            .IsEqualTo(RadarOverlayAction.NoOp);
        await Assert.That(RadarOverlayAutoToggle.Decide(null, true, false))
            .IsEqualTo(RadarOverlayAction.NoOp);
        await Assert.That(RadarOverlayAutoToggle.Decide(null, true, true))
            .IsEqualTo(RadarOverlayAction.NoOp);
    }

    [Test]
    public async Task Unknown_Status_Treated_As_Not_Transmitting()
    {
        // A reported status other than transmit or warming (off, an
        // unrecognised provider string) doesn't start an overlay and
        // tears down one that's on.
        await Assert.That(RadarOverlayAutoToggle.Decide("off", true, false))
            .IsEqualTo(RadarOverlayAction.Disable);
        await Assert.That(RadarOverlayAutoToggle.Decide("fault", true, false))
            .IsEqualTo(RadarOverlayAction.Disable);
        await Assert.That(RadarOverlayAutoToggle.Decide("fault", false, false))
            .IsEqualTo(RadarOverlayAction.NoOp);
    }

    [Test]
    [Arguments("warming")]
    [Arguments("WARMING")]
    [Arguments("preparing")]
    public async Task Warming_Keeps_An_Open_Overlay(string status)
    {
        // The helm hit Transmit on another MFD: the radar passes through
        // warm-up. An overlay that is open stays open (the canvas fills
        // once spokes arrive), and none is opened before transmit.
        await Assert.That(RadarOverlayAutoToggle.Decide(status, true, false))
            .IsEqualTo(RadarOverlayAction.NoOp);
        await Assert.That(RadarOverlayAutoToggle.Decide(status, true, true))
            .IsEqualTo(RadarOverlayAction.NoOp);
        await Assert.That(RadarOverlayAutoToggle.Decide(status, false, false))
            .IsEqualTo(RadarOverlayAction.NoOp);
    }

    [Test]
    public async Task Status_With_Surrounding_Whitespace_Is_Not_Transmitting()
    {
        // Spec mandates the literal "transmit" but a server might
        // trim-fail and ship "transmit\n" or " transmit". The compare
        // is OrdinalIgnoreCase WITHOUT trim, so anything but the bare
        // word forces the safe direction (no auto-enable; require an
        // explicit user click). This pins the behaviour so future
        // maintainers see the trim-skip is deliberate.
        await Assert.That(RadarOverlayAutoToggle.Decide("transmit\n", false, false))
            .IsEqualTo(RadarOverlayAction.NoOp);
        await Assert.That(RadarOverlayAutoToggle.Decide(" transmit", false, false))
            .IsEqualTo(RadarOverlayAction.NoOp);
        await Assert.That(RadarOverlayAutoToggle.Decide("transmit ", false, false))
            .IsEqualTo(RadarOverlayAction.NoOp);
    }
}

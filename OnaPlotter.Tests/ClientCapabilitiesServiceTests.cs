using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the slow-client heuristic that drives Leaflet's preferCanvas,
/// detectRetina, AIS-during-drag gating. The pure rule moved out of
/// <c>leafletInterop.js::initMap</c> into
/// <see cref="ClientCapabilitiesService.ResolveIsSlowClient"/>; these
/// tests guard against accidental regressions when the regex or core
/// threshold gets tweaked.
/// </summary>
public class ClientCapabilitiesServiceTests
{
    [Test]
    [Arguments(8, "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) ...")] // desktop
    [Arguments(0, "")] // a browser that hides both
    [Arguments(8, null)] // no user agent: the cores decide
    [Arguments(5, "Mozilla/5.0 (Linux; Android 13)")] // just over the limit of 4
    // "harmful" holds "arm", which must be a word
    [Arguments(8, "Mozilla/5.0 (Windows; harmful-extension/1.0)")]
    public async Task EnoughCores_AndNoArm_IsFast(int cores, string? userAgent)
    {
        bool slow = ClientCapabilitiesService.ResolveIsSlowClient(cores, userAgent);
        await Assert.That(slow).IsFalse();
    }

    [Test]
    [Arguments(4, "Mozilla/5.0 (X11; Linux x86_64) ...")] // a Pi 4: exactly on the limit
    // ARM alone is enough: compositing is the bottleneck, not cores
    [Arguments(8, "Mozilla/5.0 (Linux; armv7l) ...")]
    [Arguments(8, "Chromium/116.0 Raspberry Pi OS")] // Raspbian's Chromium
    [Arguments(8, "Mozilla/5.0 (Linux; ARM; Tizen/4.0)")] // in capitals
    public async Task FewCores_OrArm_IsSlow(int cores, string userAgent)
    {
        bool slow = ClientCapabilitiesService.ResolveIsSlowClient(cores, userAgent);
        await Assert.That(slow).IsTrue();
    }
}

using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;
using static OnaPlotter.Tests.Services.Radar.RadarOverlayManagerTests;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// Which capabilities count as usable, and what is left of a fetch that ended
/// with the page. When the manager fetches is in
/// <see cref="RadarOverlayManagerTests"/>.
/// </summary>
public class RadarCapabilitiesCacheTests
{
    [Test]
    public async Task A_Body_Is_Provisional_Without_Geometry_A_Maximum_Or_Any_Range_List()
    {
        await Assert.That(RadarCapabilitiesCache.IsProvisional(FullCaps())).IsFalse();
        await Assert.That(RadarCapabilitiesCache.IsProvisional(new RadarCapabilities())).IsTrue();

        var noGeometry = FullCaps();
        noGeometry.SpokesPerRevolution = 0;
        await Assert.That(RadarCapabilitiesCache.IsProvisional(noGeometry)).IsTrue();

        var noLength = FullCaps();
        noLength.MaxSpokeLength = 0;
        await Assert.That(RadarCapabilitiesCache.IsProvisional(noLength)).IsTrue();

        var noMaxRange = FullCaps();
        noMaxRange.MaxRange = 0;
        await Assert.That(RadarCapabilitiesCache.IsProvisional(noMaxRange)).IsTrue();

        var noRanges = FullCaps();
        noRanges.SupportedRanges = [];
        await Assert.That(RadarCapabilitiesCache.IsProvisional(noRanges)).IsTrue();
        noRanges.Controls["range"] = new ControlDefinition();
        await Assert.That(RadarCapabilitiesCache.IsProvisional(noRanges)).IsTrue();

        // A range control's validValues stand in for supportedRanges.
        var rangesFromControl = FullCaps();
        rangesFromControl.SupportedRanges = [];
        rangesFromControl.Controls["range"] = new ControlDefinition { ValidValues = [1852, 3704] };
        await Assert.That(RadarCapabilitiesCache.IsProvisional(rangesFromControl)).IsFalse();
    }

    [Test]
    public async Task A_Joined_Fetch_That_Ended_With_Its_Page_Is_Made_Again_At_Once()
    {
        var api = new FakeRadarApi();
        var cache = new RadarCapabilitiesCache(api, new FakeBaseUrl(), TestClock.New(), NullLogger.Instance);
        var answer = new TaskCompletionSource();
        api.CapsGate = answer.Task;
        using var page = new CancellationTokenSource();
        var started = cache.PrefetchAsync(["nav1"], joinRunning: false, page.Token);
        var joined = cache.PrefetchAsync(["nav1"], joinRunning: true, CancellationToken.None);
        await Assert.That(cache.IsFetching("nav1")).IsTrue();

        page.Cancel();
        answer.SetCanceled(page.Token);

        await Assert.That(async () => await started).Throws<OperationCanceledException>();
        await joined;
        await Assert.That(cache.Values).IsEmpty();
        await Assert.That(cache.IsFetching("nav1")).IsFalse();

        api.CapsGate = null;
        await cache.PrefetchAsync(["nav1"], joinRunning: false, CancellationToken.None);
        await Assert.That(cache.Values.Keys).IsEquivalentTo(["nav1"]);
    }

    [Test]
    public async Task A_Failure_Of_A_Radar_That_Is_Gone_Does_Not_Hold_Up_The_Next_Of_Its_Id()
    {
        var api = new FakeRadarApi();
        var cache = new RadarCapabilitiesCache(api, new FakeBaseUrl(), TestClock.New(), NullLogger.Instance);
        api.CapsByRadar["gone"] = api.CapsByRadar["kept"] = null;
        await cache.PrefetchAsync(["gone", "kept"], joinRunning: false, CancellationToken.None);
        api.CapsByRadar.Clear();

        cache.Keep(new HashSet<string> { "kept" });
        await cache.PrefetchAsync(["gone", "kept"], joinRunning: false, CancellationToken.None);

        await Assert.That(cache.Values.Keys).IsEquivalentTo(["gone"]);
    }
}

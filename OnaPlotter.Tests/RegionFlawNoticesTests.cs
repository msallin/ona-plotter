using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Resources;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests;

/// <summary>What the helm is told of the hazard areas the server has and Ona
/// cannot use, and that it is said once.</summary>
public class RegionFlawNoticesTests
{
    private static readonly double[][] Ring = [[47.4, 8.5], [47.5, 8.5], [47.5, 8.6]];

    private readonly FakeRegionApi _server = new();
    private readonly ToastService _toasts = new(TestClock.New());
    private readonly RecordingLogger<RegionFlawNotices> _log = new();
    private readonly ResourceStore _store;

    public RegionFlawNoticesTests() => _store = new ResourceStore(new FakeRouteApi(), new FakeWaypointApi(),
        new FakeNoteApi(), _server, ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance, TestClock.New());

    [After(Test)]
    public async Task DisposeStore() => await _store.DisposeAsync();

    private RegionFlawNotices Start() => new(_store, _toasts, _log);

    private Task Serve(params SignalkRegion[] regions)
    {
        _server.Regions.Clear();
        _server.Regions.AddRange(regions);
        return _store.RefreshAllAsync();
    }

    private void Tap() => _toasts.Dismiss(_toasts.Active.Single().Id);

    private static SignalkRegion Missing(string? name = "Reef", bool isHazard = true, string id = "g1") =>
        new() { Id = id, Name = name, IsHazard = isHazard };

    private static SignalkRegion Without(params string[] outlines) =>
        new() { Id = "g1", Name = "Reef", IsHazard = true, OuterRings = [Ring], UnreadOutlines = outlines };

    [Test]
    public async Task AHazardWithoutAnOutline_IsToldOnce_AlsoWhenItWasReadBefore()
    {
        await Serve(Missing());
        using var notices = Start();

        await Assert.That(_toasts.Active.Single().IsPinned).IsTrue();
        await Assert.That(_toasts.Active.Single().Message)
            .Contains("The hazard area Reef is not on the chart and gives no alarm");

        // A new name is shown, but does not bring a tapped notice back.
        await Serve(Missing("Rocks"));
        await Assert.That(_toasts.Active.Single().Message).Contains("The hazard area Rocks");
        Tap();
        await Serve(Missing("Rocks"));
        await Serve(Missing("Reef"));
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
        await Assert.That(_log.Entries.Count).IsEqualTo(1);
    }

    [Test]
    public async Task TheNotice_GoesByWhatIsWrongNow()
    {
        using var notices = Start();

        await Serve(Without("[1]"));
        await Assert.That(_toasts.Active.Single().Message).Contains("Part of the hazard area Reef");
        await Serve(Missing());
        await Assert.That(_toasts.Active.Single().Message).Contains("The hazard area Reef");
        await Serve(Without());
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
        await Serve(Missing(name: null));
        await Assert.That(_toasts.Active.Single().Message).Contains("hazard area g1");
        await Serve();
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ATappedNotice_ComesBackOnlyWhenMoreIsMissing()
    {
        using var notices = Start();
        await Serve(Without("[1]", "[2]"));
        Tap();

        await Serve(Without("[2]"));
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
        // One read again, another lost.
        await Serve(Without("[0]"));
        await Assert.That(_toasts.Active.Count).IsEqualTo(1);
        Tap();
        // Another lost whose data is the same as the first's.
        await Serve(Without("[0]", "[0]"));
        await Assert.That(_toasts.Active.Count).IsEqualTo(1);
        Tap();
        // One of them read again, a new one lost in its place.
        await Serve(Without("[0]", "[7]"));
        await Assert.That(_toasts.Active.Count).IsEqualTo(1);
        Tap();
        await Serve(Missing());
        await Assert.That(_toasts.Active.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ManyHazards_ShareOneNotice_WithTheLatestFirst()
    {
        using var notices = Start();

        await Serve([.. Enumerable.Range(1, 7).Select(i => Missing($"H{i}", id: $"h{i}"))]);

        await Assert.That(_toasts.Active.Single().Message).EndsWith(": H7, H6, H5, H4, H3 and 2 more, marked in the regions list");
        await Serve([.. Enumerable.Range(1, 5).Select(i => Missing($"H{i}", id: $"h{i}"))]);
        await Assert.That(_toasts.Active.Single().Message).EndsWith(": H5, H4, H3, H2, H1");
        await Serve([.. Enumerable.Range(1, 7).Select(i => Missing($"H{i}", id: $"h{i}"))]);
        Tap();
        await Serve(Missing("H1", id: "h1"), Missing("H8", id: "h8"));
        await Assert.That(_toasts.Active.Single().Message).Contains("The hazard area H8");
        await Serve(Missing("H8", id: "h8"), Without("[1]"));
        await Assert.That(_toasts.Active.Single().Message).EndsWith(": Reef (in part), H8");
    }

    [Test]
    public async Task ARegionThatIsNoHazard_IsOnlyLogged_UntilItBecomesOne()
    {
        using var notices = Start();

        await Serve(Missing(isHazard: false));
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
        await Assert.That(_log.Entries.Single().Message).Contains("g1");
        await Serve(Missing());
        await Assert.That(_toasts.Active.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AHazardThatLosesItsMarkWithItsOutline_IsTold()
    {
        using var notices = Start();
        _store.HandleResourceDelta("regions", "g1", JsonDocument.Parse(
            """{"name":"Reef","feature":{"type":"Feature","properties":{"isHazard":true},"geometry":{"type":"Polygon","coordinates":[[[8,47],[9,47],[9,48],[8,47]]]}}}""").RootElement);
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);

        _store.HandleResourceDelta("regions", "g1.feature", JsonDocument.Parse("null").RootElement);

        await Assert.That(_store.GetRegion("g1")!.IsHazard).IsFalse();
        await Assert.That(_toasts.Active.Single().Message).Contains("The hazard area Reef is not on the chart");
        // Read whole, it is no hazard any more.
        await Serve(new SignalkRegion { Id = "g1", Name = "Reef", OuterRings = [Ring] });
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
        await Serve(Missing(isHazard: false));
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ATappedNoticeOfAFailingList_ComesBackWhileItFails()
    {
        using var notices = Start();
        _server.LoadHook = () => throw new HttpRequestException("down");
        await _store.RefreshAllAsync();
        Tap();

        for (int i = 2; i < RegionFlawNotices.ReadsPerReminder; i++) await _store.RefreshAllAsync();
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
        await _store.RefreshAllAsync();
        await Assert.That(_toasts.Active.Single().Message).IsEqualTo(RegionFlawNotices.NeverRead);

        _server.LoadHook = null;
        await _store.RefreshAllAsync();
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AListThatHadFailedBeforeTheNoticesStarted_IsTold()
    {
        _server.LoadHook = () => throw new HttpRequestException("down");
        await _store.RefreshAllAsync();

        using var notices = Start();

        await Assert.That(_toasts.Active.Single().Message).IsEqualTo(RegionFlawNotices.NeverRead);
    }

    [Test]
    public async Task AnotherListThatFails_RaisesNoNoticeOfHazards()
    {
        var server = new ResourceServer();
        await using var store = server.Store;
        using var notices = new RegionFlawNotices(store, _toasts, _log);
        server.Down.Add("routes");

        await store.RefreshAllAsync();

        await Assert.That(store.FailedLoads).Contains("routes");
        await Assert.That(_toasts.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ADeltaWithABadCorner_TakesTheHazardOutOfTheAlarm_AndTellsTheHelm()
    {
        using var notices = Start();
        var rule = new HazardousRegionAlarmRule(_store);
        var boat = new NavigationData(TestClock.New());
        boat.ApplyPosition(47.45, 8.55);
        int Alarms() => rule.CheckMany(new AlarmEvaluationContext(boat, [], new FakeSettings(), TestClock.FixedUtcNow, _ => false)).Count();
        void Push(string corner) => _store.HandleResourceDelta("regions", "g1", JsonDocument.Parse(
            """{"name":"Reef","isHazard":true,"feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[8,47],[9,47],""" + corner + """,[8,48],[8,47]]]}}}""").RootElement);

        Push("[9,48]");
        await Assert.That((Alarms(), _toasts.Active.Count)).IsEqualTo((1, 0));
        Push("[null,48]");
        await Assert.That((Alarms(), _toasts.Active.Count)).IsEqualTo((0, 1));
        Push("[9,48]");
        await Assert.That((Alarms(), _toasts.Active.Count)).IsEqualTo((1, 0));
    }
}

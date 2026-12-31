using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// An import: every item reaches the server once, also when the file is
/// imported again after a lost answer, a cancel or a route left out, and the
/// helm is told what became of each.
/// </summary>
public class ResourceImportTests
{
    private static readonly double[][] s_line = [[47, 8], [47.1, 8]];

    [Test]
    public async Task EveryItemOfTheFile_IsStored_AsTheFileHasIt()
    {
        NewRegion? region = null;
        var routes = new FakeRouteApi { CreateHook = FakeRouteApi.Stores };
        var regions = new FakeRegionApi
        {
            CreateHook = r =>
            {
                region = r;
                return ResourceWriteResult<SignalkRegion>.Stored(new() { Id = r.Id, Name = r.Name });
            },
        };
        await using var store = StoreOf(routes: routes, regions: regions);
        var file = new ImportResult(
            [new("Rte 001", null, s_line)],
            [new("Rock", "Dries", 47.1, 8.1)],
            [new("Fuel", null, 47.2, 8.2)],
            [new("Reef", null, [[47, 8], [47, 9], [48, 9]], IsHazard: true)], []);
        var progress = new List<int>();

        var outcome = await new ResourceImport(store, NullLogger.Instance)
            .StoreAsync("file", file, ["Home"], progress.Add, CancellationToken.None);

        var route = store.Routes.Single();
        await Assert.That(route.Name).IsEqualTo("Home");
        await Assert.That(routes.CreatedLatLon).IsSameReferenceAs(s_line);
        var waypoint = store.Waypoints.Single();
        await Assert.That((waypoint.Name, waypoint.Description, waypoint.Latitude, waypoint.Longitude)).IsEqualTo(("Rock", "Dries", 47.1, 8.1));
        var note = store.Notes.Single();
        await Assert.That((note.Title, note.Description, note.Position!.Latitude, note.Position.Longitude)).IsEqualTo(("Fuel", "", 47.2, 8.2));
        await Assert.That(region).IsEqualTo(new NewRegion(store.Regions.Single().Id, "Reef", "", IsHazard: true));
        await Assert.That(outcome.StoredRouteIds).IsEquivalentTo([route.Id]);
        await Assert.That(progress).IsEquivalentTo([1, 2, 3, 4]);
    }

    [Test]
    public async Task AnItemThatIsNotStored_StopsNoOther()
    {
        var waypoints = new FakeWaypointApi
        {
            CreateHook = w => w.Name switch
            {
                "Rock" => ResourceWriteResult<SignalkWaypoint>.Refused("not logged in"),
                "Wreck" => throw new InvalidOperationException("no JSON"),
                "Pier" => ResourceWriteResult<SignalkWaypoint>.Failed(new() { Id = w.Id }, "HTTP 504", 504),
                _ => ResourceWriteResult<SignalkWaypoint>.Stored(new() { Id = w.Id }),
            },
        };
        await using var store = StoreOf(waypoints);

        var outcome = await StoreAsync(new(store, NullLogger.Instance), Marks("Rock", "Wreck", "Pier", "Buoy"));

        await Assert.That(outcome.Sent.Select(i => (i.Name, i.Outcome))).IsEquivalentTo([
            ("Rock", WriteOutcome.Refused), ("Wreck", WriteOutcome.Refused),
            ("Pier", WriteOutcome.Unknown), ("Buoy", WriteOutcome.Stored)]);
        await Assert.That(outcome.Sent.Take(2).Select(i => i.Error ?? "")).IsEquivalentTo(["not logged in", "the app had an error"]);
        await Assert.That((outcome.Done, outcome.IsCancelled)).IsEqualTo((4, false));
    }

    [Test]
    public async Task TheFileAgain_AfterALostAnswer_LeavesEachItemOnce_UntilAllOfItIsStored()
    {
        var server = new FakeResourceServer("waypoints") { BeforeAnswer = () => throw new HttpRequestException("reset") };
        await using var store = StoreOf(WaypointsOf(server));
        var import = new ResourceImport(store, NullLogger.Instance);
        var file = Marks("Rock", "Buoy");

        var lost = await StoreAsync(import, file);
        server.BeforeAnswer = null;
        var again = await StoreAsync(import, file);

        await Assert.That(lost.Sent.Select(i => i.Outcome)).IsEquivalentTo([WriteOutcome.Unknown, WriteOutcome.Unknown]);
        await Assert.That(again.Sent.Select(i => i.Outcome)).IsEquivalentTo([WriteOutcome.Stored, WriteOutcome.Stored]);
        await Assert.That(server.Server.Count).IsEqualTo(2);

        // From here on it is a new import.
        await StoreAsync(import, file);
        await Assert.That(server.Server.Count).IsEqualTo(4);
    }

    [Test]
    public async Task AnotherFile_AfterAnUnfinishedOne_DoesNotWriteOverIt()
    {
        var server = new FakeResourceServer("waypoints") { BeforeAnswer = () => throw new HttpRequestException("reset") };
        await using var store = StoreOf(WaypointsOf(server));
        var import = new ResourceImport(store, NullLogger.Instance);

        await StoreAsync(import, Marks("Rock"), "one file");
        await StoreAsync(import, Marks("Buoy"), "another");

        await Assert.That(NamesOn(server)).IsEquivalentTo(["Rock", "Buoy"]);
    }

    [Test]
    public async Task ACancel_LeavesWhatIsStored_AndTheFileAgainStoresTheRest()
    {
        var server = new FakeResourceServer("waypoints");
        await using var store = StoreOf(WaypointsOf(server));
        var import = new ResourceImport(store, NullLogger.Instance);
        using var cancel = new CancellationTokenSource();
        var file = Marks("Rock", "Buoy", "Pier");

        var cancelled = await import.StoreAsync("file", file, [], _ => cancel.Cancel(), cancel.Token);

        await Assert.That((cancelled.Done, cancelled.IsCancelled)).IsEqualTo((1, true));
        await Assert.That(cancelled.Sent.Select(i => i.Name)).IsEquivalentTo(["Rock"]);
        await Assert.That(NamesOn(server)).IsEquivalentTo(["Rock"]);

        await StoreAsync(import, file);
        await Assert.That(NamesOn(server)).IsEquivalentTo(["Rock", "Buoy", "Pier"]);
    }

    [Test]
    public async Task ARouteLeftOut_IsStoredWhenTheFileComesAgain_AndTheOtherNotTwice()
    {
        var server = new FakeResourceServer("routes");
        await using var store = StoreOf(routes: new RouteApi(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance));
        var import = new ResourceImport(store, NullLogger.Instance);
        var file = new ImportResult([new("Out", null, s_line), new("Home", null, s_line)], [], [], [], []);

        var first = await import.StoreAsync("file", file, [null, "Home"], _ => { }, CancellationToken.None);
        await Assert.That((first.Done, first.Skipped)).IsEqualTo((2, 1));
        await Assert.That(NamesOn(server)).IsEquivalentTo(["Home"]);

        await import.StoreAsync("file", file, ["Out", "Home"], _ => { }, CancellationToken.None);
        await Assert.That(NamesOn(server)).IsEquivalentTo(["Home", "Out"]);
    }

    public static IEnumerable<(ImportOutcome Outcome, string Text, ToastLevel Level)> Summaries()
    {
        const string Nothing = "Imported 0 routes, 0 waypoints, 0 notes, 0 regions";
        const string NotDoubled = " Importing the file again from this page does not double them.";
        yield return (Outcome([Sent(ResourceKind.Route), Sent(ResourceKind.Note), Sent(ResourceKind.Note)]),
            "Imported 1 route, 0 waypoints, 2 notes, 0 regions.", ToastLevel.Success);
        yield return (Outcome([]) with { File = Marks() with { IgnoredTracks = 1 } },
            $"{Nothing} (1 track ignored: the file already has routes).", ToastLevel.Success);
        yield return (Outcome([]) with { File = Marks() with { LostTrackFixes = 3 } },
            $"{Nothing} (3 track points left out: not on the chart).", ToastLevel.Warning);
        yield return (Outcome([]) with { Skipped = 1 }, $"{Nothing}. 1 route skipped by helm.", ToastLevel.Info);
        yield return (Outcome([]) with { File = Marks("Rock", "Buoy"), Skipped = 1, Done = 1, IsCancelled = true },
            $"{Nothing} (cancelled at 1 of 2).", ToastLevel.Warning);
        yield return (Outcome([
                Sent(ResourceKind.Region, WriteOutcome.Unknown),
                Sent(ResourceKind.Waypoint, WriteOutcome.Unknown), Sent(ResourceKind.Waypoint, WriteOutcome.Unknown)]),
            $"{Nothing}; no answer for 2 waypoints, 1 region, which may have been saved.{NotDoubled}", ToastLevel.Warning);
        // By reason, those of the file first.
        yield return (Outcome([
                Sent(ResourceKind.Note, WriteOutcome.Refused, "not logged in", "Fuel"),
                Sent(ResourceKind.Region, WriteOutcome.Changed, "changed since", "Kelp"),
                Sent(ResourceKind.Waypoint, WriteOutcome.Unknown),
                Sent(ResourceKind.Region, WriteOutcome.Refused, "not logged in", "Reef")])
                with { File = Marks() with { Unusable = [new("route 'Home'", "too short")] } },
            $"{Nothing}; no answer for 1 waypoint, which may have been saved.{NotDoubled}"
            + " 4 failed: too short (route 'Home'); not logged in (note 'Fuel', region 'Reef'); changed since (region 'Kelp')",
            ToastLevel.Error);
        yield return (Outcome([Sent(ResourceKind.Note, WriteOutcome.Refused, name: "Fuel")]),
            $"{Nothing}. 1 failed: server rejected (note 'Fuel')", ToastLevel.Error);
        yield return (Outcome([.. Enumerable.Range(1, 5).Select(i => Sent(ResourceKind.Note, WriteOutcome.Refused, $"E{i}", "N"))]),
            $"{Nothing}. 5 failed: E1 (note 'N'); E2 (note 'N'); E3 (note 'N'); E4 (note 'N'); E5 (note 'N')", ToastLevel.Error);
        yield return (Outcome([.. Enumerable.Range(1, 6).Select(i => Sent(ResourceKind.Note, WriteOutcome.Refused, $"E{i}", "N"))]),
            $"{Nothing}. 6 failed: E1 (note 'N'); E2 (note 'N'); E3 (note 'N'); E4 (note 'N'); E5 (note 'N'); ...", ToastLevel.Error);
    }

    [Test]
    [MethodDataSource(nameof(Summaries))]
    public async Task TheSummary_SaysWhatBecameOfTheFile(ImportOutcome outcome, string text, ToastLevel level) =>
        await Assert.That(outcome.Summary()).IsEqualTo((text, level));

    private static ImportOutcome Outcome(IReadOnlyList<ImportedItem> sent) => new(Marks(), sent, sent.Count, 0, false);

    private static ImportedItem Sent(ResourceKind kind, WriteOutcome outcome = WriteOutcome.Stored, string? error = null, string name = "A") =>
        new(kind, "id", name, outcome, error);

    private static ImportResult Marks(params string[] names) =>
        new([], [.. names.Select(n => new ImportedWaypoint(n, null, 47, 8))], [], [], []);

    private static Task<ImportOutcome> StoreAsync(ResourceImport import, ImportResult file, string text = "file") =>
        import.StoreAsync(text, file, [], _ => { }, CancellationToken.None);

    private static IEnumerable<string> NamesOn(FakeResourceServer server) =>
        server.Server.Values.Select(r => r["name"]!.GetValue<string>());

    private static WaypointApi WaypointsOf(FakeResourceServer server) =>
        new(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<WaypointApi>.Instance);

    private static ResourceStore StoreOf(IWaypointApi? waypoints = null, IRouteApi? routes = null, IRegionApi? regions = null) =>
        new(routes ?? new FakeRouteApi(), waypoints ?? new FakeWaypointApi(), new FakeNoteApi(), regions ?? new FakeRegionApi(),
            ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance, TestClock.New());
}

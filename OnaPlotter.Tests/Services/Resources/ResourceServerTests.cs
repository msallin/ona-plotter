using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>The store against a server: what deltas, lists that are read while
/// they arrive, and an outage leave on the chart.</summary>
public class ResourceServerTests
{
    private const string Shape = """ "feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]]}}}""";
    private const string Region = """{"name":"Kelp",""" + Shape;
    private const string Hazard = """{"name":"Kelp","isHazard":true,""" + Shape;
    private const string Route = """{"name":"Home","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[13.4,52.5],[13.5,52.6]]}}}""";
    private const string Waypoint = """{"name":"Buoy","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[8.5,47.4]}}}""";

    private readonly ResourceServer _server = new();

    [After(Test)]
    public async Task Dispose() => await _server.Store.DisposeAsync();

    private async Task ReReadAsync()
    {
        if (_server.Store.ReRead is { } reRead) await reRead;
    }

    [Test]
    [Arguments("""{"name":"\ud800",""")]
    [Arguments("""{"\ud800":1,""")]
    [Arguments("""{"name":"A","name":"B",""")]
    public async Task AFieldChange_MakesAHazard_WhateverElseTheRegionHolds(string start)
    {
        _server.Push("regions", "g1", start + Shape);
        await Assert.That(_server.Store.GetRegion("g1")!.IsHazard).IsFalse();

        _server.Delta("regions", "g1.isHazard", "true");

        var region = _server.Store.GetRegion("g1")!;
        await Assert.That((region.IsHazard, region.OuterRings.Count)).IsEqualTo((true, 1));
    }

    [Test]
    public async Task AFieldThatCannotBeWritten_LeavesTheHazard_AndReadsItAnew()
    {
        _server.Push("regions", "g1", Hazard);
        _server["regions"]["g1"] = Hazard.Replace("Kelp", "Rocks");

        // A name that is no valid Unicode.
        _server.Delta("regions", "g1.\ud800", "1");
        await Assert.That(_server.Store.GetRegion("g1")!.IsHazard).IsTrue();
        await ReReadAsync();

        await Assert.That(_server.Store.GetRegion("g1")!.Name).IsEqualTo("Rocks");
    }

    private static readonly string[] s_eachOnce = ["routes", "waypoints", "notes", "regions"];

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AStart_ReadsEachListOnce_AndHasWhatChangedBeforeTheLinkWasThere(bool isStillReadThen)
    {
        _server["waypoints"]["w1"] = _server["waypoints"]["w2"] = Waypoint;
        var held = _server.Held["waypoints"] = new TaskCompletionSource();
        if (!isStillReadThen) held.SetResult();
        var start = _server.Store.RefreshAllAsync("startup");

        _server.Change("waypoints", "w1", Waypoint.Replace("Buoy", "Wreck"));
        _server.Change("waypoints", "w2", "null");
        _server.Change("waypoints", "w3", Waypoint);
        _server.Connect();
        held.TrySetResult();
        await start;
        await _server.Store.LastReconcileTask!;

        await Assert.That(_server.Store.Waypoints.Select(w => $"{w.Id} {w.Name}")).IsEquivalentTo(["w1 Wreck", "w3 Buoy"]);
        await Assert.That(_server.Reads).IsEquivalentTo(s_eachOnce);
    }

    [Test]
    public async Task ALinkThatIsThereBeforeTheStartsRefresh_ReadsEachListOnce()
    {
        _server["regions"]["g1"] = Hazard;
        var held = _server.Held["regions"] = new TaskCompletionSource();

        _server.Connect();
        var start = _server.Store.RefreshAllAsync("startup");
        held.SetResult();
        await start;

        await Assert.That(_server.Store.GetRegion("g1")).IsNotNull();
        await Assert.That(_server.Reads).IsEquivalentTo(s_eachOnce);
    }

    [Test]
    public async Task AServerThatRestartsBeforeTheFirstLink_IsReadAgain()
    {
        await _server.Store.RefreshAllAsync("startup");
        _server.Change("regions", "g1", Hazard);

        _server.Restart();
        _server.Disconnect();
        _server.Connect();
        await _server.Store.LastReconcileTask!;

        await Assert.That(_server.Store.GetRegion("g1")).IsNotNull();
        await Assert.That(_server.Reads).IsEquivalentTo([.. s_eachOnce, .. s_eachOnce]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AListThatFailedAtTheStart_IsReadAgainAtTheFirstLink_AndNoOther(bool failsAfterIt)
    {
        _server["regions"]["g1"] = Hazard;
        _server.Down.Add("regions");
        var held = _server.Held["regions"] = new TaskCompletionSource();
        if (!failsAfterIt) held.SetResult();
        var start = _server.Store.RefreshAllAsync("startup");
        // The server is well again by the second read.
        _server.Store.FailedLoadsUpdated += _ => _server.Down.Clear();
        if (!failsAfterIt) _server.Down.Clear();

        _server.Connect();
        held.TrySetResult();
        await start;
        await _server.Store.LastReconcileTask!;

        await Assert.That(_server.Store.GetRegion("g1")).IsNotNull();
        await Assert.That(_server.Store.FailedLoads).IsEmpty();
        await Assert.That(_server.Reads).IsEquivalentTo([.. s_eachOnce, "regions"]);
    }

    [Test]
    public async Task AReconnect_ReadsAgain_AfterAReadThatRanSinceBefore()
    {
        _server["regions"]["g1"] = Region;
        var held = _server.Held["regions"] = new TaskCompletionSource();
        _server.Connect();
        var before = _server.Store.RefreshAllAsync();

        // Marked while the link was down: only another read tells.
        _server["regions"]["g1"] = Hazard;
        _server.Held.Clear();
        _server.Disconnect();
        _server.Connect();
        held.SetResult();
        await before;
        await _server.Store.LastReconcileTask!;

        await Assert.That(_server.Store.GetRegion("g1")!.IsHazard).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ASlowList_DoesNotHoldBackTheOthers(bool isOfTheReadBeforeAReconnect)
    {
        var held = _server.Held["notes"] = new TaskCompletionSource();
        if (isOfTheReadBeforeAReconnect) _ = _server.Store.RefreshAllAsync();
        _server["regions"]["g1"] = Hazard;
        var arrived = new TaskCompletionSource();
        _server.Store.OnRegionChanged += _ => arrived.TrySetResult();

        if (isOfTheReadBeforeAReconnect)
        {
            _server.Disconnect();
            _server.Connect();
        }
        var refresh = isOfTheReadBeforeAReconnect ? _server.Store.LastReconcileTask! : _server.Store.RefreshAllAsync();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(refresh.IsCompleted).IsFalse();
        held.SetResult();
        await refresh;
    }

    [Test]
    [Arguments(Region, Hazard, "true", true)]
    [Arguments(Hazard, Region, "null", false)]
    public async Task AFieldChangeDuringTheFirstLoad_IsNotLost(string before, string after, string mark, bool isHazard)
    {
        _server["regions"]["g1"] = before;
        var held = _server.Held["regions"] = new TaskCompletionSource();
        var first = _server.Store.RefreshAllAsync();

        _server["regions"]["g1"] = after;
        _server.Held.Clear();
        _server.Delta("regions", "g1.isHazard", mark);
        held.SetResult();
        await first;
        await ReReadAsync();

        await Assert.That(_server.Store.GetRegion("g1")!.IsHazard).IsEqualTo(isHazard);
    }

    [Test]
    public async Task AFieldOfAWaypointThatIsNotHere_ReadsItAndMakesNoOther()
    {
        _server["waypoints"]["w1"] = Waypoint;

        _server.Delta("waypoints", "w1.description", "\"Text\"");
        await ReReadAsync();

        await Assert.That(_server.Store.Waypoints.Single().Id).IsEqualTo("w1");
    }

    [Test]
    public async Task ARouteThatAFieldChangeRepairs_IsBack()
    {
        _server.Push("routes", "r1", Route);
        _server.Push("routes", "r1", """{"name":"Home"}""");
        await Assert.That(_server.Store.Routes.Count).IsEqualTo(0);

        _server["routes"]["r1"] = Route;
        _server.Delta("routes", "r1.feature.geometry.coordinates", "[[13.4,52.5],[13.5,52.6]]");
        await ReReadAsync();

        await Assert.That(_server.Store.GetRoute("r1")).IsNotNull();
        await Assert.That(_server.Store.Unusable.Any()).IsFalse();
    }

    [Test]
    public async Task ARouteRepairedWhileItsListIsRead_IsBack()
    {
        _server.Push("routes", "r1", Route);
        _server["routes"]["r1"] = """{"name":"Home"}""";
        var held = _server.Held["routes"] = new TaskCompletionSource();
        var refresh = _server.Store.RefreshAllAsync();

        _server["routes"]["r1"] = Route;
        _server.Held.Clear();
        _server.Delta("routes", "r1.feature", Route[Route.IndexOf("{\"type")..^1]);
        held.SetResult();
        await refresh;
        await ReReadAsync();

        await Assert.That(_server.Store.GetRoute("r1")).IsNotNull();
        await Assert.That(_server.Store.Unusable.Any()).IsFalse();
    }

    [Test]
    public async Task ARegionThatIsNullInTheList_IsAHazardWithoutAnOutline()
    {
        // As one that cannot be read: the helm is told of it.
        _server.Push("regions", "g1", Hazard);
        _server["regions"]["g1"] = "null";

        await _server.Store.RefreshAllAsync();

        var region = _server.Store.GetRegion("g1")!;
        await Assert.That((region.IsHazard, region.OuterRings.Count)).IsEqualTo((true, 0));
    }

    [Test]
    public async Task AFieldOfAWaypointTheAppMade_ReadsTheServersVersion()
    {
        _server.Store.ApplyLocal(new SignalkWaypoint { Id = "w1", Latitude = 47.4, Longitude = 8.5, Name = "Mine" });
        _server["waypoints"]["w1"] = Waypoint;

        _server.Delta("waypoints", "w1.name", "\"Buoy\"");
        await ReReadAsync();

        await Assert.That(_server.Store.GetWaypoint("w1")!.Name).IsEqualTo("Buoy");
    }

    [Test]
    public async Task AReadForAFieldChange_ThatFails_IsMadeAgain()
    {
        _server["regions"]["g1"] = Hazard;
        _server.Down.Add("regions");
        _server.Delta("regions", "g1.isHazard", "true");
        await Assert.That(_server.Store.FailedLoads).IsEquivalentTo(["regions"]);
        var waiting = _server.Store.ReRead!;

        _server.Down.Clear();
        _server.Time.Advance(TimeSpan.FromMinutes(1));
        await waiting;

        await Assert.That(_server.Store.GetRegion("g1")!.IsHazard).IsTrue();
        await Assert.That(_server.Store.FailedLoads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ARefreshThatFails_IsMadeAgain_AndTheHelmKnowsMeanwhile()
    {
        var toasts = new ToastService(_server.Time);
        using var notices = new RegionFlawNotices(_server.Store, toasts, NullLogger<RegionFlawNotices>.Instance);
        _server["regions"]["g1"] = Hazard;
        _server.Down.Add("regions");
        await _server.Store.RefreshAllAsync();
        await Assert.That(toasts.Active.Single().Message).IsEqualTo(RegionFlawNotices.NeverRead);
        var waiting = _server.Store.ReRead!;

        // It goes on until one succeeds.
        _server.Time.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(toasts.Active.Single().Message).IsEqualTo(RegionFlawNotices.NeverRead);
        _server.Down.Clear();
        _server.Time.Advance(TimeSpan.FromMinutes(1));
        await waiting;

        await Assert.That(_server.Store.GetRegion("g1")!.IsHazard).IsTrue();
        await Assert.That(toasts.Active).IsEmpty();
        await Assert.That(_server.Reads.Count(r => r == "regions")).IsEqualTo(3);
        await Assert.That(_server.Log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task AReadOfOneListInTheFirstRefresh_DoesNotSayThatAllAreHere()
    {
        var isLoaded = new List<bool>();
        _server.Store.OnReloaded += () => isLoaded.Add(_server.Store.IsLoaded);
        var held = _server.Held["notes"] = new TaskCompletionSource();
        var first = _server.Store.RefreshAllAsync();

        // A field of a waypoint that isn't here has its list read again.
        _server.Delta("waypoints", "w1.description", "\"Text\"");
        await ReReadAsync();
        await Assert.That(isLoaded).IsEmpty();

        held.SetResult();
        await first;
        await Assert.That(isLoaded).IsEquivalentTo([true]);
    }

    [Test]
    public async Task RegionsThatCannotBeReadAgain_AreToldAtOnce_NotAfterASlowList()
    {
        var toasts = new ToastService(_server.Time);
        using var notices = new RegionFlawNotices(_server.Store, toasts, NullLogger<RegionFlawNotices>.Instance);
        await _server.Store.RefreshAllAsync();

        _server.Down.Add("regions");
        var held = _server.Held["notes"] = new TaskCompletionSource();
        var refresh = _server.Store.RefreshAllAsync();
        // The hazard areas read before are still here.
        await Assert.That(toasts.Active.Single().Message).IsEqualTo(RegionFlawNotices.NotRead);
        held.SetResult();
        await refresh;
    }

    [Test]
    public async Task ARegionDeletedInAnOutage_Goes_ThoughAFieldOfItChangesWhileTheListIsRead()
    {
        _server.Push("regions", "g1", Hazard);
        _server["regions"].Clear();
        var held = _server.Held["regions"] = new TaskCompletionSource();
        var refresh = _server.Store.RefreshAllAsync();

        _server.Delta("regions", "g1.name", "\"Reef\"");
        held.SetResult();
        await refresh;

        await Assert.That(_server.Store.GetRegion("g1")).IsNull();
    }

    [Test]
    public async Task AfterDispose_NothingIsReadAnyMore()
    {
        _server.Delta("routes", "r1.name", "\"0\"");
        await ReReadAsync();
        _server.Delta("routes", "r1.name", "\"1\"");
        _server.Held["notes"] = new TaskCompletionSource();
        _ = _server.Store.RefreshAllAsync();
        _server.Connect();
        var reads = _server.Reads.ToList();
        int reloads = 0;
        _server.Store.OnReloaded += () => reloads++;

        await _server.Store.DisposeAsync();
        _server.Time.Advance(TimeSpan.FromMinutes(5));

        await Assert.That(_server.Reads).IsEquivalentTo(reads);
        await Assert.That((reloads, _server.Store.IsLoaded)).IsEqualTo((0, false));
    }

    [Test]
    public async Task FieldChangesThatCannotBeApplied_ReadThatListOnceAMinute()
    {
        _server.Delta("routes", "r1.description", "\"0\"");
        await ReReadAsync();
        _server.Delta("routes", "r1.description", "\"1\"");
        _server.Delta("routes", "r1.description", "\"2\"");
        var waiting = _server.Store.ReRead!;

        _server.Time.Advance(TimeSpan.FromSeconds(59));
        await Assert.That(_server.Reads).IsEquivalentTo(["routes"]);

        int reloads = 0;
        _server.Store.OnReloaded += () => reloads++;
        _server.Time.Advance(TimeSpan.FromSeconds(1));
        await waiting;
        await Assert.That(_server.Reads).IsEquivalentTo(["routes", "routes"]);
        await Assert.That(_server.Store.ReRead is null).IsTrue();
        // Before the first load is through there is nothing to tell.
        await Assert.That(reloads).IsEqualTo(0);
    }

    [Test]
    public async Task AListReadAgain_IsTold_OnceTheFirstLoadIsThrough()
    {
        await _server.Store.RefreshAllAsync();
        int reloads = 0;
        _server.Store.OnReloaded += () => reloads++;

        _server.Delta("routes", "r1.description", "\"0\"");
        await ReReadAsync();

        await Assert.That(reloads).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WaitingForAList_ReadsItOnce_WhetherItCameOrFailed(bool isDown)
    {
        if (isDown) _server.Down.Add("routes");

        await _server.Store.ReadOnceAsync("routes");
        await _server.Store.ReadOnceAsync("routes");

        await Assert.That(_server.Reads).IsEquivalentTo(["routes"]);
    }

    [Test]
    public async Task AFailedAttemptToConnect_ReadsNothing()
    {
        await _server.Store.RefreshAllAsync();

        _server.Disconnect();

        await Assert.That(_server.Reads).IsEquivalentTo(s_eachOnce);
    }

    [Test]
    public async Task ANoteWithADotInItsId_IsANote_NotAFieldOfOne()
    {
        // Not on the server's list: only what the delta brings can show it.
        _server.Delta("notes", "urn.1", """{"title":"Fuel","position":{"latitude":47,"longitude":8}}""");

        await Assert.That(_server.Store.GetNote("urn.1")?.Title).IsEqualTo("Fuel");
    }

    [Test]
    public async Task ARemovalOfAnIdWithADot_WhileTheListIsRead_IsNotUndoneByIt()
    {
        _server["routes"]["a.b"] = Route;
        var held = _server.Held["routes"] = new TaskCompletionSource();
        var refresh = _server.Store.RefreshAllAsync();
        var changed = new List<string>();
        _server.Store.OnRouteChanged += changed.Add;

        _server.Push("routes", "a.b", "null");
        held.SetResult();
        await refresh;

        await Assert.That(changed).IsEmpty();
    }

    [Test]
    public async Task AFieldPathThatStartsWithADot_HasTheListReadAgain()
    {
        _server.Delta("notes", ".title", "\"x\"");
        await ReReadAsync();

        await Assert.That(_server.Reads).IsEquivalentTo(["notes"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AWaypointMadeWithoutALink_StaysUntilTheServerHadIt(bool isConfirmed)
    {
        _server.Store.ApplyLocal(new SignalkWaypoint { Id = "mob", Latitude = 47.4, Longitude = 8.5, Name = "MOB" });
        await _server.Store.RefreshAllAsync();
        await Assert.That(_server.Store.GetWaypoint("mob")).IsNotNull();

        if (isConfirmed) _server.Store.ConfirmLocal("mob");
        else
        {
            _server["waypoints"]["mob"] = Waypoint;
            await _server.Store.RefreshAllAsync();
        }
        _server["waypoints"].Clear();
        await _server.Store.RefreshAllAsync();

        await Assert.That(_server.Store.GetWaypoint("mob")).IsNull();
    }

    [Test]
    public async Task ASubscriberThatThrows_KeepsTheNewsFromNoOther()
    {
        var told = new List<string>();
        _server.Store.OnRegionChanged += _ => throw new InvalidOperationException();
        _server.Store.OnRegionChanged += told.Add;

        _server.Push("regions", "g1", Hazard);

        await Assert.That(told).IsEquivalentTo(["g1"]);
    }

    [Test]
    public async Task ASubscriberThatThrows_IsLogged_AndTheNextStillHears()
    {
        _server.Down.Add("routes");
        List<string> heard = [];
        _server.Store.FailedLoadsUpdated += _ => throw new InvalidOperationException("types");
        _server.Store.FailedLoadsUpdated += heard.Add;
        _server.Store.OnReloaded += () => throw new InvalidOperationException("reload");
        _server.Store.OnReloaded += () => heard.Add("reloaded");

        await _server.Store.RefreshAllAsync();

        await Assert.That(string.Join(" ", heard)).IsEqualTo("routes reloaded");
        await Assert.That(_server.Log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Exception?.Message))
            .Contains("types").And.Contains("reload");
    }

    [Test]
    public async Task ARefresh_WhileSomebodyWaitsForOneList_DoesNotReadItTwice()
    {
        var held = _server.Held["routes"] = new TaskCompletionSource();
        var once = _server.Store.ReadOnceAsync("routes");

        var refresh = _server.Store.RefreshAllAsync();
        held.SetResult();
        await Task.WhenAll(once, refresh);

        await Assert.That(_server.Reads).IsEquivalentTo(s_eachOnce);
    }

    [Test]
    public async Task AfterDispose_WaitingForAListReadsNothing()
    {
        await _server.Store.DisposeAsync();

        await _server.Store.ReadOnceAsync("routes");

        await Assert.That(_server.Reads).IsEmpty();
    }

    [Test]
    public async Task AnAnswerThatComesAsTheStoreIsDisposed_IsToldToNobody()
    {
        var answer = new TaskCompletionSource();
        var routes = new FakeRouteApi { LoadHook = () => throw new HttpRequestException("down") };
        var store = new ResourceStore(routes, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance, TestClock.New());
        await store.RefreshAllAsync();
        routes.LoadHook = () => answer.Task;
        var again = store.RefreshAllAsync();
        int heard = 0;
        store.FailedLoadsUpdated += _ => heard++;
        store.OnReloaded += () => heard++;

        var disposal = store.DisposeAsync();
        answer.SetResult();
        await disposal;
        await again;

        await Assert.That(heard).IsEqualTo(0);
    }

    [Test]
    public async Task APinWithoutAnId_IsNotPutOnTheChart()
    {
        _server.Store.ApplyLocal(new SignalkWaypoint { Name = "MOB", Latitude = 47, Longitude = 8 });

        await Assert.That(_server.Store.Waypoints).IsEmpty();
        await Assert.That(_server.Store.Version).IsEqualTo(0);
    }
}

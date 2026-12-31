using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>The writes of one resource against a server that another plotter
/// writes to as well.</summary>
public class ResourceWriterTests
{
    private const string Route =
        """{"name":"Home","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[13.4,52.5],[13.5,52.6]]}}}""";

    private static (FakeResourceServer Server, ResourceStore Store) Boat()
    {
        var server = new FakeResourceServer("routes");
        var api = new RouteApi(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        return (server, new ResourceStore(api, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance, TestClock.New()));
    }

    private static Task<ResourceWriteResult<SignalkRoute>> Create(ResourceStore store) =>
        store.CreateRouteAsync("r1", (JsonObject)JsonNode.Parse(Route)!);

    private static Task<ResourceWriteResult<SignalkRoute>> Create(ResourceStore store, string name)
    {
        var body = (JsonObject)JsonNode.Parse(Route)!;
        body["name"] = name;
        return store.CreateRouteAsync("r1", body);
    }

    private static Task<ResourceWriteResult<SignalkRoute>> Update(ResourceStore store) =>
        store.UpdateRouteAsync("r1", new RouteChanges(null, null, [], "Away"));

    private static void Tell(ResourceStore store, string name) =>
        store.HandleResourceDelta("routes", "r1", JsonElement.Parse(Route.Replace("Home", name)));

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WhatArrivedBeforeTheWriteWasSent_IsNotReadAfterIt(bool isCreate)
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Create(store);
        int reads = 0;
        server.BeforeRead = () =>
        {
            if (reads++ == 0) Tell(store, "Home");
        };

        var r = isCreate ? await Create(store, "Port") : await Update(store);

        await Assert.That((r.Success, reads)).IsEqualTo((true, 1));
    }

    [Test]
    public async Task ACreateSentAgain_DoesNotGoOverAnOlderVersionThatIsThereAgain()
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Create(store);
        var first = server.Server["r1"].ToJsonString();
        await Create(store, "Port");
        // Another plotter put the first one back.
        server.Server["r1"] = JsonNode.Parse(first)!;

        var again = await Create(store, "Starboard");

        await Assert.That((again.Outcome, server.Writes)).IsEqualTo((WriteOutcome.Changed, 2));
    }

    [Test]
    public async Task AnUpdate_GivesUpOnAResourceThatChangesAtEveryRead()
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Create(store);
        int reads = 0;
        server.BeforeRead = () => Tell(store, "Other " + ++reads);

        var r = await Update(store);

        await Assert.That((r.Error, reads, server.Writes))
            .IsEqualTo(("it keeps being changed on another plotter; this time nothing was written", 3, 1));
    }

    [Test]
    public async Task AReadThatNothingArrivedDuring_IsTaken_AlsoAfterOneThatSomethingDid()
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Create(store);
        server.DuringTheNextRead(() =>
        {
            Tell(store, "Other");
            server.Server["r1"] = JsonNode.Parse(Route.Replace("Home", "Third"))!;
        });

        var r = await Update(store);

        await Assert.That((r.Success, server.Writes)).IsEqualTo((true, 2));
    }

    [Test]
    public async Task ACreateSentAgain_AfterTheResourceWasDeletedThere_MakesItAnew()
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Assert.That((await Create(store)).Success).IsTrue();
        server.Server.Remove("r1");

        var again = await Create(store);

        await Assert.That((again.Success, server.Server.ContainsKey("r1"))).IsEqualTo((true, true));
    }

    [Test]
    public async Task ACreateSentAgain_IsNotWritten_WhileWhatIsThereCannotBeRead()
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Create(store);
        server.RefuseReads = HttpStatusCode.ServiceUnavailable;

        var again = await Create(store);

        await Assert.That((again.Outcome, server.Writes)).IsEqualTo((WriteOutcome.Refused, 1));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WhatHappensToTheResourceWhileAnUpdateReadsIt_IsReadAgain(bool isDeleted)
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Create(store);
        var route = server.Server["r1"].ToJsonString();
        // The server answers 404 to the first read of the one made meanwhile.
        if (!isDeleted) server.Server.Remove("r1");
        server.DuringTheNextRead(() =>
        {
            string now = isDeleted ? "null" : route;
            if (isDeleted) server.Server.Remove("r1");
            else server.Server["r1"] = JsonNode.Parse(route)!;
            store.HandleResourceDelta("routes", "r1", JsonElement.Parse(now));
        });

        var r = await store.UpdateRouteAsync("r1", new RouteChanges(null, null, [], "Away"));

        await Assert.That(r.Outcome).IsEqualTo(isDeleted ? WriteOutcome.Gone : WriteOutcome.Stored);
    }

    [Test]
    public async Task AChangeOfNoUseThatArrivesDuringTheRead_HasItReadAgain()
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Create(store);
        server.DuringTheNextRead(() =>
        {
            server.Server["r1"] = JsonNode.Parse("""{"name":"Home"}""")!;
            store.HandleResourceDelta("routes", "r1", JsonElement.Parse(server.Server["r1"].ToJsonString()));
        });

        var r = await store.UpdateRouteAsync("r1", new RouteChanges(null, null, [], "Away"));

        // The second read says what the server has now: nothing to write over.
        await Assert.That(r.Success).IsFalse();
        await Assert.That(server.Writes).IsEqualTo(1);
    }

    [Test]
    public async Task AReadThatFailsWithoutAReason_RefusesTheWrite()
    {
        // As a server may word an error that has no text.
        var http = ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("""{"message":""}"""),
        });
        var waypoints = new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<WaypointApi>.Instance);
        await using var store = new ResourceStore(new FakeRouteApi(), waypoints, new FakeNoteApi(), new FakeRegionApi(),
            ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance, TestClock.New());

        var r = await store.UpdateWaypointAsync("w1", "Buoy", null);

        await Assert.That((r.Outcome, r.Error)).IsEqualTo(
            (WriteOutcome.Refused, "the server did not send it; this time nothing was written"));
    }

    // The list was asked for first, so it may be older than what the write read.
    [Test]
    public async Task WhatAWriteReadWhileAListWasAskedFor_StandsOverThatList()
    {
        var (server, store) = Boat();
        await using var disposed = store;
        await Create(store);
        var list = new TaskCompletionSource();
        server.BeforeList = () => list.Task;
        var refresh = store.RefreshAllAsync();
        server.Server["r1"] = JsonNode.Parse(Route.Replace("Home", "Newer"))!;
        server.Refuse = HttpStatusCode.InternalServerError;

        await Update(store);
        list.SetResult();
        await refresh;

        await Assert.That(store.GetRoute("r1")?.Name).IsEqualTo("Newer");
    }
}

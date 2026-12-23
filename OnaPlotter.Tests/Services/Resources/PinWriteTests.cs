using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// The writes of waypoints and notes, and the creates of routes at a chosen
/// id, from <see cref="ResourceStore"/> through the APIs to a server that
/// keeps what it is given. What all types share is in
/// <see cref="RegionEditTests"/>.
/// </summary>
public class PinWriteTests
{
    private const string Id = "p1";

    private const string StoredWaypoint = """
        { "name": "Buoy", "description": "Green", "feature": { "type": "Feature",
          "geometry": { "type": "Point", "coordinates": [8.5, 47.4] }, "properties": {} } }
        """;

    private const string StoredNote = """
        { "title": "Dock", "description": "Shallow", "position": { "latitude": 47.4, "longitude": 8.5 } }
        """;

    /// <summary>The resources of one type on a signalk-server, and an app on
    /// it.</summary>
    private sealed class Boat : FakeResourceServer, IAsyncDisposable
    {
        public ResourceStore Store { get; }

        private Boat(string type) : base(type)
        {
            var http = new HttpClient(this);
            var url = ApiTestHelpers.FixedBaseUrl();
            Store = new ResourceStore(
                type == "routes" ? new RouteApi(http, url, NullLogger<RouteApi>.Instance) : new FakeRouteApi(),
                type == "waypoints" ? new WaypointApi(http, url, TimeProvider.System, NullLogger<WaypointApi>.Instance) : new FakeWaypointApi(),
                type == "notes" ? new NoteApi(http, url, TimeProvider.System, NullLogger<NoteApi>.Instance) : new FakeNoteApi(),
                new FakeRegionApi(), ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance);
        }

        public static async Task<Boat> LoadedAsync(string type, string? stored = null)
        {
            var boat = new Boat(type);
            if (stored is not null) boat.Server[Id] = JsonNode.Parse(stored)!;
            await boat.Store.RefreshAllAsync();
            return boat;
        }

        public string Text(string field) => Server[Id][field]!.GetValue<string>();

        public ValueTask DisposeAsync() => Store.DisposeAsync();
    }

    // --- Edits ----------------------------------------------------------

    [Test]
    public async Task AnEdit_WritesOnlyWhatTheHelmChanged_OverWhatAnotherClientMadeOfIt()
    {
        await using var waypoints = await Boat.LoadedAsync("waypoints", StoredWaypoint);
        await using var notes = await Boat.LoadedAsync("notes", StoredNote);
        // Without their deltas: the saves are the first to hear of it.
        waypoints.Server[Id]["description"] = "Unlit";
        notes.Server[Id]["title"] = "Quay";

        await waypoints.Store.UpdateWaypointAsync(Id, "Mark", null);
        await notes.Store.UpdateNoteAsync(Id, null, "Deep");

        await Assert.That((waypoints.Text("name"), waypoints.Text("description"))).IsEqualTo(("Mark", "Unlit"));
        await Assert.That((notes.Text("title"), notes.Text("description"))).IsEqualTo(("Quay", "Deep"));
        var (wp, note) = (waypoints.Store.GetWaypoint(Id)!, notes.Store.GetNote(Id)!);
        await Assert.That((wp.Name, wp.Description)).IsEqualTo(("Mark", "Unlit"));
        await Assert.That((note.Title, note.Description)).IsEqualTo(("Quay", "Deep"));
    }

    [Test]
    public async Task AWaypointThatBecameAMobOne_IsNotEdited_ButCanBeDeleted()
    {
        await using var boat = await Boat.LoadedAsync("waypoints", StoredWaypoint);
        boat.Server[Id]["feature"]!["properties"]!["isMob"] = true;

        var r = await boat.Store.UpdateWaypointAsync(Id, "Mark", null);

        await Assert.That(r.Outcome).IsEqualTo(WriteOutcome.Refused);
        await Assert.That((boat.Writes, boat.Text("name"))).IsEqualTo((0, "Buoy"));
        await Assert.That(boat.Store.GetWaypoint(Id)!.IsMob).IsTrue();

        await Assert.That((await boat.Store.DeleteWaypointAsync(Id)).Success).IsTrue();
        await Assert.That(boat.Server).IsEmpty();
        await Assert.That(boat.Store.GetWaypoint(Id)).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ADeleteWithoutAnAnswer_TakesItOff_OnlyWhenTheServerHasItNoMore(bool isCarriedOut)
    {
        await using var boat = await Boat.LoadedAsync("notes", StoredNote);
        if (isCarriedOut) boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        else boat.Refuse = HttpStatusCode.GatewayTimeout;

        var r = await boat.Store.DeleteNoteAsync(Id);

        await Assert.That((r.Success, r.IsOutcomeUnknown)).IsEqualTo((isCarriedOut, !isCarriedOut));
        await Assert.That(boat.Store.Notes.Count).IsEqualTo(isCarriedOut ? 0 : 1);
    }

    [Test]
    public async Task ARefusedDelete_OfOneThatCameBackMeanwhile_KeepsIt()
    {
        await using var boat = await Boat.LoadedAsync("notes", StoredNote);
        // Another client deleted it and stored it again; only the first is heard of.
        boat.BeforeDelete = () => boat.Store.HandleResourceDelta("notes", Id, JsonDocument.Parse("null").RootElement);
        boat.Refuse = HttpStatusCode.Forbidden;

        await Assert.That((await boat.Store.DeleteNoteAsync(Id)).Success).IsFalse();

        await Assert.That(boat.Store.Notes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ADelete_OfOneThatWasMadeUselessMeanwhile_LeavesNothingOfIt()
    {
        await using var boat = await Boat.LoadedAsync("waypoints", StoredWaypoint);
        // Without a place it is of no use, but still on the server.
        boat.BeforeDelete = () => boat.Store.HandleResourceDelta("waypoints", Id, JsonDocument.Parse("{}").RootElement);

        await Assert.That((await boat.Store.DeleteWaypointAsync(Id)).Success).IsTrue();

        await Assert.That(boat.Store.GetWaypoint(Id)).IsNull();
        await Assert.That(boat.Store.Waypoints).IsEmpty();
    }

    // --- New ones -------------------------------------------------------

    /// <summary>Creates one of the type at <see cref="Id"/>.</summary>
    private static async Task<WriteOutcome> CreateAsync(ResourceStore store, string type, string name, double lat, double lon) => type switch
    {
        "routes" => (await store.CreateRouteAsync(Id, name, [[47.4, 8.5], [lat, lon]])).Outcome,
        "waypoints" => (await store.CreateWaypointAsync(new(Id, name, lat, lon))).Outcome,
        _ => (await store.CreateNoteAsync(new(Id, name, "", lat, lon))).Outcome,
    };

    [Test]
    [Arguments("routes", "name")]
    [Arguments("waypoints", "name")]
    [Arguments("notes", "title")]
    public async Task ANewOneWhoseAnswerWasLost_IsOneAfterTheRetry(string type, string nameField)
    {
        await using var boat = await Boat.LoadedAsync(type);
        boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        await Assert.That(await CreateAsync(boat.Store, type, "First", 47.5, 8.6)).IsEqualTo(WriteOutcome.Unknown);
        boat.BeforeAnswer = null;

        await Assert.That(await CreateAsync(boat.Store, type, "Second", 47.5, 8.6)).IsEqualTo(WriteOutcome.Stored);

        await Assert.That(boat.Server.Keys).IsEquivalentTo([Id]);
        await Assert.That(boat.Text(nameField)).IsEqualTo("Second");
        await Assert.That(boat.Store.Routes.Count + boat.Store.Waypoints.Count + boat.Store.Notes.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("routes")]
    [Arguments("waypoints")]
    [Arguments("notes")]
    public async Task OneThatIsNotOnTheChart_IsRefused_AndNotSent(string type)
    {
        await using var boat = await Boat.LoadedAsync(type);

        await Assert.That(await CreateAsync(boat.Store, type, "Reef", 90.1, 8.6)).IsEqualTo(WriteOutcome.Refused);
        await Assert.That(await CreateAsync(boat.Store, type, "Reef", 47.5, double.NaN)).IsEqualTo(WriteOutcome.Refused);
        await Assert.That(boat.Writes).IsEqualTo(0);

        // Across the antimeridian.
        await Assert.That(await CreateAsync(boat.Store, type, "Reef", 47.5, 180.4)).IsEqualTo(WriteOutcome.Stored);
        // The server takes only a note's longitude within 180 degrees.
        if (type == "notes")
            await Assert.That(boat.Server[Id]["position"]!["longitude"]!.GetValue<double>()).IsEqualTo(-179.6).Within(1e-9);
    }

    // --- The dialog -----------------------------------------------------

    [Test]
    public async Task TheDialog_SavesWhatTheHelmChanged_AndWhatASaveMayHaveStored()
    {
        var draft = PinDraft.Of(new SignalkWaypoint { Id = Id, Name = "Buoy", Description = "Green" });
        await Assert.That(draft.Entered("WPT")).IsEqualTo((null, null));

        draft.Description = " Unlit ";
        await Assert.That(draft.Entered("WPT")).IsEqualTo((null, "Unlit"));
        draft.MayBeStored(null, "Unlit");
        // Put back: the server may have the other text. The name is untouched,
        // another client may have changed it.
        draft.Description = "Green";
        await Assert.That(draft.Entered("WPT")).IsEqualTo((null, "Green"));

        draft.Name = " ";
        await Assert.That(draft.Entered("WPT")).IsEqualTo(("WPT", "Green"));
    }

    [Test]
    public async Task AnEditOfOneThatIsGone_GoesOnAsANewOne_WhereItWas()
    {
        var draft = PinDraft.Of(new SignalkNote
        {
            Id = Id, Title = "Dock", Position = new NotePosition { Latitude = 47.4, Longitude = 8.5 },
        });

        await Assert.That(draft.TryMakeNew()).IsTrue();

        await Assert.That((draft.IsEdit, draft.At, draft.Entered("Note"))).IsEqualTo((false, (47.4, 8.5), ("Dock", "")));
        await Assert.That(draft.Id).IsNotEqualTo(Id);
        await Assert.That(PinDraft.Of(new SignalkWaypoint { Id = Id }).TryMakeNew()).IsFalse();
    }
}

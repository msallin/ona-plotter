using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// An edit of a route from its opening to the server and the cache:
/// <see cref="RouteEdit"/>, <see cref="RouteApi"/> and
/// <see cref="ResourceStore"/> together, against a server that keeps what it
/// is given. What ending an edit loses, and which draft is its own.
/// </summary>
public class RouteEditTests
{
    private const string Id = "r1";
    private static readonly double[][] Opened = [[47.4, 8.5], [47.5, 8.6]];
    private static readonly double[][] Moved = [[47.4, 8.5], [47.5, 8.7]];
    private static readonly double[][] MovedAgain = [[47.4, 8.5], [47.5, 8.8]];
    private static readonly double[][] Theirs = [[47.4, 8.5], [47.45, 8.4], [47.5, 8.6]];

    // There and back over the same place: reversed, only the names move.
    private static readonly double[][] OutAndBack = [[47.4, 8.5], [47.5, 8.6], [47.4, 8.5]];
    private const string OutToHome = """[{"name":"Out"},{"name":"Buoy"},{"name":"Home"}]""";
    private static readonly RoutePointMeta?[] Mole = [null, new("Mole", null)];

    private static string Route(string name, double[][] coords, string description = "Mind the ferry",
        string pointMeta = "null") => $$"""
        { "name": "{{name}}", "description": "{{description}}",
          "feature": { "type": "Feature", "properties": { "coordinatesMeta": {{pointMeta}} },
            "geometry": { "type": "LineString",
              "coordinates": {{JsonSerializer.Serialize(coords.Select(c => new[] { c[1], c[0] }))}} } } }
        """;

    /// <summary>The points' names and descriptions once the helm has reversed
    /// the route.</summary>
    private static RoutePointMeta?[]? Reversed(RouteEdit edit) => edit.SourceMeta?.Reverse().ToArray();

    /// <summary>The routes of a signalk-server, and an app on it.</summary>
    private sealed class Boat : FakeResourceServer, IAsyncDisposable
    {
        public ResourceStore Store { get; }

        private Boat() : base("routes")
        {
            var api = new RouteApi(new HttpClient(this), ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
            Store = new ResourceStore(api, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
                ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance, TestClock.New());
        }

        public static async Task<Boat> LoadedAsync(params string[] routes)
        {
            var boat = new Boat();
            for (int i = 0; i < routes.Length; i++) boat.Server[$"r{i + 1}"] = JsonNode.Parse(routes[i])!;
            await boat.Store.RefreshAllAsync();
            return boat;
        }

        public ValueTask DisposeAsync() => Store.DisposeAsync();

        public RouteEdit Open()
        {
            var route = Store.GetRoute(Id)!;
            return new(route, route.Feature!.Geometry!.Coordinates.ToLineString());
        }

        public async Task<ResourceWriteResult<SignalkRoute>> Save(RouteEdit edit, string name, double[][] coords,
            RoutePointMeta?[]? pointMeta = null)
        {
            var changes = edit.Changes(name, coords, pointMeta);
            edit.Sending(changes);
            var r = await Store.UpdateRouteAsync(edit.RouteId!, changes);
            edit.Answered(changes, r.Outcome);
            return r;
        }

        /// <summary>A save of a new route, or a copy, as the page makes
        /// it.</summary>
        public Task<ResourceWriteResult<SignalkRoute>> SaveNew(RouteEdit edit, string name, double[][] coords) =>
            edit.SaveNewAsync(Store, edit.NewRoute(name, coords, null), () => Task.FromResult(
                edit.Original is { } original ? ApiResult<SignalkRoute>.Ok(original) : null),
                () => Task.CompletedTask);

        public string Name(string id = Id) => Server[id]["name"]!.GetValue<string>();

        public string PointNames() => string.Join(' ', Server[Id]["feature"]!["properties"]!["coordinatesMeta"]!.AsArray()
            .Select(p => p!["name"]!.GetValue<string>()));

        /// <summary>The longitudes of the stored points.</summary>
        public string Longitudes(string id = Id) =>
            string.Join(' ', Server[id]["feature"]!["geometry"]!["coordinates"]!.AsArray().Select(p => p![0]!.ToJsonString()));
    }

    private static RouteEdit NewEdit()
    {
        var route = new SignalkRoute { Id = Id, Name = "Run", Description = "Mind the ferry" };
        return new(route, Opened);
    }

    private static RouteDraft Draft(RouteEdit edit, double[][]? coords = null)
    {
        return edit.Draft(edit.RouteId, "Run", coords ?? Moved, Mole,
            edit.RouteId is null ? edit.NewRoute("Run", coords ?? Moved, Mole) : edit.Changes("Run", coords ?? Moved, Mole),
            new DateTime(2026, 4, 25, 12, 0, 0, DateTimeKind.Utc));
    }

    // --- What a save writes -------------------------------------------

    [Test]
    public async Task ASave_LeavesWhatTheHelmDidNotChange_AsAnotherClientLeftIt()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var (moved, renamed) = (boat.Open(), boat.Open());
        // Without its delta: the save is the first to hear of it.
        boat.Server[Id] = JsonNode.Parse(Route("Night run", Opened, "Buoy unlit"))!;

        await Assert.That((await boat.Save(moved, "Run", Moved)).Success).IsTrue();

        await Assert.That((boat.Name(), boat.Longitudes())).IsEqualTo(("Night run", "8.5 8.7"));
        await Assert.That(boat.Server[Id]["description"]!.GetValue<string>()).IsEqualTo("Buoy unlit");
        await Assert.That(boat.Store.GetRoute(Id)!.Name).IsEqualTo("Night run");

        await Assert.That((await boat.Save(renamed, "Dash", Opened)).Success).IsTrue();
        await Assert.That((boat.Name(), boat.Longitudes())).IsEqualTo(("Dash", "8.5 8.7"));
    }

    [Test]
    public async Task ASave_OverWaypointsAnotherClientChanged_IsRefused_WithTheirsOnTheChart()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        boat.Server[Id] = JsonNode.Parse(Route("Run", Theirs))!;

        var r = await boat.Save(edit, "Run", Moved);

        await Assert.That(r.Error!).Contains("another client changed its waypoints");
        await Assert.That(boat.Writes).IsEqualTo(0);
        await Assert.That(boat.Store.GetRoute(Id)!.Feature!.Geometry!.Coordinates.ToLineString().Length).IsEqualTo(3);
    }

    [Test]
    public async Task ASave_OfARouteThatWasDeleted_DoesNotBringItBack_AndTheNextMakesANewOne()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        boat.Server.Clear();

        var r = await boat.Save(edit, "Run", Moved);

        await Assert.That(r.Outcome).IsEqualTo(WriteOutcome.Gone);
        await Assert.That((boat.Writes, edit.RouteId, edit.Description)).IsEqualTo((0, null, "Mind the ferry"));
        // Even the opened points are nowhere but in the edit now.
        await Assert.That(edit.IsUnsaved("Run", Opened, null)).IsTrue();
        await Assert.That(boat.Store.GetRoute(Id)).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ARetry_GoesOverTheOpenedRoute_AsOverTheSaveThatGotNoAnswer(bool stored)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        if (stored) boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        else boat.Refuse = HttpStatusCode.BadGateway;
        await Assert.That((await boat.Save(edit, "Dash", Moved)).Outcome).IsEqualTo(WriteOutcome.Unknown);
        boat.BeforeAnswer = null;
        boat.Refuse = null;

        // Going back to the opened values is a change by now.
        await Assert.That(edit.IsUnsaved("Run", Opened, null)).IsTrue();
        await Assert.That((await boat.Save(edit, "Run", MovedAgain)).Success).IsTrue();

        await Assert.That((boat.Name(), boat.Longitudes())).IsEqualTo(("Run", "8.5 8.8"));
    }

    [Test]
    public async Task AnUnchangedEdit_WritesNothing_UnlessItsRouteHasPointsThatCannotBeRead()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var route = boat.Store.GetRoute(Id)!;

        await Assert.That(new RouteEdit(route, Opened).Changes("Run", Opened, null).IsEmpty).IsTrue();
        await Assert.That(new RouteEdit(route, Opened, leavesOut: true).Changes("Run", Opened, null).Coords).IsNotNull();
    }

    [Test]
    public async Task AReversedOutAndBackRoute_IsChanged_AndIsNotOnceItIsReversedBackOrStored()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", OutAndBack, pointMeta: OutToHome));
        var edit = boat.Open();
        var (opened, reversed) = (edit.SourceMeta, Reversed(edit));

        await Assert.That(edit.IsChanged("Run", OutAndBack, reversed)).IsTrue();
        await Assert.That(edit.IsUnsaved("Run", OutAndBack, reversed)).IsTrue();
        await Assert.That(edit.IsUnsaved("Run", OutAndBack, opened)).IsFalse();
        await Assert.That(edit.Changes("Run", OutAndBack, opened).IsEmpty).IsTrue();

        await Assert.That((await boat.Save(edit, "Run", OutAndBack, reversed)).Success).IsTrue();
        await Assert.That(boat.PointNames()).IsEqualTo("Home Buoy Out");

        edit.Stored(Id, "Run", OutAndBack, reversed);
        await Assert.That(edit.IsUnsaved("Run", OutAndBack, reversed)).IsFalse();
        await Assert.That(edit.IsUnsaved("Run", OutAndBack, opened)).IsTrue();
    }

    [Test]
    // Without names, and with what the panel does not show.
    [Arguments("null")]
    [Arguments("""[{"name":"WP1"},{"name":"WP2"},{"name":"WP3"}]""")]
    [Arguments("""[{"href":"/resources/waypoints/a"},null,null]""")]
    public async Task AReversedOutAndBackRouteWithoutNames_IsUnchanged(string pointMeta)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", OutAndBack, pointMeta: pointMeta));
        var edit = boat.Open();

        await Assert.That(edit.IsUnsaved("Run", OutAndBack, Reversed(edit))).IsFalse();
        await Assert.That(edit.Changes("Run", OutAndBack, Reversed(edit)).IsEmpty).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnOutAndBackRouteReversedBack_AfterASaveWithoutAnAnswer_HasItsOpenedNames(bool stored)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", OutAndBack, pointMeta: OutToHome));
        var edit = boat.Open();
        if (stored) boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        else boat.Refuse = HttpStatusCode.BadGateway;
        await boat.Save(edit, "Run", OutAndBack, Reversed(edit));
        await Assert.That(boat.PointNames()).IsEqualTo(stored ? "Home Buoy Out" : "Out Buoy Home");
        boat.BeforeAnswer = null;
        boat.Refuse = null;

        await Assert.That((await boat.Save(edit, "Run", OutAndBack, edit.SourceMeta)).Success).IsTrue();

        await Assert.That(boat.PointNames()).IsEqualTo("Out Buoy Home");
    }

    [Test]
    public async Task ANewRoute_IsInTheCacheUnderTheIdItWasGiven()
    {
        await using var boat = await Boat.LoadedAsync();

        var r = await boat.Store.CreateRouteAsync("r9", "Run", Moved);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(boat.Server.Keys).IsEquivalentTo(["r9"]);
        await Assert.That(boat.Store.GetRoute("r9")!.Name).IsEqualTo("Run");
    }

    [Test]
    public async Task ANewRouteThatAProxyLost_MayBeStored()
    {
        await using var boat = await Boat.LoadedAsync();
        boat.Refuse = HttpStatusCode.GatewayTimeout;

        var r = await boat.Store.CreateRouteAsync("r9", "Run", Moved);

        await Assert.That(r.Outcome).IsEqualTo(WriteOutcome.Unknown);
        await Assert.That(boat.Store.Routes.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ACopy_HasWhatTheEditDoesNotShow_AlsoOfARouteDeletedMeanwhile(bool isDeleted)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        boat.Server[Id]["plannedBy"] = "other-client";
        await boat.Store.RefreshAllAsync();
        var edit = boat.Open();
        if (isDeleted)
        {
            boat.Server.Clear();
            await boat.Save(edit, "Run", Moved);
        }

        await Assert.That((edit.OriginalId, edit.Original!.Id)).IsEqualTo((Id, Id));
        var r = await boat.SaveNew(edit, "Run (copy)", Moved);

        await Assert.That(boat.Server[r.Value!.Id]["plannedBy"]!.GetValue<string>()).IsEqualTo("other-client");
        await Assert.That((boat.Name(r.Value.Id), boat.Longitudes(r.Value.Id))).IsEqualTo(("Run (copy)", "8.5 8.7"));
        // The next copy is one of the route just made.
        edit.Stored(r.Value.Id, "Run (copy)", Moved, null);
        await Assert.That(edit.OriginalId).IsEqualTo(r.Value.Id);
        await Assert.That(edit.Original).IsNull();
    }

    [Test]
    [MatrixDataSource]
    public async Task ANewRouteOrACopy_SavedAgainAfterALostAnswer_IsThereOnce(
        [Matrix(true, false)] bool isCopy, [Matrix(true, false)] bool stored, [Matrix(true, false)] bool restored)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = isCopy ? boat.Open() : new RouteEdit("Run");
        if (stored) boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        else boat.Refuse = HttpStatusCode.BadGateway;
        var draft = edit.Draft(null, "Dash", Moved, null, edit.NewRoute("Dash", Moved, null), default);
        await Assert.That((await boat.SaveNew(edit, "Dash", Moved)).Outcome).IsEqualTo(WriteOutcome.Unknown);
        boat.BeforeAnswer = null;
        boat.Refuse = null;
        if (restored) edit = new RouteEdit(draft);

        var r = await boat.SaveNew(edit, "Night dash", MovedAgain);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(boat.Server.Keys).IsEquivalentTo([Id, r.Value!.Id]);
        await Assert.That((boat.Name(r.Value.Id), boat.Longitudes(r.Value.Id))).IsEqualTo(("Night dash", "8.5 8.8"));
        await Assert.That((boat.Name(), boat.Longitudes())).IsEqualTo(("Run", "8.5 8.6"));
    }

    [Test]
    [MatrixDataSource]
    public async Task ANewRouteThatAnotherClientChangedAfterItsAnswerWasLost_IsNotWrittenOver_AndTheNextSaveGoesBesideIt(
        [Matrix(true, false)] bool isCopy, [Matrix(true, false)] bool restored,
        [Matrix("points", "name", "unreadable")] string what)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = isCopy ? boat.Open() : new RouteEdit("Run");
        string lost = edit.NewId;
        var draft = await LoseANewSaveAsync(boat, edit);
        string theirs = what switch
        {
            "points" => Route("Dash", Theirs),
            "name" => Route("Night dash", Moved),
            _ => """{ "name": "Dash" }""",
        };
        boat.Server[lost] = JsonNode.Parse(theirs)!;
        if (restored) edit = new RouteEdit(draft);

        await Assert.That((await boat.SaveNew(edit, "Dash", MovedAgain)).Outcome).IsEqualTo(WriteOutcome.Changed);
        var beside = await boat.SaveNew(edit, "Dash", MovedAgain);

        await Assert.That(boat.Server.Keys).IsEquivalentTo([Id, lost, beside.Value!.Id]);
        await Assert.That(JsonNode.DeepEquals(boat.Server[lost], JsonNode.Parse(theirs))).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ANewRouteWhoseRetryIsRefused_IsStillThereOnceAfterTheNextOne(bool isRead)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        await LoseANewSaveAsync(boat, edit);
        if (isRead) boat.Refuse = HttpStatusCode.InternalServerError;
        else boat.RefuseReads = HttpStatusCode.InternalServerError;
        await Assert.That((await boat.SaveNew(edit, "Dash", MovedAgain)).Outcome).IsEqualTo(WriteOutcome.Refused);
        boat.Refuse = boat.RefuseReads = null;

        var r = await boat.SaveNew(edit, "Dash", MovedAgain);

        await Assert.That(boat.Server.Keys).IsEquivalentTo([Id, r.Value!.Id]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ACopyWithoutAnAnswer_IsFoundAgainAfterASaveOfTheRouteItself(bool restored)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        await LoseANewSaveAsync(boat, edit);
        await Assert.That(edit.PendingCopy).IsEqualTo("Dash");
        var draft = Draft(edit);
        await boat.Save(edit, "Run", Moved);
        if (restored) edit = new RouteEdit(draft);
        else edit.Stored(Id, "Run", Moved, null);

        // The copy is still to lose, and nothing of the route itself.
        if (!restored) await Assert.That((edit.IsUnsaved("Run", Moved, null), edit.IsChanged("Run", Moved, null))).IsEqualTo((true, false));
        var r = await boat.SaveNew(edit, "Dash", MovedAgain);

        await Assert.That(boat.Server.Keys).IsEquivalentTo([Id, r.Value!.Id]);
    }

    [Test]
    public async Task ADrawingWhoseRouteIsGone_DoesNotGoOverACopyWithoutAnAnswer()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        string copy = edit.NewId;
        await LoseANewSaveAsync(boat, edit);
        boat.Server.Remove(Id);
        await boat.Save(edit, "Run", MovedAgain);

        var r = await boat.SaveNew(edit, "Run", MovedAgain);

        await Assert.That(boat.Server.Keys).IsEquivalentTo([copy, r.Value!.Id]);
        await Assert.That(boat.Longitudes(copy)).IsEqualTo("8.5 8.7");
    }

    [Test]
    public async Task ANewRoute_IsMadeAlsoWhileNothingCanBeRead()
    {
        await using var boat = await Boat.LoadedAsync();
        boat.RefuseReads = HttpStatusCode.BadGateway;

        var r = await boat.SaveNew(new RouteEdit("Run"), "Run", Moved);

        await Assert.That((r.Success, boat.Server.Count)).IsEqualTo((true, 1));
    }

    [Test]
    [Arguments(404)]
    [Arguments(200)]
    public async Task ANewRouteWhoseOriginalIsGoneOrOfNoUse_IsMade_AndKnownAsSuch_AlsoAfterAReload(int status)
    {
        await using var boat = await Boat.LoadedAsync();
        var edit = NewEdit();
        var route = edit.NewRoute("Dash", Moved, null);
        RouteDraft? kept = null;
        boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        await edit.SaveNewAsync(boat.Store, route,
            () => Task.FromResult<ApiResult<SignalkRoute>?>(ApiResult<SignalkRoute>.Fail("no route", status)),
            () =>
            {
                kept = edit.Draft(null, "Dash", Moved, null, route, default);
                return Task.CompletedTask;
            });
        boat.BeforeAnswer = null;

        edit = new RouteEdit(kept!);
        await boat.SaveNew(edit, "Dash", Moved);

        await Assert.That((boat.Server.Count, edit.IsOriginalLost)).IsEqualTo((1, true));
        edit.Stored(edit.NewId, "Dash", Moved, null);
        await Assert.That(edit.IsOriginalLost).IsFalse();
    }

    [Test]
    public async Task ALateSaveOfARouteFoundGoneSince_LeavesTheNewOneItsPlace()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        var given = Draft(edit, Theirs);
        boat.Server.Remove(Id);
        await boat.Save(edit, "Run", MovedAgain);
        string place = edit.NewId;
        await LoseANewSaveAsync(boat, edit);

        await Assert.That(edit.StoredLate(given, Id, isCopy: false)).IsFalse();
        var r = await boat.SaveNew(edit, "Run", MovedAgain);

        await Assert.That((edit.RouteId, r.Value!.Id)).IsEqualTo((null, place));
    }

    /// <summary>Saves a new route, or a copy, that the server stores without
    /// an answer; returns the draft of it.</summary>
    private static async Task<RouteDraft> LoseANewSaveAsync(Boat boat, RouteEdit edit)
    {
        var draft = edit.Draft(null, "Dash", Moved, null, edit.NewRoute("Dash", Moved, null), default);
        boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        await boat.SaveNew(edit, "Dash", draft.Coords);
        boat.BeforeAnswer = null;
        return draft;
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ACopyAfterAStoredOne_IsAnotherRoute(bool isLate, bool routeSavedSince)
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        var draft = edit.Draft(null, "Dash", Moved, null, edit.NewRoute("Dash", Moved, null), default);
        var first = await boat.SaveNew(edit, "Dash", Moved);
        if (routeSavedSince)
        {
            Draft(edit, MovedAgain);
            edit.DraftKept();
        }
        if (isLate) edit.StoredLate(draft, first.Value!.Id, isCopy: true);
        else edit.Stored(first.Value!.Id, "Dash", Moved, null);
        await Assert.That((edit.KeptDraft is not null, edit.KeptDraft?.NewRoute)).IsEqualTo((routeSavedSince, null));

        var second = await boat.SaveNew(edit, "Dash", MovedAgain);

        await Assert.That(boat.Server.Keys).IsEquivalentTo([Id, first.Value!.Id, second.Value!.Id]);
    }

    [Test]
    public async Task ALateAnswerToANewRoute_LetsTheNextSaveGoOverTheOneSentSince()
    {
        await using var boat = await Boat.LoadedAsync();
        var edit = new RouteEdit("Run");
        var given = Draft(edit);
        string id = edit.NewId;
        boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        await boat.SaveNew(edit, "Run", Moved);
        Draft(edit, MovedAgain);
        edit.DraftKept();
        await boat.SaveNew(edit, "Run", MovedAgain);
        boat.BeforeAnswer = null;

        await Assert.That(edit.StoredLate(given, id, isCopy: false)).IsFalse();

        // The draft of the later save is kept.
        await Assert.That((edit.RouteId, edit.HasDraft)).IsEqualTo((id, true));
        // A copy made from here on goes to a place of its own.
        await Assert.That(edit.NewId).IsNotEqualTo(id);
        await Assert.That(edit.PendingCopy).IsNull();
        await Assert.That((await boat.Save(edit, "Run", Theirs)).Success).IsTrue();
        await Assert.That(boat.Server.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ARouteThatBecomesOfNoUseWhileASaveReadsIt_IsNotWrittenOver()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var edit = boat.Open();
        boat.DuringTheNextRead(() =>
        {
            boat.Server[Id] = JsonNode.Parse("""{ "name": "Run" }""")!;
            boat.Store.HandleResourceDelta("routes", Id, JsonElement.Parse(boat.Server[Id].ToJsonString()));
        });

        var r = await boat.Save(edit, "Run", Moved);

        await Assert.That((r.Outcome, boat.Writes)).IsEqualTo((WriteOutcome.Changed, 0));
        await Assert.That(boat.Store.GetRoute(Id)).IsNull();
        await Assert.That(boat.Store.Unusable.Single().Id).IsEqualTo(Id);
    }

    // --- What ending an edit loses, and its draft ---------------------

    [Test]
    public async Task AnEdit_IsUnsaved_OnceItsNameOrItsPointsChanged_AndNotAfterTheyAreStored()
    {
        var edit = NewEdit();

        await Assert.That(edit.IsUnsaved("Run", [[47.4, 8.5], [47.5, 8.6]], null)).IsFalse();
        await Assert.That(edit.IsUnsaved("Dash", Opened, null)).IsTrue();
        await Assert.That(edit.IsUnsaved("Run", Moved, null)).IsTrue();
        await Assert.That(edit.IsUnsaved("Run", [Opened[0]], null)).IsTrue();

        edit.DraftKept();
        await Assert.That(edit.IsUnsaved("Run", Opened, null)).IsTrue();

        edit.Stored(Id, "Dash", Moved, null);
        await Assert.That(edit.IsUnsaved("Dash", Moved, null)).IsFalse();
        await Assert.That(edit.IsUnsaved("Run", Opened, null)).IsTrue();
    }

    [Test]
    public async Task AStoredSave_LeavesNothingOfItToWriteOrToLose()
    {
        var edit = new RouteEdit(new SignalkRoute { Id = Id, Name = "Run" }, Opened, leavesOut: true);
        edit.Sending(edit.Changes("Run", Moved, null));

        edit.Stored(Id, "Run", Moved, null);

        await Assert.That(edit.IsUnsaved("Run", Moved, null)).IsFalse();
        await Assert.That(edit.Changes("Dash", Moved, null).Coords).IsNull();
    }

    [Test]
    public async Task ARestoredEdit_GoesOnFromItsDraft_OverWhatItsSaveMayHaveStored()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var draft = Draft(boat.Open());

        var edit = new RouteEdit(draft);

        await Assert.That((edit.RouteId, edit.DraftId, edit.Description, edit.SourceMeta![1]!.Name))
            .IsEqualTo((Id, draft.Id, "Mind the ferry", "Mole"));
        await Assert.That(edit.IsUnsaved("Run", Moved, null)).IsTrue();
        await Assert.That(edit.HasDraft).IsTrue();
        // The save the draft was kept for got through.
        boat.Server[Id] = JsonNode.Parse(Route("Run", Moved))!;
        await Assert.That((await boat.Save(edit, "Run", MovedAgain)).Success).IsTrue();
        await Assert.That(boat.Longitudes()).IsEqualTo("8.5 8.8");
    }

    [Test]
    public async Task ARestoredEdit_WritesOnlyWhatItsSaveMayHaveChanged()
    {
        var renamed = NewEdit();
        var draft = renamed.Draft(Id, "Dash", Opened, null, renamed.Changes("Dash", Opened, null), default);
        var moved = NewEdit();
        var moving = moved.Draft(Id, "Run", Moved, null, moved.Changes("Run", Moved, null), default);

        await Assert.That(new RouteEdit(draft).Changes("Dash", Opened, null).Coords).IsNull();
        await Assert.That(new RouteEdit(moving).Changes("Run", Moved, null).Name).IsNull();
    }

    [Test]
    public async Task ARestoredCopy_KnowsItsOriginal()
    {
        var gone = NewEdit();
        gone.Answered(gone.Changes("Run", Moved, null), WriteOutcome.Gone);
        var copy = new RouteEdit(NewEdit().Draft(null, "Run (copy)", Moved, null, NewEdit().NewRoute("Run (copy)", Moved, null), default));

        await Assert.That((copy.RouteId, copy.OriginalId)).IsEqualTo((null, Id));
        await Assert.That(new RouteEdit(Draft(gone)).OriginalId).IsEqualTo(Id);
        // Neither a new route nor a save over the opened one is a copy.
        await Assert.That(Draft(new RouteEdit("Run")).CopyOf).IsNull();
        await Assert.That(Draft(NewEdit()).CopyOf).IsNull();
    }

    [Test]
    public async Task ARestoredEdit_OfAnOlderBuild_DoesNotOverwriteAnotherClientsWaypoints()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Theirs));
        var edit = new RouteEdit(Draft(boat.Open()) with { OpenedName = null, OpenedCoords = null });

        await Assert.That((await boat.Save(edit, "Run", Moved)).Outcome).IsEqualTo(WriteOutcome.Changed);
        await Assert.That(boat.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task ARestoredEdit_WritesOverAnySaveOfTheEditThatWasStored_BackToTheOpenedPoints()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var given = boat.Open();
        boat.Refuse = HttpStatusCode.BadGateway;
        await boat.Save(given, "Dash", Moved);
        boat.Refuse = null;
        // The first save was stored after all; the draft is of the second,
        // which wrote back what was opened.
        boat.Server[Id] = JsonNode.Parse(Route("Dash", Moved))!;
        var edit = new RouteEdit(Draft(given, Opened));

        await Assert.That((await boat.Save(edit, "Run", Opened)).Success).IsTrue();

        await Assert.That((boat.Name(), boat.Longitudes())).IsEqualTo(("Run", "8.5 8.6"));
    }

    [Test]
    public async Task ARestoredEdit_OfARouteWithPointsThatCannotBeRead_StillWritesThePoints()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened));
        var given = new RouteEdit(boat.Store.GetRoute(Id)!, Opened, leavesOut: true);

        var edit = new RouteEdit(Draft(given, Opened));

        await Assert.That(edit.Changes("Run", Opened, null).Coords).IsNotNull();
    }

    [Test]
    public async Task TwoEditsOfOneRoute_HaveDraftsOfTheirOwn()
    {
        var first = Draft(NewEdit());

        await Assert.That(first.Id).IsNotNull();
        await Assert.That(Draft(NewEdit()).Id).IsNotEqualTo(first.Id);
    }

    [Test]
    public async Task ALateAnswer_ToTheLastSave_IsAsGoodAsOneInTime()
    {
        var edit = new RouteEdit("Run");
        var draft = Draft(edit);
        edit.DraftKept();

        await Assert.That(edit.StoredLate(draft, "r9", isCopy: false)).IsTrue();

        await Assert.That(edit.RouteId).IsEqualTo("r9");
        await Assert.That(edit.IsUnsaved("Run", Moved, Mole)).IsFalse();
    }

    [Test]
    public async Task AnEditGivenUp_HasNoDraftForALateAnswerToKeep()
    {
        var edit = NewEdit();
        var copy = Draft(edit);
        edit.DraftKept();
        Draft(edit, MovedAgain);
        edit.DraftDropped();

        await Assert.That(edit.StoredLate(copy, "r9", isCopy: true)).IsFalse();
        await Assert.That(edit.KeptDraft).IsNull();
    }

    [Test]
    public async Task ARestoredDraftWithoutANameOrTheOpenedPoints_CountsAsChanged_AndWritesBoth()
    {
        // As a draft of an earlier version has it.
        var unnamed = new RouteEdit(new RouteDraft(Id, null, Moved, ""));
        var named = new RouteEdit(new RouteDraft(Id, "Run", Moved, "", OpenedName: "Run"));

        var changes = unnamed.Changes("Dash", Moved, null);

        await Assert.That(changes.Name).IsEqualTo("Dash");
        await Assert.That(changes.Coords).IsSameReferenceAs(Moved);
        await Assert.That(named.IsChanged("Run", Moved, null)).IsTrue();
        // No name was written, so none has to be written again.
        var unopened = new RouteEdit(new RouteDraft(Id, null, Moved, "", OpenedName: ""));
        await Assert.That(unopened.Changes("", Moved, null).Name).IsNull();
    }

    [Test]
    public async Task ASaveOfTheNameOnly_AddsNoPointsToThoseTheServerMayHave()
    {
        await using var boat = await Boat.LoadedAsync(Route("Run", Opened, pointMeta: """[null,{"name":"Mole"}]"""));
        var edit = boat.Open();
        var named = edit.SourceMeta;
        var renamed = edit.Changes("Dash", Opened, named);
        edit.Sending(renamed);
        edit.Answered(renamed, WriteOutcome.Unknown);

        await Assert.That(edit.Changes("Dash", Opened, named).PointMeta).IsNull();
        var next = edit.Changes("Dash", Moved, named);

        // Points that are written go with their names.
        await Assert.That(next.PointMeta).IsSameReferenceAs(named);
        await Assert.That(next.KnownCoords.Count).IsEqualTo(1);
        await Assert.That(StoredPoints.Same(next.KnownCoords[0], Opened)).IsTrue();
    }

    [Test]
    public async Task ALateAnswerToAnEarlierNewRoute_WhoseSaveHasMovedOn_ChangesNothing()
    {
        var edit = new RouteEdit("Run");
        var given = Draft(edit);
        Draft(edit, MovedAgain);

        await Assert.That(edit.StoredLate(given, "elsewhere", isCopy: false)).IsFalse();

        await Assert.That(edit.RouteId).IsNull();
    }

    [Test]
    public async Task ALateAnswerToAnEarlierSaveOfARoute_LetsTheNextOneWriteTheOpenedPointsBack()
    {
        var edit = NewEdit();
        var given = Draft(edit);
        Draft(edit, MovedAgain);

        await Assert.That(edit.StoredLate(given, Id, isCopy: false)).IsFalse();

        // The server has the moved points now.
        await Assert.That(edit.Changes("Run", Opened, null).Coords).IsSameReferenceAs(Opened);
    }

    [Test]
    [Arguments(null)]
    [Arguments("HTTP 500")]
    public async Task ACopyWhoseOriginalCannotBeRead_IsNotMade(string? error)
    {
        await using var boat = await Boat.LoadedAsync();
        var edit = NewEdit();

        var r = await edit.SaveNewAsync(boat.Store, edit.NewRoute("Dash", Moved, null),
            () => Task.FromResult<ApiResult<SignalkRoute>?>(ApiResult<SignalkRoute>.Fail(error, 500)),
            () => Task.CompletedTask);

        await Assert.That((r.Outcome, boat.Server.Count)).IsEqualTo((WriteOutcome.Refused, 0));
        string why = error is null ? "" : $" ({error})";
        await Assert.That(r.Error).IsEqualTo(
            $"the original route could not be read, and without it the new one would lose its altitudes and other data{why}"
            + ". Nothing was saved and the drawing is kept: save again once the route can be read");
    }

    [Test]
    public async Task ASaveOfNothing_LeavesNothingToLose()
    {
        var edit = NewEdit();

        edit.Sending(edit.Changes("Run", Opened, null));

        await Assert.That(edit.IsUnsaved("Run", Opened, null)).IsFalse();
    }

    [Test]
    public async Task ARetriedSave_IsInTheDraftOnce()
    {
        var edit = NewEdit();
        for (int i = 0; i < 2; i++)
        {
            double[][] copy = [.. Moved];
            var changes = edit.Changes("Run", copy, null);
            edit.Sending(changes);
            edit.Answered(changes, WriteOutcome.Unknown);
        }

        await Assert.That(Draft(edit, MovedAgain).SentCoords!.Length).IsEqualTo(1);
        // Back at the opened points, a save still has to write them.
        await Assert.That(edit.Changes("Run", Opened, null).Coords).IsNotNull();
    }

    [Test]
    public async Task ADraft_TellsWhenItWasMade_AndEachSaveOfANewRouteOnce()
    {
        await using var boat = await Boat.LoadedAsync();
        var edit = new RouteEdit("Run");
        boat.Refuse = HttpStatusCode.BadGateway;
        await boat.SaveNew(edit, "Run", Moved);
        await boat.SaveNew(edit, "Run", [.. Moved]);
        await boat.SaveNew(edit, "Run", MovedAgain);

        var draft = edit.Draft(null, "Dash", MovedAgain, null, edit.NewRoute("Dash", MovedAgain, null),
            new DateTime(2026, 4, 25, 12, 0, 0, DateTimeKind.Utc));

        await Assert.That(draft.SavedAtIso).IsEqualTo("2026-04-25T12:00:00.0000000Z");
        await Assert.That(draft.NewRoute!.Sent.Select(s => (s.Name, s.Coords[1][1])))
            .IsEquivalentTo([("Run", 8.7), ("Run", 8.8), ("Dash", 8.8)]);
    }

    [Test]
    public async Task ALateCopy_LeavesTheEditOnItsOwnRoute()
    {
        var edit = NewEdit();
        var draft = Draft(edit);
        edit.DraftKept();

        await Assert.That(edit.StoredLate(draft, "r9", isCopy: true)).IsTrue();

        await Assert.That((edit.RouteId, edit.HasDraft)).IsEqualTo((Id, false));
        await Assert.That(edit.IsUnsaved("Run", Moved, null)).IsTrue();
    }

    [Test]
    [Arguments("Run", "Run", "Run (copy)")]
    [Arguments("Run", "Dash", "Dash")]
    [Arguments("Run (copy)", "Run (copy)", "Run (copy)")]
    [Arguments("Run", " ", "default of the new one")]
    [Arguments("", "", "default of the new one")]
    public async Task ACopy_IsNamedAsOne_UnlessTheHelmNamedIt(string opened, string entered, string name)
    {
        var edit = new RouteEdit(new SignalkRoute { Id = Id, Name = opened }, Opened);

        await Assert.That(edit.NameToSave(entered, asCopy: true, id => id == edit.NewId ? "default of the new one" : id))
            .IsEqualTo(name);
    }

    [Test]
    [Arguments("Run", "Run", "Run")]
    [Arguments("Run", "Dash", "Dash")]
    [Arguments("Run", "", "default of r1")]
    [Arguments(null, "", "")]
    [Arguments(null, " ", "default of r1")]
    public async Task ARouteThatHadNoName_KeepsNone_AndAnotherGetsOneForAnEmptiedName(string? opened, string entered, string name)
    {
        var edit = new RouteEdit(new SignalkRoute { Id = Id, Name = opened }, Opened);

        await Assert.That(edit.NameToSave(entered, asCopy: false, id => $"default of {id}")).IsEqualTo(name);
    }

    [Test]
    public async Task ANewRouteWithoutAName_GetsTheDefault()
    {
        var edit = new RouteEdit("");

        await Assert.That(edit.NameToSave("", asCopy: false, id => $"default of {id}")).IsEqualTo($"default of {edit.NewId}");
    }
}

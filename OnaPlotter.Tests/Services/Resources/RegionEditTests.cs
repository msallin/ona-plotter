using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// An edit of a region from its opening to the server, the cache and the
/// hazard alarm: <see cref="RegionEditSession"/>, <see cref="RegionApi"/> and
/// <see cref="ResourceStore"/> together, against a server that keeps what it
/// is given. The WebSocket is down unless a test sends a delta.
/// </summary>
public class RegionEditTests
{
    private const string Id = "g1";
    // West of 9 E, and east of it, in GeoJSON order.
    private const string WestRing = "[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.5],[8.5,47.4]]";
    private const string EastRing = "[[9.5,47.4],[9.6,47.4],[9.6,47.5],[9.5,47.5],[9.5,47.4]]";
    private const string ThirdRing = "[[10.5,47.4],[10.6,47.4],[10.6,47.5],[10.5,47.5],[10.5,47.4]]";
    private static readonly double[][] MovedWest = [[47.4, 8.4], [47.4, 8.6], [47.5, 8.6], [47.5, 8.5]];
    private static readonly double[][] MovedAgain = [[47.4, 8.3], [47.4, 8.6], [47.5, 8.6], [47.5, 8.5]];

    private static string Region(string name, bool isHazard, params string[] rings) => $$"""
        { "name": "{{name}}", "description": "Rocks", "isHazard": {{(isHazard ? "true" : "false")}},
          "feature": { "type": "Feature", "geometry": {{(rings.Length == 1
              ? $$"""{ "type": "Polygon", "coordinates": [{{rings[0]}}] }"""
              : $$"""{ "type": "MultiPolygon", "coordinates": [{{string.Join(",", rings.Select(r => $"[{r}]"))}}] }""")}} } }
        """;

    /// <summary>The regions of a signalk-server, and an app on it.</summary>
    private sealed class Boat : FakeResourceServer, IAsyncDisposable
    {
        public ResourceStore Store { get; }

        public FakeTimeProvider Time { get; } = TestClock.New();

        public Boat(params (string Id, string Json)[] regions) : base("regions")
        {
            foreach (var (id, json) in regions) Server[id] = JsonNode.Parse(json)!;
            var api = new RegionApi(new HttpClient(this), ApiTestHelpers.FixedBaseUrl(), Time,
                NullLogger<RegionApi>.Instance);
            Store = new ResourceStore(new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), api,
                ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance, Time);
        }

        public ValueTask DisposeAsync() => Store.DisposeAsync();

        public static async Task<Boat> LoadedAsync(params (string Id, string Json)[] regions)
        {
            var boat = new Boat(regions);
            await boat.Store.RefreshAllAsync();
            return boat;
        }

        /// <summary>Another client's write, with its delta.</summary>
        public void Change(string id, string? json)
        {
            if (json is null) Server.Remove(id); else Server[id] = JsonNode.Parse(json)!;
            Delta(id);
        }

        public void Delta(string id) => Store.HandleResourceDelta("regions", id,
            JsonDocument.Parse(Server.TryGetValue(id, out var r) ? r.ToJsonString() : "null").RootElement);

        public RegionEditSession Open(string id = Id) => new(Store.GetRegion(id)!);

        public async Task<ResourceWriteResult<SignalkRegion>> Save(RegionEditSession edit, string name, bool isHazard, double[][] vertices, CancellationToken ct = default)
        {
            var changes = edit.Changes(name, isHazard, vertices);
            edit.Sending(changes);
            var r = await Store.UpdateRegionAsync(edit.RegionId, changes, ct);
            edit.Answered(changes, r.Outcome);
            return r;
        }

        public int HazardAlarmsAt(double lat, double lon)
        {
            var nav = new NavigationData(TestClock.New());
            nav.ApplyPosition(lat, lon);
            return new HazardousRegionAlarmRule(Store)
                .CheckMany(new AlarmEvaluationContext(nav, [], new FakeSettings(), TestClock.FixedUtcNow, _ => false)).Count();
        }
    }

    private static string Coordinates(JsonNode region) => region["feature"]!["geometry"]!["coordinates"]!.ToJsonString();

    // --- What can be edited -------------------------------------------

    [Test]
    [Arguments("""{ "type": "Polygon", "coordinates": [[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]] }""", true)]
    [Arguments("""{ "type": "MultiPolygon", "coordinates": [[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]],[[[8.5,null],[8.6,47.4],[8.6,47.5]]]] }""", false)]
    [Arguments("""{ "type": "Point", "coordinates": [8.5,47.4] }""", false)]
    public async Task ARegion_IsEditable_OnlyWhenAllOfItWasRead(string geometry, bool editable)
    {
        await using var boat = await Boat.LoadedAsync((Id, $$"""{ "name": "Reef", "feature": { "type": "Feature", "geometry": {{geometry}} } }"""));

        await Assert.That(boat.Store.GetRegion(Id)!.IsEditable).IsEqualTo(editable);
    }

    [Test]
    [Arguments("""{ "type": "Polygon", "coordinates": [[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]] }""", false)]
    [Arguments("""{ "type": "Polygon", "coordinates": [[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]],[[8.58,47.42],[8.59,47.42],[8.59,47.43],[8.58,47.42]]] }""", true)]
    [Arguments("""{ "type": "MultiPolygon", "coordinates": [[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]]] }""", false)]
    [Arguments("""{ "type": "MultiPolygon", "coordinates": [[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]],[[[9.5,47.4],[9.6,47.4],[9.6,47.5],[9.5,47.4]]]] }""", true)]
    public async Task AnEdit_KnowsWhetherTheRegionHasMoreThanItsOutline(string geometry, bool isPart)
    {
        await using var boat = await Boat.LoadedAsync((Id, $$"""{ "name": "Reef", "feature": { "type": "Feature", "geometry": {{geometry}} } }"""));

        await Assert.That(boat.Open().IsPart).IsEqualTo(isPart);
    }

    // --- What ending an edit loses ------------------------------------

    [Test]
    public async Task ARegionWithoutNameOrDescription_OpensWithEmptyOnes()
    {
        double[][] ring = [[47, 8], [47, 9], [48, 9], [47, 8]];

        var edit = new RegionEditSession(new SignalkRegion { Id = "g1", OuterRings = [ring] });

        await Assert.That(edit.Description).IsEqualTo("");
        await Assert.That(edit.IsUnsaved("", false, edit.OpenedOutline)).IsFalse();
    }

    [Test]
    public async Task TheHelmIsOfferedSizesUpToTwoMiles()
        => await Assert.That(RegionDraft.RadiusPresets).IsEquivalentTo(new double[] { 100, 250, 500, 1852, 3704 });

    [Test]
    public async Task ANewRegion_IsUnsaved_FromItsFirstVertexOn()
    {
        var edit = new RegionEditSession("new", "");

        await Assert.That(edit.IsUnsaved("Reef", true, [])).IsFalse();
        await Assert.That(edit.IsUnsaved("Reef", true, [[47.4, 8.4]])).IsTrue();
    }

    [Test]
    public async Task AnEdit_IsUnsaved_OnceTheHelmChangedSomething_OrASaveHadNoAnswer()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        var edit = boat.Open();
        var opened = edit.OpenedOutline;

        edit.Sending(edit.Changes("Reef", true, opened));
        await Assert.That(edit.IsUnsaved("Reef", true, opened)).IsFalse();
        await Assert.That(edit.IsUnsaved("Bank", true, opened)).IsTrue();
        await Assert.That(edit.IsUnsaved("Reef", false, opened)).IsTrue();
        await Assert.That(edit.IsUnsaved("Reef", true, MovedWest)).IsTrue();

        var changes = edit.Changes("Reef", true, MovedWest);
        edit.Sending(changes);
        edit.Answered(changes, WriteOutcome.Unknown);
        await Assert.That(edit.IsUnsaved("Reef", true, opened)).IsTrue();
    }

    // --- Which outline a save replaces --------------------------------

    [Test]
    public async Task ASave_ReplacesTheOutlineThatWasOpened_WhereverItIsNow()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing, EastRing)));
        var edit = boat.Open();
        boat.Change(Id, Region("Reef", true, ThirdRing, EastRing, WestRing));

        var r = await boat.Save(edit, "Reef", true, MovedWest);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(Coordinates(boat.Server[Id])).IsEqualTo(
            $"[[{ThirdRing}],[{EastRing}],[[[8.4,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.5],[8.4,47.4]]]]");
    }

    [Test]
    public async Task ASave_OfAnOutlineThatIsGone_IsRefused_AndSendsNothing()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing, EastRing)));
        var edit = boat.Open();
        boat.Change(Id, Region("Reef", true, EastRing));

        var r = await boat.Save(edit, "Reef", true, MovedWest);

        await Assert.That(r.Error!).Contains("changed or removed");
        await Assert.That(boat.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task ASave_OfARegionThatWasDeleted_DoesNotBringItBack_ButCanBeStoredAsANewOne()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        var edit = boat.Open();
        // Without its delta: the save is the first to hear of it.
        boat.Server.Clear();

        var r = await boat.Save(edit, "Reef", true, MovedWest);

        await Assert.That(r.Outcome).IsEqualTo(WriteOutcome.Gone);
        await Assert.That(boat.Writes).IsEqualTo(0);
        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(0);
        var asNew = edit.AsNew();
        await Assert.That((asNew.IsNew, asNew.Description, asNew.RegionId == Id)).IsEqualTo((true, "Rocks", false));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ARetry_FindsTheOutline_WhetherOrNotTheFailedSaveWasStored(bool stored)
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing, EastRing)));
        var edit = boat.Open();
        if (stored)
        {
            // Stored and seen by its delta, but the answer never came.
            boat.BeforeAnswer = () => { boat.Delta(Id); throw new HttpRequestException("reset"); };
        }
        else boat.Refuse = HttpStatusCode.InternalServerError;
        await Assert.That((await boat.Save(edit, "Reef", true, MovedWest)).Success).IsFalse();
        boat.BeforeAnswer = null;
        boat.Refuse = null;

        var r = await boat.Save(edit, "Reef", true, MovedAgain);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(Coordinates(boat.Server[Id])).IsEqualTo(
            $"[[[[8.3,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.5],[8.3,47.4]]],[{EastRing}]]");
    }

    [Test]
    public async Task ARetry_FindsTheOutline_OfASaveThatWasGivenUpAfterItWasStored()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        var edit = boat.Open();
        using var limit = new CancellationTokenSource();
        boat.BeforeAnswer = () => { limit.Cancel(); limit.Token.ThrowIfCancellationRequested(); };
        await Assert.That(async () => await boat.Save(edit, "Reef", true, MovedWest, limit.Token))
            .Throws<OperationCanceledException>();
        boat.BeforeAnswer = null;

        await Assert.That((await boat.Save(edit, "Reef", true, MovedAgain)).Success).IsTrue();

        await Assert.That(boat.HazardAlarmsAt(47.41, 8.35)).IsEqualTo(1);
    }

    [Test]
    public async Task GoingBackToTheOpenedOutline_AfterASaveThatWasStored_WritesItAgain()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        var edit = boat.Open();
        boat.BeforeAnswer = () => { boat.Delta(Id); throw new HttpRequestException("reset"); };
        await boat.Save(edit, "Rocks", false, MovedWest);
        boat.BeforeAnswer = null;

        await boat.Save(edit, "Reef", true, edit.OpenedOutline);

        await Assert.That(Coordinates(boat.Server[Id])).IsEqualTo($"[{WestRing}]");
        await Assert.That(boat.Server[Id]["name"]!.GetValue<string>()).IsEqualTo("Reef");
        await Assert.That(boat.Server[Id]["isHazard"]!.GetValue<bool>()).IsTrue();
    }

    // --- Only what the helm changed -----------------------------------

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ASave_LeavesWhatTheHelmDidNotChange_AsAnotherClientLeftIt(bool deltaArrived)
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", false, WestRing)));
        var edit = boat.Open();
        boat.Server[Id] = JsonNode.Parse(Region("Reef north", true, WestRing).Replace("Rocks", "Rocks, awash at low water"))!;
        if (deltaArrived) boat.Delta(Id);

        await boat.Save(edit, "Reef", false, MovedWest);

        var saved = boat.Server[Id];
        await Assert.That(saved["name"]!.GetValue<string>()).IsEqualTo("Reef north");
        await Assert.That(saved["isHazard"]!.GetValue<bool>()).IsTrue();
        await Assert.That(saved["description"]!.GetValue<string>()).IsEqualTo("Rocks, awash at low water");
        await Assert.That(Coordinates(saved)).Contains("[8.4,47.4]");
    }

    [Test]
    public async Task ARename_LeavesTheOutlineAnotherClientMoved()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", false, WestRing)));
        var edit = boat.Open();
        boat.Change(Id, Region("Reef", false, ThirdRing));

        var r = await boat.Save(edit, "Reef south", true, edit.OpenedOutline);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(boat.Server[Id]["name"]!.GetValue<string>()).IsEqualTo("Reef south");
        await Assert.That(boat.Server[Id]["isHazard"]!.GetValue<bool>()).IsTrue();
        await Assert.That(Coordinates(boat.Server[Id])).IsEqualTo($"[{ThirdRing}]");
    }

    [Test]
    public async Task AnUnchangedEdit_WritesNothing_NorDoesOneThatGoesOnFromASave()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        var edit = boat.Open();
        await Assert.That(edit.Changes("Reef", true, edit.OpenedOutline).IsEmpty).IsTrue();

        await boat.Save(edit, "Rocks", false, MovedWest);
        var next = edit.AfterSaving("Rocks", false, MovedWest);

        await Assert.That(next.Changes("Rocks", false, MovedWest).IsEmpty).IsTrue();
        await boat.Save(next, "Rocks", true, MovedAgain);
        await Assert.That(boat.HazardAlarmsAt(47.41, 8.37)).IsEqualTo(1);
    }

    [Test]
    [Arguments("Reef", "Reef south", "Reef south")]
    [Arguments("Reef", " ", "Region 1")]
    [Arguments("", "", "")]
    public async Task ABlankName_GetsTheDefault_UnlessTheRegionHadNone(string opened, string entered, string saved)
    {
        await using var boat = await Boat.LoadedAsync((Id, Region(opened, false, WestRing)));

        await Assert.That(boat.Open().NameToSave(entered, "Region 1")).IsEqualTo(saved);
        await Assert.That(new RegionEditSession("new-1", "").NameToSave(entered, "Region 1"))
            .IsEqualTo(string.IsNullOrWhiteSpace(entered) ? "Region 1" : entered);
    }

    // --- The hazard alarm, with the WebSocket down --------------------

    [Test]
    public async Task ANewHazard_Alarms_WithoutADeltaOrAReload()
    {
        await using var boat = await Boat.LoadedAsync();
        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(0);

        await boat.Store.CreatePolygonRegionAsync(new("new-1", "Reef", "", IsHazard: true), MovedWest);
        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(1);

        await boat.Store.DeleteRegionAsync("new-1");
        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(0);
    }

    [Test]
    public async Task ANewCircleHazard_Alarms_WithoutADeltaOrAReload()
    {
        await using var boat = await Boat.LoadedAsync();

        await boat.Store.CreateCircleRegionAsync(new("new-1", "Wreck", "", IsHazard: true), 47.45, 8.55, 300);

        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(1);
        await Assert.That(boat.HazardAlarmsAt(47.46, 8.55)).IsEqualTo(0);
    }

    [Test]
    public async Task ANewRegionWhoseAnswerWasLost_IsOneRegionAfterTheRetry()
    {
        await using var boat = await Boat.LoadedAsync();
        var region = new NewRegion(ResourceId.New(), "Wreck", "", IsHazard: true);
        boat.BeforeAnswer = () => throw new HttpRequestException("reset");
        var lost = await boat.Store.CreateCircleRegionAsync(region, 47.45, 8.55, 300);
        await Assert.That(lost.Outcome).IsEqualTo(WriteOutcome.Unknown);
        boat.BeforeAnswer = null;

        await boat.Store.CreateCircleRegionAsync(region, 47.45, 8.55, 500);

        await Assert.That(boat.Server.Keys).IsEquivalentTo([region.Id]);
        await Assert.That(boat.Store.GetRegion(region.Id)!.RadiusMeters).IsEqualTo(500);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TheRetryOfANewRegion_DoesNotWriteOverWhatAnotherClientMadeOfIt(bool givenUp)
    {
        await using var boat = await Boat.LoadedAsync();
        using var limit = new CancellationTokenSource();
        boat.BeforeAnswer = () =>
        {
            if (!givenUp) throw new HttpRequestException("reset");
            limit.Cancel();
            limit.Token.ThrowIfCancellationRequested();
        };
        var first = () => boat.Store.CreatePolygonRegionAsync(new(Id, "Reef", "", IsHazard: false), MovedWest, limit.Token);
        if (givenUp) await Assert.That(async () => { await first(); }).Throws<OperationCanceledException>();
        else await Assert.That((await first()).Outcome).IsEqualTo(WriteOutcome.Unknown);
        boat.BeforeAnswer = null;
        // Without its delta: the retry is the first to hear of it.
        boat.Server[Id] = JsonNode.Parse(Region("Reef", true, EastRing))!;

        var r = await boat.Store.CreatePolygonRegionAsync(new(Id, "Reef", "", IsHazard: false), MovedAgain);

        await Assert.That(r.Outcome).IsEqualTo(WriteOutcome.Changed);
        await Assert.That(Coordinates(boat.Server[Id])).IsEqualTo($"[{EastRing}]");
        await Assert.That(boat.HazardAlarmsAt(47.45, 9.55)).IsEqualTo(1);
    }

    [Test]
    public async Task ACircle_KeepsItsRadiusWhenRenamed_AndNotWhenItsOutlineMoved()
    {
        await using var boat = await Boat.LoadedAsync();
        await boat.Store.CreateCircleRegionAsync(new(Id, "Wreck", ""), 47.45, 8.55, 300);

        await boat.Save(boat.Open(), "Old wreck", true, boat.Open().OpenedOutline);
        await Assert.That(boat.Store.GetRegion(Id)!.RadiusMeters).IsEqualTo(300);
        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(1);

        await boat.Save(boat.Open(), "Old wreck", true, MovedWest);
        await Assert.That(boat.Store.GetRegion(Id)!.RadiusMeters).IsNull();
        await Assert.That(boat.HazardAlarmsAt(47.41, 8.45)).IsEqualTo(1);
    }

    [Test]
    public async Task AChangedHazard_AlarmsWhereItIsNow_AndTheChartIsTold()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", false, WestRing)));
        var changed = new List<string>();
        boat.Store.OnRegionChanged += changed.Add;

        await boat.Save(boat.Open(), "Reef", true, MovedWest);

        await Assert.That(boat.HazardAlarmsAt(47.41, 8.45)).IsEqualTo(1);
        await Assert.That(changed).IsEquivalentTo([Id]);
    }

    [Test]
    public async Task ARefusedWrite_ChangesNeitherTheChartNorTheAlarm()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        boat.Refuse = HttpStatusCode.Forbidden;

        await boat.Save(boat.Open(), "Reef", false, MovedWest);
        await boat.Store.DeleteRegionAsync(Id);
        await boat.Store.CreatePolygonRegionAsync(new("new-1", "Other", "", IsHazard: true), MovedWest);

        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(1);
        await Assert.That(boat.HazardAlarmsAt(47.41, 8.45)).IsEqualTo(0);
    }

    // --- Deltas and lists that cross a write --------------------------

    [Test]
    public async Task AChangeThatArrivesWhileASaveReadsTheRegion_Stands()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        boat.DuringTheNextRead(() => boat.Change(Id, Region("Reef north", true, EastRing, WestRing)));

        await Assert.That((await boat.Save(boat.Open(), "Reef", true, MovedWest)).Success).IsTrue();

        await Assert.That(boat.Server[Id]["name"]!.GetValue<string>()).IsEqualTo("Reef north");
        await Assert.That(boat.HazardAlarmsAt(47.45, 9.55)).IsEqualTo(1);
        await Assert.That(boat.HazardAlarmsAt(47.41, 8.45)).IsEqualTo(1);
    }

    [Test]
    public async Task AHazardMarkThatArrivesWhileASaveReadsTheRegion_Stands()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", false, WestRing)));
        boat.DuringTheNextRead(() =>
        {
            boat.Server[Id]["isHazard"] = true;
            boat.Store.HandleResourceDelta("regions", $"{Id}.isHazard", JsonElement.Parse("true"));
        });

        await Assert.That((await boat.Save(boat.Open(), "Reef", false, MovedWest)).Success).IsTrue();

        await Assert.That(boat.Server[Id]["isHazard"]!.GetValue<bool>()).IsTrue();
        await Assert.That(boat.HazardAlarmsAt(47.41, 8.45)).IsEqualTo(1);
    }

    [Test]
    public async Task ADeletionThatArrivesWhileASaveReadsTheRegion_Stands()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        boat.DuringTheNextRead(() => boat.Change(Id, null));

        var r = await boat.Save(boat.Open(), "Reef", true, MovedWest);

        await Assert.That(r.Outcome).IsEqualTo(WriteOutcome.Gone);
        await Assert.That(boat.Writes).IsEqualTo(0);
        await Assert.That(boat.Store.GetRegion(Id)).IsNull();
    }

    [Test]
    public async Task ASave_OfARegionThatKeepsChanging_IsRefused_WithTheLatestOnTheChart()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        int change = 0;
        boat.BeforeRead = () => boat.Change(Id, Region($"Reef {++change}", true, WestRing));

        var r = await boat.Save(boat.Open(), "Reef", true, MovedWest);

        await Assert.That(r.Error!).Contains("nothing was written");
        await Assert.That(boat.Writes).IsEqualTo(0);
        await Assert.That(boat.Store.GetRegion(Id)!.Name).IsEqualTo($"Reef {change}");
    }

    [Test]
    public async Task ASave_DoesNotWaitLongForTheReadAfterIt()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        int reads = 0;
        boat.BeforeAnswer = () =>
        {
            // From before the write, as far as the app can tell.
            boat.Store.HandleResourceDelta("regions", Id, JsonDocument.Parse(Region("Other", true, WestRing)).RootElement);
            boat.BeforeRead = () => { reads++; boat.Time.Advance(TimeSpan.FromSeconds(6)); };
        };

        var r = await boat.Save(boat.Open(), "Reef", true, MovedWest);

        await Assert.That((r.Success, reads)).IsEqualTo((true, 1));
        await Assert.That(boat.Store.GetRegion(Id)!.Name).IsEqualTo("Reef");
    }

    [Test]
    public async Task ASaveWhoseReadAfterItFails_HasTheListReadAgain()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        var before = JsonElement.Parse(Region("Reef", true, EastRing));
        boat.BeforeAnswer = () =>
        {
            boat.Store.HandleResourceDelta("regions", Id, before);
            boat.BeforeRead = () =>
            {
                // Another client's, of which no delta comes.
                boat.Server[Id] = JsonNode.Parse(Region("Reef", true, ThirdRing))!;
                throw new HttpRequestException("reset");
            };
        };

        await boat.Save(boat.Open(), "Reef", true, MovedWest);
        if (boat.Store.ReRead is { } reRead) await reRead;

        await Assert.That(boat.HazardAlarmsAt(47.45, 10.55)).IsEqualTo(1);
        await Assert.That(boat.HazardAlarmsAt(47.41, 8.45)).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnOlderDeltaThatArrivesDuringOurWrite_DoesNotUndoIt(bool serverCannotBeAskedAgain)
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        var before = JsonDocument.Parse(Region("Reef", true, EastRing)).RootElement;
        boat.BeforeAnswer = () =>
        {
            boat.Store.HandleResourceDelta("regions", Id, before);
            if (serverCannotBeAskedAgain) boat.BeforeRead = () => throw new HttpRequestException("reset");
        };

        await Assert.That((await boat.Save(boat.Open(), "Reef", true, MovedWest)).Success).IsTrue();

        await Assert.That(boat.HazardAlarmsAt(47.41, 8.45)).IsEqualTo(1);
        await Assert.That(boat.HazardAlarmsAt(47.45, 9.55)).IsEqualTo(0);
    }

    // The write of ours that is answered last: one that moves the outline, one
    // that leaves the region as it is, and one that creates it.
    public enum Ours { Moves, ChangesNothing, Creates }

    private static async Task<Boat> WriteThenAnotherClientAsync(Ours ours, string? theirs)
    {
        var boat = ours == Ours.Creates
            ? await Boat.LoadedAsync()
            : await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        boat.BeforeAnswer = () => { boat.Delta(Id); boat.Change(Id, theirs); };
        if (ours == Ours.Creates) await boat.Store.CreatePolygonRegionAsync(new(Id, "Reef", "", IsHazard: true), MovedWest);
        else await boat.Save(boat.Open(), "Reef", true, ours == Ours.Moves ? MovedWest : boat.Open().OpenedOutline);
        boat.BeforeAnswer = null;
        return boat;
    }

    [Test]
    [Arguments(Ours.Moves)]
    [Arguments(Ours.ChangesNothing)]
    [Arguments(Ours.Creates)]
    public async Task AnotherClientsChangeAfterOurs_IsNotUndoneByTheAnswerToOurs(Ours ours)
    {
        await using var boat = await WriteThenAnotherClientAsync(ours, Region("Reef", true, EastRing));

        await Assert.That(boat.HazardAlarmsAt(47.45, 9.55)).IsEqualTo(1);
        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(0);
    }

    [Test]
    [Arguments(Ours.Moves)]
    [Arguments(Ours.ChangesNothing)]
    [Arguments(Ours.Creates)]
    public async Task ADeletionAfterOurWrite_IsNotUndoneByTheAnswerToOurs(Ours ours)
    {
        await using var boat = await WriteThenAnotherClientAsync(ours, null);

        await Assert.That(boat.Store.GetRegion(Id)).IsNull();
    }

    [Test]
    public async Task ARegionBroughtBackAfterOurDeletion_Stays()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        boat.BeforeAnswer = () => { boat.Delta(Id); boat.Change(Id, Region("Reef", true, EastRing)); };

        await Assert.That((await boat.Store.DeleteRegionAsync(Id)).Success).IsTrue();

        await Assert.That(boat.HazardAlarmsAt(47.45, 9.55)).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DeletingARegionAnotherClientDeleted_TakesItOff(bool itsDeltaComesFirst)
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        if (itsDeltaComesFirst)
        {
            // Both deletions reached the server at once: ours fails there.
            boat.BeforeAnswer = () => { boat.Delta(Id); throw new HttpRequestException("reset"); };
        }
        else boat.Server.Clear();

        var r = await boat.Store.DeleteRegionAsync(Id);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(0);
    }

    [Test]
    public async Task AListReadBeforeASave_DoesNotTakeTheHazardAwayAgain()
    {
        await using var boat = await Boat.LoadedAsync((Id, Region("Reef", true, WestRing)));
        boat.BeforeList = async () =>
        {
            await boat.Store.CreatePolygonRegionAsync(new("new-1", "New", "", IsHazard: true), [[47.4, 9.5], [47.4, 9.6], [47.5, 9.6], [47.5, 9.5]]);
            await boat.Store.DeleteRegionAsync(Id);
        };

        await boat.Store.RefreshAllAsync();

        await Assert.That(boat.HazardAlarmsAt(47.45, 9.55)).IsEqualTo(1);
        await Assert.That(boat.HazardAlarmsAt(47.45, 8.55)).IsEqualTo(0);

        // The next one was read after it and is taken whole again.
        boat.BeforeList = null;
        boat.Server.Clear();
        await boat.Store.RefreshAllAsync();
        await Assert.That(boat.Store.Regions.Count).IsEqualTo(0);
    }
}

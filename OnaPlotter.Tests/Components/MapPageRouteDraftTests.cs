using System.Globalization;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Services;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>The drafts of routes that the Map page offers at its start: what it
/// asks, and what becomes of each answer.</summary>
public class MapPageRouteDraftTests
{
    private const string Bar = ".route-edit-bar";

    /// <summary>A draft of a new route, as a save that got no answer left
    /// it.</summary>
    private static JsonObject Draft(string id, string? name, DateTimeOffset? savedAt = null) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["coords"] = JsonNode.Parse("[[47.0,8.0],[47.1,8.1]]"),
        ["savedAt"] = savedAt is { } at ? at.ToString("o", CultureInfo.InvariantCulture) : "long ago",
    };

    /// <summary>The browser's storage with these drafts, oldest first, on a
    /// visit that had the first-visit cards already.</summary>
    private static TabStorage Storage(params JsonObject[] drafts) => new()
    {
        Values =
        {
            ["hints.welcome.v1.dismissed"] = "1",
            ["hints.mapLongPress.v1.dismissed"] = "1",
            [RouteDraftStore.StorageKey] = new JsonArray([.. drafts.Select(d => (JsonNode)d)]).ToJsonString(),
        },
    };

    private static MapPageFixture Page(TabStorage storage, string? answer)
    {
        var page = new MapPageFixture { Storage = storage };
        page.Confirmations.AutoChooseValue = answer;
        return page;
    }

    private static string Kept(TabStorage storage) => storage.Values.GetValueOrDefault(RouteDraftStore.StorageKey, "[]");

    [Test]
    [Arguments(0.5, "less than a minute ago")]
    [Arguments(1, "1 min ago")]
    [Arguments(5, "5 min ago")]
    [Arguments(60, "1 h ago")]
    [Arguments(3 * 60 + 20, "3 h ago")]
    [Arguments(24 * 60, "1 d ago")]
    [Arguments(50 * 60, "2 d ago")]
    [Arguments(null, "your last session")]
    public async Task The_Question_Says_How_Old_The_Draft_Is_And_No_Answer_Keeps_It(double? minutes, string age)
    {
        var storage = Storage();
        await using var page = Page(storage, answer: null);
        var savedAt = minutes is { } m ? page.Time.GetUtcNow() - TimeSpan.FromMinutes(m) : (DateTimeOffset?)null;
        storage.Values[RouteDraftStore.StorageKey] =
            new JsonArray(Draft("d1", "Older", savedAt), Draft("d2", "Night run", savedAt)).ToJsonString();

        await page.RenderAsync();

        await Assert.That(page.Confirmations.LastMessage)
            .IsEqualTo($"Restore unsaved route 'Night run' (2 waypoints, {age})? "
                + "The server did not confirm its last save, so it may have it already");
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(1);
        await Assert.That(Kept(storage)).Contains("Older").And.Contains("Night run");
        await Assert.That(page.Cut.FindAll(Bar)).IsEmpty();
    }

    [Test]
    public async Task A_Question_About_The_Draft_That_Cannot_Be_Asked_Is_Told_And_Keeps_It()
    {
        var storage = Storage(Draft("d1", "Night run"));
        await using var page = Page(storage, answer: null);
        page.Confirmations.WhileAsked = () => throw new JSException("simulated");

        await page.RenderAsync();

        await Assert.That(page.Told).Contains(m => m.StartsWith("Restore the route draft"));
        await Assert.That(Kept(storage)).Contains("Night run");
    }

    [Test]
    public async Task Discard_Drops_A_Draft_And_Goes_On_To_The_Older_One()
    {
        var storage = Storage(Draft("d1", "Older"), Draft("d2", "  "));
        await using var page = Page(storage, "Discard");

        await page.RenderAsync();

        await Assert.That(page.Confirmations.CallCount).IsEqualTo(2);
        await Assert.That(page.Confirmations.Destructive).IsEqualTo("Discard");
        // The way out first and the main action last, as in every dialog.
        await Assert.That(page.Confirmations.Options!).IsEquivalentTo(["Discard", "Restore"], CollectionOrdering.Matching);
        await Assert.That(page.Told).Contains("Route draft discarded");
        await Assert.That(Kept(storage)).IsEqualTo("[]");
    }

    [Test]
    [Arguments(null)]
    [Arguments("  ")]
    public async Task A_Draft_Without_A_Name_Is_Asked_About_As_Unnamed_And_Restored_Without_One(string? name)
    {
        await using var page = Page(Storage(Draft("d1", name)), "Restore");

        await page.RenderAsync();

        await Assert.That(page.Confirmations.LastMessage).StartsWith("Restore unsaved route '(unnamed)'");
        await Assert.That(page.Told).Contains("Restored route draft (2 waypoints)");
        await Assert.That(page.Cut.Find($"{Bar} .route-name-input").GetAttribute("value")).IsEqualTo(name ?? "");
    }

    [Test]
    public async Task A_Draft_Another_Tab_Dealt_With_Meanwhile_Is_Not_Restored()
    {
        var storage = Storage(Draft("d1", "Night run"));
        storage.GoneAfterReads = 1;
        await using var page = Page(storage, "Restore");

        await page.RenderAsync();

        await Assert.That(page.Told)
            .Contains("Route draft 'Night run' was opened, saved or discarded in another tab meanwhile");
        await Assert.That(page.Cut.FindAll(Bar)).IsEmpty();
    }

    [Test]
    public async Task A_Storage_That_Cannot_Be_Read_Offers_Nothing_And_Does_Not_Stop_The_Start()
    {
        var storage = Storage(Draft("d1", "Night run"));
        storage.IsUnreadable = true;
        await using var page = Page(storage, "Restore");

        await page.RenderAsync();

        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_Discarded_Draft_The_Storage_Keeps_Is_Told_As_Discarded_All_The_Same()
    {
        var storage = Storage(Draft("d1", "Older"), Draft("d2", "Night run"));
        storage.IsFull = true;
        await using var page = Page(storage, "Discard");

        await page.RenderAsync();

        await Assert.That(page.Confirmations.CallCount).IsEqualTo(2);
        await Assert.That(page.Told).Contains("Route draft discarded");
        await Assert.That(Kept(storage)).Contains("Night run");
    }

    [Test]
    [Arguments("LoadRouteForEdit")]
    [Arguments(null)]
    public async Task A_Draft_The_Chart_Cannot_Open_Is_Not_Told_As_Restored_And_Stays(string? failing)
    {
        var storage = Storage(Draft("d1", "Night run"));
        await using var page = Page(storage, "Restore");
        var engine = new TaskCompletionSource();
        page.EngineGate = engine.Task;

        await page.OpenAsync();
        if (failing is null) engine.SetException(new InvalidOperationException("no such module"));
        else
        {
            page.Fail(failing);
            engine.SetResult();
        }
        await page.Until(() => page.Told.Any(m => m.Contains("The chart did not start") || m.Contains("drawing failed")));

        await Assert.That(page.Told).DoesNotContain(m => m.StartsWith("Restored route draft"));
        await Assert.That(page.Cut.FindAll(Bar)).IsEmpty();
        await Assert.That(Kept(storage)).Contains("Night run");
    }

    /// <summary>An id that is empty names no route to ask the server
    /// for.</summary>
    [Test]
    public async Task A_Draft_Of_A_Copy_Of_No_Route_Is_Saved_As_A_New_Route()
    {
        var draft = Draft("d1", "Night run");
        draft["copyOf"] = "";
        await using var page = Page(Storage(draft), "Restore");
        List<string> created = [];
        page.Routes.CreateHook = (id, name) =>
        {
            created.Add(name);
            return OnaPlotter.Services.Api.ResourceWriteResult<OnaPlotter.Models.SignalkRoute>.Stored(new() { Id = id, Name = name });
        };
        await page.RenderAsync();

        await page.ClickAsync("Save", Bar);

        await Assert.That(created).IsEquivalentTo(["Night run"]);
        await Assert.That(page.Told).DoesNotContain(m => m.Contains("original route"));
    }

    /// <summary>Its points read the same both ways, so only the names of the
    /// draft tell that the helm had reversed it.</summary>
    [Test]
    public async Task A_Restored_Draft_Of_A_Reversed_Out_And_Back_Route_Is_Saved_With_Its_Names_Reversed()
    {
        var draft = Draft("d1", "Buoy run");
        draft["routeId"] = "r1";
        draft["openedName"] = "Buoy run";
        draft["coords"] = JsonNode.Parse("[[47.0,8.0],[47.1,8.1],[47.0,8.0]]");
        draft["openedCoords"] = draft["coords"]!.DeepClone();
        draft["pointMeta"] = JsonNode.Parse("""[{"name":"Home"},{"name":"Buoy"},{"name":"Out"}]""");
        draft["writesCoords"] = true;
        await using var page = new MapPageFixture(keepsResources: true) { Storage = Storage(draft) };
        page.Confirmations.AutoChooseValue = "Restore";
        var routes = page.Kept("routes");
        routes.Server["r1"] = JsonNode.Parse("""
            { "name": "Buoy run", "feature": { "type": "Feature",
                "geometry": { "type": "LineString", "coordinates": [[8.0,47.0],[8.1,47.1],[8.0,47.0]] },
                "properties": { "coordinatesMeta": [{"name":"Out"},{"name":"Buoy"},{"name":"Home"}] } } }
            """)!;
        await page.RenderAsync();

        await page.ClickAsync("Save", Bar);

        await Assert.That(routes.Sent.Single().Body["feature"]!["properties"]!["coordinatesMeta"]!.AsArray()
            .Select(m => m!["name"]!.GetValue<string>())).IsEquivalentTo(["Home", "Buoy", "Out"], CollectionOrdering.Matching);
    }

    /// <summary>The browser's storage, with what can go wrong with
    /// it.</summary>
    private sealed class TabStorage : InMemoryKv
    {
        private int _draftReads;

        public bool IsUnreadable { get; set; }
        public bool IsFull { get; set; }

        /// <summary>Another tab drops the drafts after they were read this
        /// often; 0 for never.</summary>
        public int GoneAfterReads { get; set; }

        public override Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            if (key != RouteDraftStore.StorageKey) return base.GetAsync(key, ct);
            if (IsUnreadable) throw new JSException("SecurityError");
            if (GoneAfterReads > 0 && ++_draftReads > GoneAfterReads) Values.Remove(key);
            return base.GetAsync(key, ct);
        }

        public override Task SetAsync(string key, string value, CancellationToken ct = default) =>
            IsFull && key == RouteDraftStore.StorageKey
                ? throw new JSException("QuotaExceededError")
                : base.SetAsync(key, value, ct);
    }
}

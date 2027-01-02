using OnaPlotter.Components.Map;
using TUnit.Assertions.Enums;
using OnaPlotter.Models;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// A route or a region edited on the Map page, on a server that keeps what it
/// is given, when something comes between: a hung or lost answer, another
/// client, another edit, the helm leaving. The helm's work must not be lost
/// without a word, nor land on another route, nor start a navigation nobody
/// waits for any more. What each save sends is in RouteEditTests and
/// RegionEditTests.
/// </summary>
public class MapPageEditTests
{
    private const string Bar = ".route-edit-bar";
    private const string Harbour = "Harbour run", Reef = "Reef";

    private static JsonNode Route(string name, string points) => JsonNode.Parse($$"""
        {"name":"{{name}}","feature":{"type":"Feature","properties":{},
         "geometry":{"type":"LineString","coordinates":{{points}} } } }
        """)!;

    private static JsonNode Region(string name, string polygons) => JsonNode.Parse($$"""
        {"name":"{{name}}","description":"Rocks","isHazard":true,"feature":{"type":"Feature","properties":{},
         "geometry":{"type":"MultiPolygon","coordinates":{{polygons}} } } }
        """)!;

    private const string Ring = "[[[8.0,47.0],[8.1,47.0],[8.1,47.1],[8.0,47.1],[8.0,47.0]]]";
    private const string Unreadable = "[[[8.0,null],[8.1,47.0],[8.1,47.1],[8.0,null]]]";

    /// <summary>The active routes that were set, by the id in their
    /// href.</summary>
    private readonly List<string> _courses = [];

    /// <summary>The page on a server with two routes and a region.</summary>
    /// <param name="storage">What the browser has from the page before.</param>
    private MapPageFixture NewPage(InMemoryKv? storage = null)
    {
        var page = storage is null
            ? new MapPageFixture(keepsResources: true)
            : new MapPageFixture(keepsResources: true) { Storage = storage };
        page.Kept("routes").Server["r1"] = Route(Harbour, "[[8.0,47.0],[8.1,47.1]]");
        page.Kept("routes").Server["r2"] = Route("North leg", "[[8.0,47.2],[8.1,47.3]]");
        page.Kept("regions").Server["g1"] = Region(Reef, $"[{Ring}]");
        page.Answer = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/course/activeRoute")
            ? SetCourse(request)
            : null;
        return page;

        async Task<HttpResponseMessage> SetCourse(HttpRequestMessage request)
        {
            string href = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["href"]!.GetValue<string>();
            _courses.Add(href[(href.LastIndexOf('/') + 1)..]);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private static Task EditAsync(MapPageFixture page, string name) => name == Reef
        ? page.ClickInLayersAsync("Regions", name, "Edit region")
        : page.ClickInLayersAsync("Routes", name, "Edit route");

    /// <summary>The route or region that <paramref name="name"/> is, on the
    /// server.</summary>
    private static FakeResourceServer ServerOf(MapPageFixture page, string name) => page.Kept(name == Reef ? "regions" : "routes");

    /// <summary>The coordinates of the route or region sent.</summary>
    private static string OutlineOf(JsonNode sent) => sent["feature"]!["geometry"]!["coordinates"]!.ToJsonString();

    private static string What(string name) => name == Reef ? "region" : "route";

    private static Task NameAsync(MapPageFixture page, string name) =>
        page.Cut.InvokeAsync(() => page.Cut.Find($"{Bar} .route-name-input").InputAsync(new() { Value = name }));

    /// <summary>The name in the open edit; null when none is open.</summary>
    private static string? OpenName(MapPageFixture page) =>
        page.Cut.FindAll($"{Bar} .route-name-input").SingleOrDefault()?.GetAttribute("value");

    private static int DraftsKept(MapPageFixture page) => page.Storage.Values.Keys.Count(k => k.Contains("route.draft"));

    /// <summary>Presses <paramref name="button"/> and waits until the server
    /// has the write, whose answer it holds back until
    /// <paramref name="answer"/> is done.</summary>
    /// <returns>The save, which ends after the answer.</returns>
    private static async Task<Task> HoldSaveAsync(MapPageFixture page, FakeResourceServer server, Task answer, string button = "Save")
    {
        server.Gate = answer;
        int before = server.Writes;
        var save = page.ClickAsync(button, Bar);
        await page.Until(() => server.Writes > before);
        return save;
    }

    [Test]
    public async Task A_Save_Does_Not_Go_Over_Waypoints_Another_Client_Changed_And_A_Copy_Keeps_Both()
    {
        await using var page = await NewPage().RenderAsync();
        var routes = page.Kept("routes");
        await EditAsync(page, Harbour);
        await page.ClickAsync("Reverse waypoint order", Bar);
        var theirs = routes.Server["r1"] = Route(Harbour, "[[8.0,47.0],[8.05,47.0],[8.1,47.1]]");

        await page.ClickAsync("Save", Bar);
        await Assert.That(page.Told).Contains(m => m.EndsWith("Save copy keeps yours"));
        await Assert.That(routes.Writes).IsEqualTo(0);
        await page.ClickAsync("Save copy", Bar);

        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(routes.Server["r1"]).IsSameReferenceAs(theirs);
        var (id, copy) = routes.Sent.Single();
        await Assert.That(id).IsNotEqualTo("r1");
        await Assert.That(copy["name"]!.GetValue<string>()).IsEqualTo("Harbour run (copy)");
        await Assert.That(copy["feature"]!["geometry"]!["coordinates"]!.ToJsonString()).IsEqualTo("[[8.1,47.1],[8.0,47.0]]");
        await Assert.That(DraftsKept(page)).IsEqualTo(0);
        await Assert.That(_courses).IsEmpty();
    }

    [Test]
    public async Task Undo_Takes_The_Last_Change_Of_A_Route_Back_By_The_Button_Or_The_Keys()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await Assert.That(page.Cut.Find($"{Bar} button[title='Nothing to undo']").HasAttribute("disabled")).IsTrue();
        await page.ClickAsync("Reverse waypoint order", Bar);
        await page.ClickAsync("Reverse waypoint order", Bar);

        await page.ClickAsync("Undo the last change", Bar);
        await Assert.That(First()).IsEqualTo(47.1);
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnKeyShortcut("mod+z"));
        await Assert.That(First()).IsEqualTo(47.0);

        // The route is as it was opened: nothing is lost by ending the edit.
        await page.ClickAsync("Cancel", Bar);
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);
        await Assert.That(OpenName(page)).IsNull();

        double First() => page.Layers.Edit.GetEditRouteState()!.Coords[0][0];
    }

    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task A_Helm_Who_Does_Not_Wait_For_A_Hung_Server_Has_The_Chart_Back(string name)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        var save = await HoldSaveAsync(page, ServerOf(page, name), new TaskCompletionSource().Task);
        page.Time.Advance(SaveGuard.SlowAfter);

        await page.ClickAsync("Stop waiting", Bar);

        await page.Until(() => page.Told.Any(m => m.Contains("It may have been saved")));
        await Assert.That(OpenName(page)).IsEqualTo("Changed");
        await page.ClickAsync("Cancel", Bar);
        await Assert.That(page.Confirmations.LastMessage).StartsWith($"Discard {What(name)} in progress");
        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(DraftsKept(page)).IsEqualTo(0);
        await save;
    }

    [Test]
    public async Task A_Saved_Route_Is_Closed_And_The_Page_Left_Without_A_Question_While_Its_Start_Has_No_Answer()
    {
        await using var page = NewPage();
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        bool isAsked = false;
        page.Answer = request =>
        {
            if (request.Method != HttpMethod.Put || !request.RequestUri!.AbsolutePath.EndsWith("/course/activeRoute")) return null;
            isAsked = true;
            return answer.Task;
        };
        await page.RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        var stored = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), stored.Task, "Save & navigate");
        await page.Cut.InvokeAsync(stored.SetResult);
        await page.Until(() => isAsked);
        await Assert.That(OpenName(page)).IsNull();

        await page.Cut.InvokeAsync(() => page.GoTo("resources"));

        await Assert.That(page.Confirmations.LastMessage).IsNull();
        await page.Cut.InvokeAsync(() => answer.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("{}") }));
        await save;
    }

    /// <summary>Saves the open route with an answer that does not come, and
    /// gives the save up while the app reads the route again.</summary>
    /// <returns>The save, and the end of that reading, which shows that the
    /// server has the route.</returns>
    private static async Task<(Task Save, TaskCompletionSource Read)> GiveUpASaveBeingReadAsync(
        MapPageFixture page, string button = "Save copy")
    {
        var routes = page.Kept("routes");
        TaskCompletionSource answer = new(), read = new();
        var save = await HoldSaveAsync(page, routes, answer.Task, button);
        string id = routes.Sent.Single().Id;
        // Before the reading, which has a limit of its own.
        page.Time.Advance(SaveGuard.SlowAfter);
        // Something else came for the route before its answer: the app reads it
        // again, and the helm does not wait for that.
        bool isReading = false;
        var others = page.Answer!;
        page.Answer = request =>
        {
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith(id)) return others(request);
            isReading = true;
            return ReadLater(request);
        };
        await page.Cut.InvokeAsync(() => page.Resources.HandleResourceDelta("routes", id,
            JsonSerializer.SerializeToElement(Route("North leg", "[[8.0,47.2],[8.1,47.3]]"))));
        answer.SetResult();
        await page.Until(() => isReading);
        await page.ClickAsync("Stop waiting", Bar);
        await page.Until(() => page.Told.Any(m => m.Contains("It may have been saved")));
        return (save, read);

        async Task<HttpResponseMessage> ReadLater(HttpRequestMessage request)
        {
            await read.Task;
            return await routes.AnswerAsync(request, default);
        }
    }

    [Test]
    public async Task A_Copy_Given_Up_While_It_Was_Read_Again_And_Stored_After_All_Is_Not_Told_Of_As_Lost()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Night run");
        var (copy, read) = await GiveUpASaveBeingReadAsync(page);

        var answerRoute = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), answerRoute.Task);
        read.SetResult();
        await page.Until(() => page.Told.Any(m => m.Contains("went through after all")));
        answerRoute.SetResult();
        await Task.WhenAll(copy, save);

        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(page.Told).Contains(m => m.StartsWith("Saved route 'Night run'"));
        await Assert.That(page.Told).DoesNotContain(m => m.Contains("may not have been saved"));
        await Assert.That(DraftsKept(page)).IsEqualTo(0);
    }

    [Test]
    public async Task A_Copy_Stored_After_Its_Edit_Was_Cancelled_Brings_No_Draft_Back()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Night run");
        var (copy, read) = await GiveUpASaveBeingReadAsync(page);
        await page.ClickAsync("Cancel", Bar);

        read.SetResult();
        await page.Until(() => page.Told.Any(m => m.Contains("went through after all")));
        await copy;

        await Assert.That(DraftsKept(page)).IsEqualTo(0);
    }

    [Test]
    public async Task Save_And_Go_Stored_After_It_Was_Given_Up_And_Its_Edit_Cancelled_Says_That_It_Started_Nothing()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        var (save, read) = await GiveUpASaveBeingReadAsync(page, "Save & navigate");
        await page.ClickAsync("Cancel", Bar);

        read.SetResult();
        await save;

        await Assert.That(page.Told.Last()).IsEqualTo("Route saved, but navigation was not started: tap Navigate on it in Layers");
        await Assert.That(_courses).IsEmpty();
    }

    // Each save is given up, and only the first one is answered: the server is
    // not known to have what the second one wrote.
    [Test]
    [Arguments(1, 0)]
    [Arguments(2, 1)]
    public async Task A_Save_Answered_After_It_Was_Given_Up_Needs_Its_Draft_Only_While_A_Later_One_Has_No_Answer(
        int saves, int draftsKept)
    {
        await using var page = new MapPageFixture();
        page.Routes.Routes.Add(new SignalkRoute
        {
            Id = "r1",
            Name = Harbour,
            Feature = Route(Harbour, "[[8.0,47.0],[8.1,47.1]]")["feature"].Deserialize<GeoJsonFeature>(JsonSerializerOptions.Web),
        });
        List<TaskCompletionSource> answers = [];
        page.Routes.UpdateHook = _ =>
        {
            answers.Add(new());
            return answers[^1].Task;
        };
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRouteById("r1"));
        List<Task> saving = [];
        for (int i = 0; i < saves; i++)
        {
            await NameAsync(page, $"Changed {i}");
            saving.Add(page.ClickAsync("Save", Bar));
            await page.Until(() => answers.Count > i);
            page.Time.Advance(SaveGuard.SlowAfter);
            await page.ClickAsync("Stop waiting", Bar);
        }

        await page.Cut.InvokeAsync(answers[0].SetResult);

        await page.Until(() => page.Told.Any(m => m.Contains("went through after all")));
        await saving[0];
        await Assert.That(DraftsKept(page)).IsEqualTo(draftsKept);
    }

    [Test]
    public async Task A_Route_That_Is_Gone_Is_Not_Given_Up_Without_A_Question_Unchanged_As_It_Is()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        page.Kept("routes").Server.Remove("r1");
        await page.ClickAsync("Save & navigate", Bar);
        await Assert.That(page.Told).Contains(m => m.EndsWith("not on the server any more. Save again to store this drawing as a new route"));

        await page.ClickAsync("Cancel", Bar);

        await Assert.That(page.Confirmations.LastMessage).StartsWith("Discard route in progress");
        await Assert.That(page.Kept("routes").Writes).IsEqualTo(0);
        await Assert.That(_courses).IsEmpty();
    }

    [Test]
    [Arguments(Harbour, Reef)]
    [Arguments(Reef, Harbour)]
    public async Task What_The_Helm_Changes_During_A_Save_Is_Kept_For_The_Next_One(string name, string other)
    {
        await using var page = await NewPage().RenderAsync();
        var server = ServerOf(page, name);
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, server, answer.Task);
        await NameAsync(page, "Changed twice");
        // Not the time for another edit, or for none.
        // Esc: the panel has no Cancel while it saves.
        Func<Task> escape = () => page.Cut.InvokeAsync(((IMapShortcutHandler)page.Cut.Instance).DismissAsync);
        foreach (Func<Task> end in (Func<Task>[])[() => EditAsync(page, other), escape])
        {
            await end();
            await Assert.That(page.Told).Contains($"The {What(name)} is still being saved");
            await Assert.That(OpenName(page)).IsEqualTo("Changed twice");
            foreach (var toast in page.Toasts.Active.ToList()) page.Toasts.Dismiss(toast.Id);
        }
        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains($"What you changed while the {What(name)} was being saved is not saved yet");
        await Assert.That(OpenName(page)).IsEqualTo("Changed twice");
        await page.ClickAsync("Save", Bar);

        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(server.Sent.Select(s => s.Body["name"]!.GetValue<string>())).IsEquivalentTo(["Changed", "Changed twice"]);
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(Harbour, Reef)]
    [Arguments(Reef, Harbour)]
    public async Task Another_Edit_Opens_At_Once_And_After_Asking_When_The_Open_One_Was_Changed(string name, string other)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await EditAsync(page, other);
        await Assert.That(OpenName(page)).IsEqualTo(other);
        await EditAsync(page, name);
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);

        await NameAsync(page, "Changed");
        page.Confirmations.AutoConfirm = false;
        await EditAsync(page, other);
        await Assert.That(page.Confirmations.LastMessage).StartsWith($"Discard {What(name)} in progress");
        await Assert.That((page.Confirmations.ConfirmLabel, page.Confirmations.CancelLabel)).IsEqualTo(("Discard", "Keep editing"));
        await Assert.That(OpenName(page)).IsEqualTo("Changed");

        page.Confirmations.AutoConfirm = true;
        await EditAsync(page, other);
        await Assert.That(OpenName(page)).IsEqualTo(other);
        await Assert.That(ServerOf(page, name).Writes).IsEqualTo(0);
    }

    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task The_Chart_Is_Left_Without_A_Question_While_The_Edit_Has_Nothing_To_Lose(string name)
    {
        await using var page = await NewPage().RenderAsync();
        page.Confirmations.AutoConfirm = false;
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        page.GoTo("resources");
        await page.Until(() => page.Confirmations.LastMessage is not null);
        await Assert.That(page.Confirmations.LastMessage).IsEqualTo("You have an unsaved edit. Leave and discard it?");
        await Assert.That(page.Confirmations.ConfirmLabel).IsEqualTo("Leave");
        await Assert.That(page.Address).EndsWith("/map");

        await NameAsync(page, name);
        page.GoTo("resources");

        await page.Until(() => page.Address.EndsWith("/resources"));
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(Harbour, false)]
    [Arguments(Harbour, true)]
    [Arguments(Reef, false)]
    [Arguments(Reef, true)]
    public async Task A_Point_Drawn_Just_Before_The_End_Of_An_Edit_Is_Asked_About(string name, bool isLeaving)
    {
        await using var page = await NewPage().RenderAsync();
        page.Confirmations.AutoConfirm = false;
        await EditAsync(page, name);

        await page.TapChartAsync(200, 200);
        if (isLeaving) page.GoTo("resources");
        else await page.ClickAsync("Cancel", Bar);

        await page.Until(() => page.Confirmations.CallCount == 1);
        await Assert.That(page.Address).EndsWith("/map");
        await Assert.That(OpenName(page)).IsEqualTo(name);
    }

    [Test]
    public async Task A_Vertex_Drawn_Just_Before_The_Answer_To_The_Save_Keeps_The_Region_Open()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Reef);
        await NameAsync(page, "Changed");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("regions"), answer.Task);

        await page.TapChartAsync(200, 200);
        answer.SetResult();
        await save;

        await Assert.That(OpenName(page)).IsEqualTo("Changed");
        await Assert.That(page.Told).Contains("What you changed while the region was being saved is not saved yet");
    }

    [Test]
    public async Task The_Panel_Shows_Its_Own_Change_Also_While_The_Chart_Draws_No_Frame()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Reef);
        page.Bridge.LoseContext();

        await page.ClickAsync("Remove vertex 1");

        await Assert.That(page.Cut.Find(".route-edit-stats").TextContent).StartsWith("3 vertices");
    }

    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task No_Edit_Opens_On_A_Chart_That_Did_Not_Start_And_The_Helm_Is_Told_Why(string name)
    {
        await using var page = NewPage();
        page.EngineGate = Task.FromException(new InvalidOperationException("no such module"));
        await page.OpenAsync();
        await page.Until(() => page.Cut.FindAll("[data-ona-chart-unavailable]").Count == 1);

        await EditAsync(page, name);

        await Assert.That(page.Told).Contains(m => m.StartsWith("The chart did not start"));
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task A_Save_Without_A_Drawing_Says_That_Nothing_Was_Saved(string name)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        page.LoseDrawing();

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains("The drawing could not be read, so nothing was saved");
        await Assert.That(OpenName(page)).IsEqualTo("Changed");
        await Assert.That(ServerOf(page, name).Writes).IsEqualTo(0);
    }

    [Test]
    [Arguments(Harbour, "The route is not on the server yet. Leave?", "Saved route 'Changed'")]
    [Arguments(Reef, "The region is still being saved. Leave?", "Updated region 'Changed'")]
    public async Task A_Save_Goes_On_When_The_Helm_Leaves_The_Chart(string name, string question, string saved)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, ServerOf(page, name), answer.Task);
        page.GoTo("resources");
        await page.Until(() => page.Address.EndsWith("/resources"));
        await Assert.That(page.Confirmations.LastMessage).StartsWith(question);
        await page.LeaveAsync();

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains(m => m.StartsWith(saved));
        await Assert.That(name == Reef ? page.Resources.GetRegion("g1")!.Name : page.Resources.GetRoute("r1")!.Name)
            .IsEqualTo("Changed");
        await Assert.That(DraftsKept(page)).IsEqualTo(0);
    }

    [Test]
    public async Task Save_And_Go_Navigates_The_Stored_Route()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);

        await page.ClickAsync("Save & navigate", Bar);

        await Assert.That(_courses).IsEquivalentTo(["r1"]);
        await Assert.That(page.Told).Contains("Navigating route 'Harbour run'");
        await Assert.That(OpenName(page)).IsNull();
    }

    /// <summary>As after any other start of a route.</summary>
    [Test]
    public async Task Save_And_Go_Draws_The_Route_At_Once_And_Reminds_Of_The_Anchor()
    {
        await using var page = await NewPage().RenderAsync();
        await page.ReceiveAsync("vessels.self", ("navigation.anchor.position", """{"latitude":47.0,"longitude":8.0}"""));
        await EditAsync(page, Harbour);
        // The stream has told of the course by the time of the answer, and the
        // page's next tick is to come.
        var answer = page.Answer!;
        page.Answer = request =>
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/course/activeRoute"))
            {
                page.Signalk.Data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/r1");
                page.Signalk.Data.Apply(SkPaths.Navigation.Course.ActiveRoutePointIndex, 0);
                page.Signalk.Data.ApplyCourseNextPointPosition(47.0, 8.0);
            }
            return answer(request);
        };

        await page.ClickAsync("Save & navigate", Bar);

        await Assert.That(page.Told).Contains("Navigating route 'Harbour run'");
        await Assert.That(page.Told).Contains(m => m.StartsWith("Anchor still active"));
        await Assert.That(page.Calls.ContainsKey("SetActiveRoute")).IsTrue();
    }

    /// <summary>The helm was told to look on the chart by then.</summary>
    [Test]
    public async Task Save_And_Go_Says_Nothing_More_Of_A_Start_Answered_After_It_Was_Given_Up()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        // The answer to the start is lost, and the server found on the route only
        // then.
        page.Answer = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/course/activeRoute"))
            {
                _courses.Add("r1");
                throw new HttpRequestException("no link");
            }
            if (!path.EndsWith("/navigation/course") || _courses.Count == 0) return null;
            page.Time.Advance(SaveGuard.Limit);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"activeRoute":{"href":"/resources/routes/r1","pointIndex":0,"reverse":false}}"""),
            });
        };

        await page.ClickAsync("Save & navigate", Bar);

        await page.Until(() => page.Told.Any(m => m.StartsWith("The route is saved, but what follows the save got no answer")));
        await Assert.That(_courses).IsEquivalentTo(["r1"]);
        await Assert.That(page.Told).DoesNotContain(m => m.StartsWith("Navigating route") || m.Contains("start navigation"));
    }

    [Test]
    public async Task Save_And_Go_Says_When_The_Route_Was_Saved_But_Not_Started()
    {
        await using var page = NewPage();
        page.Answer = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/course/activeRoute")
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"message":"no fix"}""") })
            : null;
        await page.RenderAsync();
        await EditAsync(page, Harbour);

        await page.ClickAsync("Save & navigate", Bar);

        await Assert.That(page.Told).Contains("Route saved but couldn't start navigation: no fix");
        await Assert.That(page.Told).DoesNotContain(m => m.StartsWith("Navigating route"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Save_And_Go_Starts_No_Navigation_Once_The_Helm_Is_Elsewhere(bool isChartLeft)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Night run");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), answer.Task, "Save & navigate");
        if (isChartLeft) await page.LeaveAsync();
        else await page.ReceiveAsync("vessels.self", ("navigation.course.activeRoute", """{"href":"/resources/routes/r2"}"""));

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains("Route saved, but navigation was not started: tap Navigate on it in Layers");
        await Assert.That(_courses).IsEmpty();
        await Assert.That(DraftsKept(page)).IsEqualTo(0);
    }

    [Test]
    public async Task A_Route_With_A_Point_Past_A_Pole_Opens_Without_That_Point()
    {
        await using var page = NewPage();
        page.Kept("routes").Server["r1"] = Route(Harbour, "[[8.0,47.0],[8.05,120],[8.1,47.1]]");
        await page.RenderAsync();

        await EditAsync(page, Harbour);

        await Assert.That(page.Told).Contains(m => m.Contains("has 1 invalid waypoint(s)"));
        await Assert.That(page.Cut.Find(".route-edit-stats").TextContent).StartsWith("2 WP");
    }

    [Test]
    public async Task A_Route_Without_A_Point_On_The_Chart_Is_Told_Of_Once_When_It_Is_Gone_To_And_Opens_No_Edit()
    {
        await using var page = NewPage();
        page.Kept("routes").Server["r1"] = Route(Harbour, "[[8.0,120],[8.1,null]]");
        await page.OpenAsync("focus=route:r1");
        await page.ReadyAsync();
        await page.Until(() => page.Told.Any(m => m.Contains("its points cannot be read")));

        await EditAsync(page, Harbour);

        await Assert.That(page.Told).Contains(m => m.Contains("no readable geometry"));
        await Assert.That(page.Told).DoesNotContain(m => m.Contains("no mappable geometry"));
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    public async Task A_Region_That_Was_Not_Read_Whole_Is_Refused_Before_The_Drawing()
    {
        await using var page = NewPage();
        page.Kept("regions").Server["g1"] = Region(Reef, $"[{Ring},{Unreadable}]");
        page.Kept("regions").Server["g2"] = Region("Unreadable", $"[{Unreadable}]");
        await page.RenderAsync();

        await EditAsync(page, Reef);
        await Assert.That(page.Told).Contains(m => m.Contains("cannot be edited here"));
        await Assert.That(OpenName(page)).IsNull();

        await page.ClickInLayersAsync("Regions", "Unreadable", "Zoom the chart to this region");
        await Assert.That(page.Told).Contains(m => m.Contains("has no outline to show on the chart"));
    }

    [Test]
    public async Task A_Region_Whose_Outline_Another_Client_Removed_Is_Not_Written()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Reef);
        await page.ClickAsync("Remove vertex 1");
        page.Kept("regions").Server["g1"] = Region("Reef, gone", "[[[[9.0,47.0],[9.1,47.0],[9.1,47.1],[9.0,47.0]]]]");

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains(m => m.Contains("changed or removed on another plotter"));
        await Assert.That(OpenName(page)).IsEqualTo(Reef);
        await Assert.That(page.Kept("regions").Writes).IsEqualTo(0);
    }

    public enum Original { IsThere, GivesNoAnswer, IsGone, HasNoLine }

    [Test]
    [Arguments(Original.IsThere)]
    [Arguments(Original.GivesNoAnswer)]
    [Arguments(Original.IsGone)]
    [Arguments(Original.HasNoLine)]
    public async Task A_Copy_The_Server_Refused_Is_Offered_Again_And_Has_What_Its_Original_Has_Or_Says_What_Is_Missing(Original original)
    {
        const string points = "[[8.1,47,3.5],[8.2,47.1,2]]";
        await using var before = NewPage();
        before.Kept("routes").Server["r1"] = Route(Harbour, points);
        await before.RenderAsync();
        await EditAsync(before, Harbour);
        before.Kept("routes").Refuse = HttpStatusCode.InternalServerError;
        await before.ClickAsync("Save copy", Bar);
        await Assert.That(before.Told).Contains(m => m.StartsWith("Failed to save route"));
        await before.LeaveAsync();

        await using var page = NewPage(before.Storage);
        var routes = page.Kept("routes");
        // Without an answer the list has it not either: the original is asked for alone.
        if (original is Original.IsGone or Original.GivesNoAnswer) routes.Server.Remove("r1");
        else routes.Server["r1"] = original is Original.HasNoLine ? JsonNode.Parse("""{"name":"Harbour run"}""")! : Route(Harbour, points);
        if (original is Original.GivesNoAnswer)
            page.Answer = request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/r1")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))
                : null;
        page.Confirmations.AutoChooseValue = "Restore";
        await page.RenderAsync();
        await Assert.That(page.Confirmations.LastMessage).StartsWith("Restore unsaved route 'Harbour run (copy)'");
        await page.ClickAsync("Save", Bar);
        if (original is Original.GivesNoAnswer)
        {
            await Assert.That(page.Told).Contains(m => m.Contains("the original route could not be read"));
            await Assert.That((routes.Writes, OpenName(page))).IsEqualTo((0, "Harbour run (copy)"));
            page.Answer = null;
            routes.Server["r1"] = Route(Harbour, points);
            await page.ClickAsync("Save", Bar);
        }

        await Assert.That(OpenName(page)).IsNull();
        var (id, copy) = routes.Sent.Single();
        await Assert.That(id).IsEqualTo(before.Kept("routes").Sent.Single().Id);
        bool isLost = original is Original.IsGone or Original.HasNoLine;
        await Assert.That(copy["feature"]!["geometry"]!["coordinates"]!.ToJsonString()).IsEqualTo(isLost ? "[[8.1,47],[8.2,47.1]]" : points);
        await Assert.That(page.Told.Any(m => m.Contains("its altitudes and other data are not in the saved one"))).IsEqualTo(isLost);
        await Assert.That(DraftsKept(page)).IsEqualTo(0);
    }

    [Test]
    [Arguments(Harbour, "GetEditRouteState", "2 WP", "3 WP", "5 WP")]
    [Arguments(Reef, "GetPolygonEditCoords", "4 vertices", "5 vertices", "7 vertices")]
    public async Task The_Panel_Follows_The_Drawing_At_Once_And_Then_In_Steps_That_End_With_The_Last_Change(
        string name, string read, string opened, string first, string last)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await FrameAsync();
        page.PassDataTick();
        await Assert.That(Stats()).StartsWith(opened);

        await TapAsync(200);
        await Assert.That(Stats()).StartsWith(first);

        int before = page.Calls[read];
        await TapAsync(400);
        await TapAsync(600);
        await Assert.That(Stats()).StartsWith(first);
        page.PassDataTick();
        await page.Until(() => Stats().StartsWith(last));
        await Assert.That(page.Calls[read] - before).IsEqualTo(1);

        string Stats() => page.Cut.Find(".route-edit-stats").TextContent;

        async Task TapAsync(double x)
        {
            await page.TapChartAsync(x, 200);
            await FrameAsync();
        }

        // A frame, and what the page takes up after it.
        Task FrameAsync() => page.Cut.InvokeAsync(async () =>
        {
            page.Bridge.Frame();
            await Task.Yield();
        });
    }

    [Test]
    public async Task An_Edit_Cancelled_Leaves_Nothing_For_The_Next_One()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        await page.ClickAsync("Reverse waypoint order", Bar);
        await page.ClickAsync("Cancel", Bar);

        await EditAsync(page, Harbour);
        await Assert.That(OpenName(page)).IsEqualTo(Harbour);
        await NameAsync(page, "Night run");
        await page.ClickAsync("Save", Bar);

        await Assert.That(OutlineOf(page.Kept("routes").Sent.Single().Body)).IsEqualTo("[[8.0,47.0],[8.1,47.1]]");
    }

    [Test]
    public async Task A_New_Region_After_A_Cancelled_Edit_Has_An_Id_And_An_Outline_Of_Its_Own()
    {
        await using var page = await NewPage().RenderAsync();
        var regions = page.Kept("regions");
        await EditAsync(page, Reef);
        await NameAsync(page, "Changed");
        await page.ClickAsync("Remove vertex 1");
        await page.ClickAsync("Cancel", Bar);

        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add region");
        await page.Cut.ChooseAsync("Polygon");
        await page.ClickAsync("Start drawing");
        await Assert.That(OpenName(page)).IsEqualTo("");
        foreach (var (x, y) in new[] { (200, 200), (400, 200), (400, 400) })
            await page.TapChartAsync(x, y);
        await NameAsync(page, "Shoal");
        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains("Saved region 'Shoal' (3 vertices)");
        var (id, region) = regions.Sent.Single();
        await Assert.That(id).IsNotEqualTo("g1");
        // The three taps, closed: one to the right of the first, one below that.
        var ring = region["feature"]!["geometry"]!["coordinates"]![0].Deserialize<double[][]>()!;
        await Assert.That(ring.Length).IsEqualTo(4);
        await Assert.That((ring[1][1], ring[2][0])).IsEqualTo((ring[0][1], ring[1][0]));
        await Assert.That(ring[3]).IsEquivalentTo(ring[0]);
    }

    [Test]
    public async Task A_Region_Save_Whose_Answer_Is_Lost_Stays_Open_And_The_Next_One_Finds_What_It_Stored()
    {
        await using var page = await NewPage().RenderAsync();
        var regions = page.Kept("regions");
        await EditAsync(page, Reef);
        await page.ClickAsync("Remove vertex 1");
        regions.BeforeAnswer = () => throw new HttpRequestException("connection lost");
        await page.ClickAsync("Save", Bar);
        await Assert.That(page.Told).Contains(m => m.Contains("may have been saved"));
        await Assert.That(OpenName(page)).IsEqualTo(Reef);

        regions.BeforeAnswer = null;
        await page.ClickAsync("Save", Bar);

        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(OutlineOf(regions.Sent[0].Body)).IsEqualTo("[[[[8.1,47.0],[8.1,47.1],[8.0,47.1],[8.1,47.0]]]]");
        await Assert.That(regions.Sent[1].Body.ToJsonString()).IsEqualTo(regions.Sent[0].Body.ToJsonString());
    }

    [Test]
    public async Task A_Shown_Route_That_Cannot_Be_Read_Any_More_Leaves_The_Chart_And_Is_Told_Of()
    {
        await using var page = NewPage();
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        await page.RenderAsync();
        const string unread = "Route 'Harbour run' is not on the chart: its points cannot be read.";
        await Assert.That(page.Told).DoesNotContain(unread);

        await page.Cut.InvokeAsync(() => page.Resources.HandleResourceDelta("routes", "r1",
            JsonSerializer.SerializeToElement(Route(Harbour, "[[8.0,47.0],[8.05,null],[8.1,47.1]]"))));
        await page.Until(() => page.Told.Contains(unread));
        await page.Until(() => page.CallsFor("r1") is [.., "RemoveRoute"]);
    }

    // --- A chart that fails ---

    [Test]
    public async Task A_Drawing_That_Does_Not_Close_Leaves_Neither_The_Active_Route_Hidden_Nor_Its_Draft()
    {
        await using var page = await NewPage().RenderAsync();
        await page.ReceiveAsync("vessels.self", ("navigation.course.activeRoute",
            """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":2,"reverse":false}"""));
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        await Assert.That(page.LastCall("SetActiveOverlayHidden")!).IsEquivalentTo(new object?[] { true });
        page.Fail("StopRouteEdit");

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains("Close the route drawing failed");
        await Assert.That(page.LastCall("SetActiveOverlayHidden")!).IsEquivalentTo(new object?[] { false });
        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(DraftsKept(page)).IsEqualTo(0);
    }

    [Test]
    [Arguments(Harbour, "LoadRouteForEdit", "StopRouteEdit")]
    [Arguments(Harbour, "GetEditRouteState", "StopRouteEdit")]
    [Arguments(Reef, "LoadPolygonForEdit", "StopPolygonEdit")]
    public async Task A_Drawing_That_Neither_Opens_Nor_Closes_Leaves_No_Edit_Open(string name, string open, string close)
    {
        await using var page = await NewPage().RenderAsync();
        page.Fail(open);
        page.Fail(close);

        await EditAsync(page, name);

        await Assert.That(page.Told).Contains($"Open the {What(name)} drawing failed");
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    [Arguments(Harbour, "Reverse waypoint order", "ReverseEditRoute", "GetEditRouteState")]
    [Arguments(Reef, "Undo", "UndoLastPolygonVertex", "GetPolygonEditCoords")]
    public async Task A_Drawing_That_Fails_Under_An_Edit_Is_Told_And_The_Helm_Can_End_It(
        string name, string button, string change, string read)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        page.Fail(change);
        page.Fail(read);

        await page.ClickAsync(button, Bar);
        await Assert.That(page.Told).Contains($"Change the {What(name)} drawing failed");
        await page.ClickAsync("Cancel", Bar);

        await Assert.That(page.Confirmations.LastMessage).StartsWith($"Discard {What(name)} in progress");
        await Assert.That(page.Told).Contains("Read the drawing failed");
        await Assert.That(OpenName(page)).IsNull();
    }

    // The chart tells of the change in the middle of a drag: nobody waits for
    // what the page does then, and in the browser an exception there would end
    // the app.
    [Test]
    public async Task A_Change_On_The_Chart_That_Cannot_Be_Read_Is_No_End_Of_The_Edit()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        page.Fail("GetEditRouteState");
        int read = page.Calls["GetEditRouteState"];

        await ReverseOnTheChartAsync();
        await page.Until(() => page.Calls["GetEditRouteState"] > read);
        await Assert.That(OpenName(page)).IsEqualTo(Harbour);
        page.Mend("GetEditRouteState");
        await page.Cut.InvokeAsync(() => page.Layers.Edit.RemoveRouteEditWaypoint(1));
        await ReverseOnTheChartAsync();
        await page.Until(() => page.Cut.Find(Bar).TextContent.Contains("1 WP"));

        async Task ReverseOnTheChartAsync()
        {
            await page.Cut.InvokeAsync(() =>
            {
                page.Layers.Edit.ReverseEditRoute();
                page.Bridge.Frame();
            });
            page.PassDataTick();
        }
    }

    [Test]
    public async Task A_New_Route_Is_Named_For_The_Day_With_A_Number_When_A_Route_Has_That_Name()
    {
        await using var page = NewPage();
        string today = $"Route {page.Time.GetLocalNow():yyyyMMdd}";
        page.Kept("routes").Server["r2"] = Route(today, "[[8.0,47.2],[8.1,47.3]]");
        page.Kept("routes").Server["r3"] = JsonNode.Parse("""{"feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[[8,47],[8,48]]}}}""")!;
        await page.RenderAsync();

        await NewRouteAsync(page);

        await Assert.That(OpenName(page)).IsEqualTo($"{today} (2)");
    }

    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task Save_With_Nothing_Changed_Ends_The_Edit_Without_A_Write(string name)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains($"Nothing was changed on the {What(name)}");
        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(ServerOf(page, name).Writes).IsEqualTo(0);
    }

    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task A_Question_About_An_Edit_Is_Answered_To_Nobody_Once_The_Page_Is_Left(string name)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        page.Confirmations.Holds = true;
        var cancel = page.ClickAsync("Cancel", Bar);
        await page.Until(() => page.Confirmations.IsPending);

        await page.LeaveAsync();
        page.Confirmations.Resolve(true);
        await cancel;

        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    [Arguments(Harbour, Reef)]
    [Arguments(Reef, Harbour)]
    [Arguments(Harbour, Harbour)]
    [Arguments(Reef, Reef)]
    public async Task A_Yes_To_The_Question_About_An_Edit_That_Has_Gone_Meanwhile_Ends_No_Other(string name, string other)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        page.Confirmations.Holds = true;
        var cancel = page.ClickAsync("Cancel", Bar);
        await page.Until(() => page.Confirmations.IsPending);
        page.Confirmations.Holds = false;
        await EditAsync(page, other);

        await page.Cut.InvokeAsync(() => page.Confirmations.Resolve(true));
        await cancel;

        await Assert.That(OpenName(page)).IsEqualTo(other);
    }

    /// <summary>The active route's line is drawn by the page's start otherwise,
    /// which is not through yet.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_Edit_That_Ends_While_The_Resources_Are_Drawn_Has_The_Active_Route_Fetched_And_Drawn(bool isDrawingBroken)
    {
        await using var page = NewPage();
        page.Kept("waypoints").Server["w1"] = JsonNode.Parse("""
            {"name":"Dock","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[8.0,47.0]},"properties":{}}}
            """)!;
        var engine = new TaskCompletionSource();
        page.EngineGate = engine.Task;
        await page.OpenAsync();
        await page.ReceiveAsync("vessels.self", ("navigation.course.activeRoute",
            """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":2,"reverse":false}"""));
        if (isDrawingBroken) page.Fail("SetActiveRoute");
        int reads = 0;
        page.Kept("routes").BeforeRead = () => reads++;
        int? readByTheEnd = null;
        page.During("AddWaypointMarker", () =>
        {
            if (readByTheEnd is not null) return;
            _ = page.Cut.Instance.EditRouteById("r2");
            _ = page.Cut.Instance.OnKeyShortcut("escape");
            readByTheEnd = reads;
        });

        await page.Cut.InvokeAsync(engine.SetResult);
        await page.Until(() => readByTheEnd is not null);

        await Assert.That(readByTheEnd).IsEqualTo(1);
        await Assert.That(OpenName(page)).IsNull();
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
    }

    [Test]
    public async Task The_Route_The_Helm_Saw_Opens_When_It_Is_Deleted_While_He_Is_Asked()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Reef);
        await NameAsync(page, "Changed");
        page.Confirmations.WhileAsked = () => page.Resources.HandleResourceDelta("routes", "r1",
            JsonDocument.Parse("null").RootElement);

        await EditAsync(page, Harbour);

        await Assert.That(OpenName(page)).IsEqualTo(Harbour);
    }

    [Test]
    [Arguments(Harbour, "no readable geometry")]
    [Arguments(Reef, "cannot be edited here")]
    public async Task What_Is_Changed_Into_Something_That_Cannot_Be_Edited_While_The_Helm_Is_Asked_Is_Not_Opened(
        string name, string told)
    {
        await using var page = await NewPage().RenderAsync();
        string open = name == Reef ? Harbour : Reef;
        await EditAsync(page, open);
        await NameAsync(page, "Changed");
        page.Confirmations.WhileAsked = () => page.Resources.HandleResourceDelta(
            name == Reef ? "regions" : "routes", name == Reef ? "g1" : "r1",
            JsonSerializer.SerializeToElement(name == Reef
                ? Region(Reef, $"[{Ring},{Unreadable}]")
                : Route(Harbour, "[[8.0,47.0]]")));

        await EditAsync(page, name);

        await Assert.That(page.Told).Contains(m => m.Contains(told));
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    public async Task A_Region_Deleted_While_The_Helm_Is_Asked_Opens_As_He_Saw_It()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        page.Confirmations.WhileAsked = () => page.Resources.HandleResourceDelta("regions", "g1",
            JsonDocument.Parse("null").RootElement);

        await EditAsync(page, Reef);

        await Assert.That(OpenName(page)).IsEqualTo(Reef);
    }

    [Test]
    public async Task Of_A_Region_With_Several_Outlines_The_First_Is_Edited_And_The_Helm_Is_Told()
    {
        await using var page = NewPage();
        const string second = "[[[9.0,47.0],[9.1,47.0],[9.1,47.1],[9.0,47.0]]]";
        page.Kept("regions").Server["g1"] = JsonNode.Parse($$"""
            {"feature":{"type":"Feature","properties":{},
             "geometry":{"type":"MultiPolygon","coordinates":[{{Ring}},{{second}}] } } }
            """)!;
        await page.RenderAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRegion("g1"));

        await Assert.That(page.Told).Contains("Editing the first ring only (multi-ring not yet supported)");
        await Assert.That(OpenName(page)).IsEqualTo("");

        page.Kept("regions").Server.Remove("g1");
        await page.ClickAsync("Remove vertex 1");
        await page.ClickAsync("Save", Bar);
        await Assert.That(page.Told).Contains(m => m.EndsWith(
            "Save again to store this outline as a new region, without the other polygons and holes of the old one"));
    }

    [Test]
    public async Task A_Region_Without_An_Outline_Is_Refused_With_That_Reason()
    {
        await using var page = NewPage();
        page.Kept("regions").Server["g2"] = Region("Empty", "[]");
        await page.RenderAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRegion("g2"));

        await Assert.That(page.Told).Contains("Region 'Empty' has no outline that can be edited");
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    public async Task No_Edit_Starts_Before_The_Chart_Is_There()
    {
        await using var page = NewPage();
        page.EngineGate = new TaskCompletionSource().Task;
        await page.OpenAsync();

        await page.ClickAsync("Add waypoint / note / region / route at chart centre");
        await page.ClickAsync("Route", ".ctrl-more-menu");

        await Assert.That(page.Told).Contains("The chart is not ready yet; try again in a moment");
        await Assert.That(OpenName(page)).IsNull();
        // Nothing comes up over the chart in its place.
        await Assert.That(page.Cut.FindAll(".chart-panel")).IsEmpty();
    }

    [Test]
    public async Task A_New_Region_Stored_As_Its_Save_Is_Given_Up_Stays_Open()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        page.Regions.CreateHook = region =>
        {
            page.Time.Advance(SaveGuard.Limit);
            return ResourceWriteResult<SignalkRegion>.Stored(new() { Id = region.Id, Name = region.Name });
        };
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add region");
        await page.Cut.ChooseAsync("Polygon");
        await page.ClickAsync("Start drawing");
        foreach (var (x, y) in new[] { (200, 200), (400, 200), (400, 400) })
            await page.TapChartAsync(x, y);
        await NameAsync(page, "Shoal");
        // The panel has the whole drawing: nothing but the give-up keeps it open.
        await page.Cut.InvokeAsync(async () =>
        {
            page.Bridge.Frame();
            await Task.Yield();
        });
        page.PassDataTick();
        await page.Until(() => page.Cut.Find(".route-edit-stats").TextContent.StartsWith("3 vertices"));

        await page.ClickAsync("Save", Bar);

        await page.Until(() => page.Told.Contains("Saved region 'Shoal' (3 vertices)"));
        await Assert.That(OpenName(page)).IsEqualTo("Shoal");
    }

    [Test]
    public async Task A_Moved_Point_Keeps_Its_Name()
    {
        await using var page = NewPage();
        var route = Route(Harbour, "[[8.0,47.0],[8.1,47.1]]");
        route["feature"]!["properties"]!["coordinatesMeta"] = JsonNode.Parse("""[{"name":"Buoy A"},{"name":"Buoy B"}]""");
        page.Kept("routes").Server["r1"] = route;
        await page.RenderAsync();
        await EditAsync(page, Harbour);

        await page.Cut.InvokeAsync(() => page.Layers.Edit.LoadRouteForEdit([[47.0, 8.0], [47.2, 8.2]]));
        await page.ClickAsync("Save", Bar);

        var saved = page.Kept("routes").Server["r1"]!["feature"]!["properties"]!["coordinatesMeta"]!.AsArray();
        await Assert.That(saved.Select(m => m!["name"]!.GetValue<string>()))
            .IsEquivalentTo(["Buoy A", "Buoy B"], CollectionOrdering.Matching);
    }

    // The chart has looked at the new route, not yet switched on, while its
    // draft was being cleared.
    [Test]
    public async Task A_New_Route_Is_Drawn_However_Long_Its_Draft_Takes_To_Clear()
    {
        var storage = new HeldStorage();
        await using var page = await NewPage(storage).RenderAsync();
        await NewRouteAsync(page);
        await NameAsync(page, "Night run");
        await page.TapChartAsync(200, 200);
        await page.TapChartAsync(400, 400);
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), answer.Task);
        var cleared = new TaskCompletionSource();
        storage.Gate = cleared.Task;
        answer.SetResult();
        await page.Until(() => storage.IsWaiting);

        page.PassDataTick();
        await page.Cut.InvokeAsync(cleared.SetResult);
        await save;

        string id = page.Kept("routes").Sent.Single().Id;
        await page.Until(() => page.CallsFor(id).Contains("UpdateRoute"));
    }

    [Test]
    public async Task A_Copy_Stored_After_A_Later_One_Was_Given_Up_And_The_Edit_Cancelled_Brings_No_Draft_Back()
    {
        await using var page = await NewPage().RenderAsync();
        var routes = page.Kept("routes");
        await EditAsync(page, Harbour);
        var (first, read) = await GiveUpASaveBeingReadAsync(page);
        // A later save of the copy, which has no answer either.
        routes.Gate = new TaskCompletionSource().Task;
        var second = page.ClickAsync("Save copy", Bar);
        page.Time.Advance(SaveGuard.SlowAfter);
        await page.ClickAsync("Stop waiting", Bar);
        await second;
        await page.ClickAsync("Cancel", Bar);
        await Assert.That(OpenName(page)).IsNull();

        await page.Cut.InvokeAsync(read.SetResult);

        await page.Until(() => page.Told.Any(m => m.Contains("went through after all")));
        await first;
        await Assert.That(DraftsKept(page)).IsEqualTo(0);
    }

    [Test]
    public async Task The_Names_Of_The_Points_Follow_Them_Through_The_Edit()
    {
        await using var page = NewPage();
        var route = Route(Harbour, "[[8.0,47.0],[8.1,47.1]]");
        route["feature"]!["properties"]!["coordinatesMeta"] = JsonNode.Parse("""[{"name":"Buoy A"},{"name":"WP2"}]""");
        page.Kept("routes").Server["r1"] = route;
        await page.RenderAsync();
        await EditAsync(page, Harbour);

        await page.ClickAsync("Reverse waypoint order", Bar);

        var rows = page.Cut.FindAll(".route-edit-wp-row");
        await Assert.That(rows.Select(r => r.QuerySelector(".route-edit-wp-label")?.TextContent))
            .IsEquivalentTo([null, "Buoy A"]);

        await page.ClickAsync("Save", Bar);
        var saved = page.Kept("routes").Server["r1"]!["feature"]!["properties"]!["coordinatesMeta"]!.AsArray();
        await Assert.That(saved.Select(m => m!["name"]!.GetValue<string>())).IsEquivalentTo(["WP1", "Buoy A"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Look_At_The_Drawing_That_Comes_After_The_Edit_Ended_Does_Nothing()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await page.Cut.InvokeAsync(() => page.Layers.Edit.ReverseEditRoute());
        await page.Cut.InvokeAsync(async () => { page.Bridge.Frame(); await Task.Yield(); });
        await page.Cut.InvokeAsync(() => page.Layers.Edit.ReverseEditRoute());
        await page.Cut.InvokeAsync(() => page.Bridge.Frame());
        page.Confirmations.AutoConfirm = true;
        await page.ClickAsync("Cancel", Bar);

        page.PassDataTick();
        await page.Cut.InvokeAsync(Task.Yield().GetAwaiter().GetResult);

        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    [Arguments(Harbour, "Add at least 2 waypoints before saving")]
    [Arguments(Reef, "Add at least 3 vertices before saving")]
    public async Task A_Drawing_That_Lost_Points_The_Panel_Has_Not_Seen_Yet_Is_Not_Saved_Short(string name, string told)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        // No frame since: the panel still shows what was there.
        await page.Cut.InvokeAsync(() =>
        {
            if (name == Reef)
            {
                page.Layers.Edit.RemovePolygonEditVertex(0);
                page.Layers.Edit.RemovePolygonEditVertex(0);
            }
            else page.Layers.Edit.RemoveRouteEditWaypoint(0);
        });

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains(told);
        await Assert.That(ServerOf(page, name).Writes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Save_Given_Up_While_The_Draft_Is_Written_Writes_Nothing_To_The_Server()
    {
        var storage = new HeldStorage();
        await using var page = await NewPage(storage).RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        storage.IsHeld = true;
        var save = page.ClickAsync("Save", Bar);
        page.Time.Advance(SaveGuard.SlowAfter);

        await page.ClickAsync("Stop waiting", Bar);
        await save;

        await Assert.That(page.Told).Contains(m => m.Contains("It may have been saved"));
        await Assert.That(page.Kept("routes").Writes).IsEqualTo(0);
        await Assert.That(OpenName(page)).IsEqualTo("Changed");
    }

    [Test]
    public async Task A_Draft_That_Cannot_Be_Kept_Does_Not_Stop_The_Save()
    {
        var storage = new HeldStorage { IsFull = true };
        await using var page = await NewPage(storage).RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains("Saved route 'Changed' (2 waypoints)");
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    public async Task A_Save_The_Server_Refuses_After_The_Chart_Was_Left_Says_That_The_Work_Is_Kept()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        var answer = new TaskCompletionSource();
        var others = page.Answer!;
        bool isAsked = false;
        page.Answer = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/r1")
            ? RefuseLaterAsync()
            : others(request);
        var save = page.ClickAsync("Save", Bar);
        await page.Until(() => isAsked);
        await page.LeaveAsync();

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains(m => m.StartsWith("Failed to save route:")
            && m.EndsWith(". It is kept, and offered again the next time the chart opens"));

        async Task<HttpResponseMessage> RefuseLaterAsync()
        {
            isAsked = true;
            await answer.Task;
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }
    }

    [Test]
    public async Task A_New_Route_Saved_After_The_Chart_Was_Left_Says_Where_To_Switch_It_On()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Night run");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), answer.Task, "Save copy");
        await page.LeaveAsync();

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains("Saved route 'Night run' (2 waypoints); switch it on in Layers");
    }

    [Test]
    public async Task Save_And_Go_Does_Not_Start_A_Route_Whose_Waypoints_Another_Client_Changed()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        page.Kept("routes").Server["r1"] = Route(Harbour, "[[8.0,47.0],[8.05,47.0],[8.1,47.1]]");

        await page.ClickAsync("Save & navigate", Bar);

        await Assert.That(page.Told).Contains(m => m.Contains("its waypoints were changed on another plotter"));
        await Assert.That(_courses).IsEmpty();
    }

    [Test]
    public async Task Save_And_Go_Starts_Nothing_When_The_Drawing_Changed_During_The_Save()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), answer.Task, "Save & navigate");
        await NameAsync(page, "Changed twice");

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains(
            "What you changed while the route was being saved is not saved yet, and navigation was not started");
        await Assert.That(_courses).IsEmpty();
        await Assert.That(OpenName(page)).IsEqualTo("Changed twice");
    }

    [Test]
    public async Task A_New_Route_Another_Client_Changed_Since_Its_Save_Is_Stored_Beside_It()
    {
        await using var page = await NewPage().RenderAsync();
        var routes = page.Kept("routes");
        await NewRouteAsync(page);
        await page.TapChartAsync(200, 200);
        await page.TapChartAsync(400, 400);
        routes.BeforeAnswer = () => throw new HttpRequestException("connection lost");
        await page.ClickAsync("Save", Bar);
        routes.BeforeAnswer = null;
        var (id, sent) = routes.Sent.Single();
        routes.Server[id] = Route("Theirs", "[[9.0,47.0],[9.1,47.1]]");

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains(m => m.EndsWith("Save again to store this drawing beside it"));
        await Assert.That(OpenName(page)).IsNotNull();
    }

    [Test]
    public async Task Save_And_Go_Says_When_The_Server_Refuses_The_Start_Without_A_Reason()
    {
        await using var page = NewPage();
        page.Answer = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/course/activeRoute")
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"message":""}""") })
            : null;
        await page.RenderAsync();
        await EditAsync(page, Harbour);

        await page.ClickAsync("Save & navigate", Bar);

        await Assert.That(page.Told).Contains("Route saved but couldn't start navigation: tap Navigate on the route in Layers");
    }

    // Saved whatever the helm answers: the drawing is safe before the question.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Save_And_Go_Over_Another_Course_Saves_And_Then_Asks(bool agrees)
    {
        await using var page = await NewPage().RenderAsync();
        await page.ReceiveAsync("vessels.self", ("navigation.course.nextPoint.position", """{"latitude":45,"longitude":8}"""));
        page.Confirmations.AutoConfirm = agrees;
        await EditAsync(page, Harbour);
        await NameAsync(page, "Night run");

        await page.ClickAsync("Save & navigate", Bar);

        await Assert.That((page.Confirmations.CallCount, page.Confirmations.LastMessage, page.Confirmations.ConfirmLabel))
            .IsEqualTo((1, "Replace the active course with 'Night run'?", "Replace"));
        await Assert.That(page.Kept("routes").Writes).IsEqualTo(1);
        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(_courses).IsEquivalentTo(agrees ? ["r1"] : (string[])[]);
    }

    // The question is no part of the save, which is given up after a while.
    [Test]
    public async Task Save_And_Go_Waits_For_The_Answer_To_Its_Question_As_Long_As_It_Takes()
    {
        await using var page = await NewPage().RenderAsync();
        await page.ReceiveAsync("vessels.self", ("navigation.course.nextPoint.position", """{"latitude":45,"longitude":8}"""));
        page.Confirmations.Holds = true;
        await EditAsync(page, Harbour);
        var save = page.ClickAsync("Save & navigate", Bar);
        await page.Until(() => page.Confirmations.IsPending);

        page.Time.Advance(SaveGuard.Limit);
        await page.Cut.InvokeAsync(() => page.Confirmations.Resolve(true));
        await save;

        await Assert.That(page.Told).Contains("Navigating route 'Harbour run'");
        await Assert.That(page.Told).DoesNotContain(m => m.Contains("got no answer"));
        await Assert.That(_courses).IsEquivalentTo(["r1"]);
    }

    [Test]
    public async Task A_Start_That_Hangs_Is_Given_Up_With_A_Word_On_What_To_Look_At()
    {
        await using var page = NewPage();
        bool isAsked = false;
        page.Answer = request =>
        {
            if (request.Method != HttpMethod.Put || !request.RequestUri!.AbsolutePath.EndsWith("/course/activeRoute")) return null;
            isAsked = true;
            return new TaskCompletionSource<HttpResponseMessage>().Task;
        };
        await page.RenderAsync();
        await EditAsync(page, Harbour);
        var save = page.ClickAsync("Save & navigate", Bar);
        await page.Until(() => isAsked);
        page.Time.Advance(SaveGuard.Limit);
        await save;

        await page.Until(() => page.Told.Any(m => m.StartsWith("The route is saved, but what follows the save got no answer")));
        await Assert.That(page.Told).DoesNotContain(m => m.StartsWith("Route saved, but start navigation"));
    }

    [Test]
    public async Task A_Waypoint_Removed_In_The_Panel_Leaves_The_Drawing()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await page.Until(() => page.Cut.FindAll(".route-edit-wp-remove").Count == 2);

        await page.ClickElementAsync("button[title='Remove waypoint 1']");

        await Assert.That(page.Layers.Edit.GetEditRouteState()!.Coords.Length).IsEqualTo(1);
        await Assert.That(page.Cut.Find(Bar).TextContent).Contains("1 WP");
    }

    [Test]
    public async Task A_Route_Without_A_Name_Opens_With_The_Name_Left_Empty()
    {
        await using var page = NewPage();
        page.Kept("routes").Server["r3"] = JsonNode.Parse("""
            {"feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[[8.0,47.0],[8.1,47.1]]}}}
            """)!;
        await page.RenderAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRouteById("r3"));

        await Assert.That(OpenName(page)).IsEqualTo("");
    }

    // The panel keeps what it last read: a chart that lost the drawing is no
    // change to ask about.
    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task An_Edit_Whose_Drawing_Is_Lost_Is_Cancelled_By_What_The_Panel_Shows(string name)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        page.LoseDrawing();

        await page.ClickAsync("Cancel", Bar);

        await Assert.That(page.Confirmations.LastMessage).IsNull();
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    [Arguments(Harbour, "/r1", "Save route")]
    [Arguments(Reef, "/g1", "Save region 'Changed'")]
    public async Task A_Save_That_Breaks_Down_Is_Told_And_Keeps_The_Edit(string name, string path, string told)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        page.Answer = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith(path)
            ? throw new NotSupportedException("boom")
            : null;

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains(m => m.StartsWith(told));
        await Assert.That(OpenName(page)).IsEqualTo("Changed");
    }

    [Test]
    public async Task A_New_Route_The_Browser_Cannot_Keep_Switched_On_Is_Saved_And_The_Helm_Is_Told()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        page.Settings.IsStorageFull = true;

        await page.ClickAsync("Save copy", Bar);

        await Assert.That(page.Kept("routes").Sent).Count().IsEqualTo(1);
        await Assert.That(page.Told).Contains(m => m.StartsWith("Saved route 'Harbour run (copy)'"));
        await Assert.That(page.Told).Contains(m => m.StartsWith("Display route"));
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    public async Task A_Start_That_Breaks_Down_Is_Told_With_The_Route_Saved()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        page.Answer = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/course/activeRoute")
            ? throw new NotSupportedException("boom")
            : null;

        await page.ClickAsync("Save & navigate", Bar);

        await Assert.That(page.Told).Contains(m => m.StartsWith("Route saved, but start navigation"));
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    public async Task Save_And_Go_On_An_Unchanged_Route_Answered_Too_Late_Starts_Nothing()
    {
        await using var page = new MapPageFixture();
        page.Routes.Routes.Add(new SignalkRoute
        {
            Id = "r1",
            Name = Harbour,
            Feature = Route(Harbour, "[[8.0,47.0],[8.1,47.1]]")["feature"].Deserialize<GeoJsonFeature>(JsonSerializerOptions.Web),
        });
        page.Routes.UpdateHook = _ =>
        {
            page.Time.Advance(SaveGuard.Limit);
            return Task.CompletedTask;
        };
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRouteById("r1"));

        await page.ClickAsync("Save & navigate", Bar);

        await page.Until(() => page.Told.Any(m => m.StartsWith("The save that got no answer went through after all")));
        await Assert.That(OpenName(page)).IsEqualTo(Harbour);
    }

    [Test]
    public async Task A_Save_Given_Up_While_Its_Draft_Is_Cleared_Leaves_The_Edit_Open()
    {
        var storage = new HeldStorage();
        await using var page = await NewPage(storage).RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), answer.Task);
        var cleared = new TaskCompletionSource();
        storage.Gate = cleared.Task;
        answer.SetResult();
        await page.Until(() => storage.IsWaiting);

        page.Time.Advance(SaveGuard.Limit);
        await page.Cut.InvokeAsync(cleared.SetResult);
        await save;

        await page.Until(() => page.Told.Any(m => m.StartsWith("Saved route 'Changed'")));
        await Assert.That(OpenName(page)).IsEqualTo("Changed");
    }

    // Save & navigate on a route nothing was changed on has no draft to speak of.
    [Test]
    public async Task Leaving_While_An_Unchanged_Route_Is_Being_Saved_Is_Asked_About_The_Route()
    {
        await using var page = new MapPageFixture();
        page.Routes.Routes.Add(new SignalkRoute
        {
            Id = "r1",
            Name = Harbour,
            Feature = Route(Harbour, "[[8.0,47.0],[8.1,47.1]]")["feature"].Deserialize<GeoJsonFeature>(JsonSerializerOptions.Web),
        });
        var answer = new TaskCompletionSource();
        bool isAsked = false;
        page.Routes.UpdateHook = _ =>
        {
            isAsked = true;
            return answer.Task;
        };
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRouteById("r1"));
        var save = page.ClickAsync("Save & navigate", Bar);
        await page.Until(() => isAsked);

        await page.Cut.InvokeAsync(() => page.GoTo("resources"));

        await Assert.That(page.Confirmations.LastMessage).StartsWith("The route is still being saved. Leave?");
        await page.Cut.InvokeAsync(answer.SetResult);
        await save;
    }

    [Test]
    public async Task A_Discarded_Route_Is_Off_The_Screen_While_Its_Draft_Is_Being_Cleared()
    {
        var storage = new HeldStorage();
        await using var page = await NewPage(storage).RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        page.Kept("routes").BeforeAnswer = () => throw new HttpRequestException("connection lost");
        await page.ClickAsync("Save", Bar);
        var cleared = new TaskCompletionSource();
        storage.Gate = cleared.Task;
        page.Confirmations.Holds = true;
        var cancel = page.ClickAsync("Cancel", Bar);
        await page.Until(() => page.Confirmations.IsPending);

        await page.Cut.InvokeAsync(() => page.Confirmations.Resolve(true));
        await page.Until(() => storage.IsWaiting);

        await Assert.That(OpenName(page)).IsNull();
        await page.Cut.InvokeAsync(cleared.SetResult);
        await cancel;
    }

    private static async Task NewRouteAsync(MapPageFixture page)
    {
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add route");
    }

    /// <summary>A storage whose writes of the drafts hang, or find no
    /// room.</summary>
    private sealed class HeldStorage : InMemoryKv, IKeyValueStore
    {
        public HeldStorage()
        {
            Values["hints.welcome.v1.dismissed"] = "1";
            Values["hints.mapLongPress.v1.dismissed"] = "1";
        }

        public bool IsHeld { get; set; }
        public bool IsFull { get; set; }
        /// <summary>Holds a write back until it is done, its caller's
        /// patience or not.</summary>
        public Task Gate { get; set; } = Task.CompletedTask;
        public bool IsWaiting { get; private set; }

        public override async Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            if (key == RouteDraftStore.StorageKey)
            {
                if (IsFull) throw new JSException("QuotaExceededError");
                if (IsHeld) await Task.Delay(Timeout.Infinite, ct);
                await PassAsync();
            }
            await base.SetAsync(key, value, ct);
        }

        // The last draft goes with its key.
        public override async Task RemoveAsync(string key, CancellationToken ct = default)
        {
            if (key == RouteDraftStore.StorageKey) await PassAsync();
            await base.RemoveAsync(key, ct);
        }

        private Task PassAsync()
        {
            IsWaiting |= !Gate.IsCompleted;
            return Gate;
        }
    }

    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task An_Edit_Takes_The_Panel_And_The_Menu_Off_The_Chart_It_Is_Drawn_On(string name)
    {
        await using var page = await NewPage().RenderAsync();

        await EditAsync(page, name);
        await Assert.That(page.Cut.FindAll(".chart-panel")).IsEmpty();

        // The popup of the route or region stays up beside the Add menu.
        await page.ClickAsync("Cancel", Bar);
        await page.ClickAsync("Add waypoint / note / region / route at chart centre");
        await page.Cut.InvokeAsync(() => name == Reef ? page.Cut.Instance.EditRegion("g1") : page.Cut.Instance.EditRouteById("r1"));
        await Assert.That(page.Cut.FindAll(".menu-backdrop")).IsEmpty();
        await Assert.That(OpenName(page)).IsEqualTo(name);
        // The layout keeps the alarm banner off the edit's bar.
        await Assert.That(page.Chrome.BottomPanelOpen).IsTrue();

        // Its drawing goes with it.
        await page.ClickAsync("Cancel", Bar);
        await Assert.That(page.Layers.Edit.GetPolygonEditCoords()).IsNull();
        await Assert.That(page.Layers.Edit.GetEditRouteState()).IsNull();
        await Assert.That(page.Chrome.BottomPanelOpen).IsFalse();
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    public async Task A_Cancelled_Route_Edit_Says_How_Much_It_Discarded()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");

        await page.ClickAsync("Cancel", Bar);

        await Assert.That(page.Told).IsEquivalentTo(["Route edit cancelled (2 waypoints discarded)"]);
    }

    [Test]
    public async Task A_New_Edit_Opens_When_The_Open_One_Was_Saved_While_The_Helm_Was_Asked()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        page.Confirmations.Holds = true;
        var opening = EditAsync(page, Reef);
        await page.Until(() => page.Confirmations.IsPending);
        await page.ClickAsync("Save", Bar);

        await page.Cut.InvokeAsync(() => page.Confirmations.Resolve(true));
        await opening;

        await Assert.That(OpenName(page)).IsEqualTo(Reef);
    }

    // Lost, the answer leaves open what the server has, so going back to what
    // was opened is a change to write too.
    [Test]
    [Arguments(Harbour)]
    [Arguments(Reef)]
    public async Task A_Name_Taken_Back_After_A_Save_Without_An_Answer_Is_Written(string name)
    {
        await using var page = await NewPage().RenderAsync();
        var server = ServerOf(page, name);
        await EditAsync(page, name);
        await NameAsync(page, "Changed");
        server.BeforeAnswer = () => throw new HttpRequestException("connection lost");
        await page.ClickAsync("Save", Bar);
        await Assert.That(page.Told).Contains(m => m.StartsWith($"Failed to save {What(name)}") || m.StartsWith($"Save {What(name)}"));
        if (name != Reef) await Assert.That(page.Told).Contains(m => m.EndsWith(". The same save again writes over it"));
        server.BeforeAnswer = null;

        await NameAsync(page, name);
        await page.ClickAsync("Save", Bar);

        await Assert.That(OpenName(page)).IsNull();
        await Assert.That(server.Server.Values.Select(v => (string?)v["name"])).Contains(name).And.DoesNotContain("Changed");
    }

    [Test]
    public async Task A_Save_The_Server_Refused_Says_Only_Why_And_Leaves_Nothing_To_Write()
    {
        await using var page = await NewPage().RenderAsync();
        var others = page.Answer!;
        page.Answer = request => request.Method == HttpMethod.Put
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))
            : others(request);
        foreach (var name in new[] { Harbour, Reef })
        {
            await EditAsync(page, name);
            await NameAsync(page, "Changed");
            await page.ClickAsync("Save", Bar);
            await Assert.That(page.Told.Last())
                .IsEqualTo(name == Reef ? "Save region 'Changed' failed: HTTP 403" : "Failed to save route: HTTP 403");

            await NameAsync(page, name);
            await page.ClickAsync("Save", Bar);
            await Assert.That(page.Told.Last()).IsEqualTo($"Nothing was changed on the {What(name)}");
        }
    }

    [Test]
    public async Task A_Changed_Region_Is_Told_As_Updated()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Reef);
        await NameAsync(page, "Changed");

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).IsEquivalentTo(["Updated region 'Changed' (4 vertices)"]);
    }

    [Test]
    public async Task A_New_Route_Is_Told_As_Saved_And_Drawn()
    {
        await using var page = await NewPage().RenderAsync();
        await NewRouteAsync(page);
        await NameAsync(page, "Night run");
        await page.TapChartAsync(200, 200);
        await page.TapChartAsync(400, 400);

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).Contains("Saved route 'Night run' (2 waypoints)");
        string id = page.Kept("routes").Sent.Single().Id;
        await page.Until(() => page.CallsFor(id).Contains("UpdateRoute"));
    }

    [Test]
    public async Task A_Save_Of_The_Name_Says_Nothing_Of_Navigation_Another_Client_Has_Not_Touched()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        page.Kept("routes").Server["r1"] = Route(Harbour, "[[8.0,47.0],[8.05,47.0],[8.1,47.1]]");

        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Told).IsEquivalentTo(["Saved route 'Changed' (3 waypoints)"]);
    }

    [Test]
    public async Task A_Route_Saved_With_The_Drawing_Changed_Meanwhile_Stays_Open()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        await NameAsync(page, "Changed");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), answer.Task);
        // No frame since: the panel has not read it.
        await page.Cut.InvokeAsync(() => page.Layers.Edit.ReverseEditRoute());

        answer.SetResult();
        await save;

        await Assert.That(OpenName(page)).IsEqualTo("Changed");
    }

    [Test]
    public async Task The_Panel_Follows_A_Change_That_Moves_A_Point_Or_Only_What_Can_Be_Undone()
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, Harbour);
        string Stats() => page.Cut.Find($"{Bar} .route-edit-stats").TextContent;
        bool CanUndo() => page.Cut.FindAll($"{Bar} button[title='Undo the last change']").Count == 1;
        string opened = Stats();

        await LoadAsync([[47.0, 8.0], [47.3, 8.3]]);
        await Assert.That(Stats()).IsNotEqualTo(opened);
        await Assert.That(CanUndo()).IsFalse();

        await page.ClickAsync("Reverse waypoint order", Bar);
        await page.ClickAsync("Reverse waypoint order", Bar);
        await Assert.That(CanUndo()).IsTrue();
        await LoadAsync([[47.0, 8.0], [47.3, 8.3]]);
        await Assert.That(CanUndo()).IsFalse();

        async Task LoadAsync(double[][] coords)
        {
            await page.Cut.InvokeAsync(async () =>
            {
                page.Layers.Edit.LoadRouteForEdit(coords);
                page.Bridge.Frame();
                await Task.Yield();
            });
            page.PassDataTick();
        }
    }

    // There and back over the same place: reversed, only the names move.
    private async Task<MapPageFixture> EditOutAndBackAsync()
    {
        var page = NewPage();
        var route = Route(Harbour, "[[8.0,47.0],[8.1,47.1],[8.0,47.0]]");
        route["feature"]!["properties"]!["coordinatesMeta"] = JsonNode.Parse("""[{"name":"Out"},null,{"name":"Home"}]""");
        page.Kept("routes").Server["r1"] = route;
        await page.RenderAsync();
        await EditAsync(page, Harbour);
        return page;
    }

    [Test]
    public async Task The_Names_Follow_A_Change_That_Moves_No_Point()
    {
        await using var page = await EditOutAndBackAsync();
        IEnumerable<string?> Names() => page.Cut.FindAll(".route-edit-wp-row").Select(r => r.QuerySelector(".route-edit-wp-label")?.TextContent);

        await page.ClickAsync("Reverse waypoint order", Bar);
        await Assert.That(Names()).IsEquivalentTo(["Home", null, "Out"], CollectionOrdering.Matching);
        await page.ClickAsync("Reverse waypoint order", Bar);
        await Assert.That(Names()).IsEquivalentTo(["Out", null, "Home"], CollectionOrdering.Matching);

        await page.ClickAsync("Cancel", Bar);
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);
    }

    [Test]
    public async Task An_Out_And_Back_Route_Is_Saved_With_Its_Names_Reversed()
    {
        await using var page = await EditOutAndBackAsync();
        await page.ClickAsync("Reverse waypoint order", Bar);

        await page.ClickAsync("Save", Bar);

        var (id, saved) = page.Kept("routes").Sent.Single();
        await Assert.That(id).IsEqualTo("r1");
        await Assert.That(saved["feature"]!["properties"]!["coordinatesMeta"]!.AsArray().Select(m => m!["name"]!.GetValue<string>()))
            .IsEquivalentTo(["Home", "WP2", "Out"], CollectionOrdering.Matching);
        await Assert.That(OpenName(page)).IsNull();
    }

    [Test]
    public async Task A_Reversed_Out_And_Back_Route_Is_Not_Given_Up_Without_A_Question()
    {
        await using var page = await EditOutAndBackAsync();
        await page.ClickAsync("Reverse waypoint order", Bar);

        await page.ClickAsync("Cancel", Bar);

        await Assert.That(page.Confirmations.LastMessage).StartsWith("Discard route in progress (3 waypoints)");
    }

    [Test]
    public async Task An_Out_And_Back_Route_Reversed_While_It_Is_Saved_Stays_Open()
    {
        await using var page = await EditOutAndBackAsync();
        await NameAsync(page, "Changed");
        var answer = new TaskCompletionSource();
        var save = await HoldSaveAsync(page, page.Kept("routes"), answer.Task);
        await page.ClickAsync("Reverse waypoint order", Bar);

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains("What you changed while the route was being saved is not saved yet");
        await Assert.That(OpenName(page)).IsEqualTo("Changed");
    }

    [Test]
    public async Task A_Cancelled_Edit_Of_The_Followed_Route_Has_It_Drawn_Again_At_Once()
    {
        await using var page = await NewPage().RenderAsync();
        await page.ReceiveAsync("vessels.self", ("navigation.course.activeRoute",
            """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":2,"reverse":false}"""));
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
        await EditAsync(page, Harbour);
        int drawn = page.Calls["SetActiveRoute"], reads = 0;
        page.Kept("routes").BeforeRead = () => reads++;

        await page.ClickAsync("Cancel", Bar);

        await Assert.That(page.Calls["SetActiveRoute"]).IsGreaterThan(drawn);
        await Assert.That(reads).IsEqualTo(0);
    }

    [Test]
    [Arguments(Harbour, "SetActiveOverlayHidden", "Show the active route again")]
    [Arguments(Harbour, "StopRouteEdit", "Close the route drawing")]
    [Arguments(Reef, "StopPolygonEdit", "Close the region drawing")]
    public async Task What_The_Chart_Cannot_Do_As_An_Edit_Ends_Is_Told(string name, string function, string told)
    {
        await using var page = await NewPage().RenderAsync();
        await EditAsync(page, name);
        page.Fail(function);

        await page.ClickAsync("Cancel", Bar);

        await Assert.That(page.Told).Contains($"{told} failed");
        await Assert.That(OpenName(page)).IsNull();
    }
}

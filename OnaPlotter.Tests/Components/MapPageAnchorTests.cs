using System.Net;
using System.Text.Json.Nodes;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The anchor on the Map page: which panel is open, what is written to the
/// server and in which order, and what the helm is told, also when an answer
/// is late, lost or a refusal and when the server changes the anchor
/// meanwhile. When a drop counts as down is in AnchorDropFlowTests.
/// </summary>
public class MapPageAnchorTests
{
    private const string Self = "vessels.self";
    private const string Panel = ".anchor-edit-bar";
    private const string Drop = "plugins/anchoralarm/dropAnchor";
    private const string Position = "navigation/anchor/position";
    private const string MaxRadius = "navigation/anchor/maxRadius";

    private static readonly (string, string) Boat = ("navigation.position", """{"latitude":47,"longitude":8}""");
    private static readonly (string, string) Pin = ("navigation.anchor.position", """{"latitude":47.0001,"longitude":8}""");
    private static readonly (string, string) Course =
        ("navigation.course.nextPoint", """{"type":"Location","position":{"latitude":47.05,"longitude":8}}""");

    private static (string, string) Radius(string metres) => ("navigation.anchor.maxRadius", metres);

    private static HttpResponseMessage Done() =>
        new(HttpStatusCode.OK) { Content = new StringContent("""{"state":"COMPLETED","statusCode":200}""") };

    private static Task<HttpResponseMessage> NoAnswer() =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException("connection reset"));

    /// <summary>The page at <paramref name="values"/>, on a server that
    /// answers a call to a path ending in a key of <paramref name="answers"/>
    /// with its value and any other write with a success. The result's list
    /// has every write as "METHOD path body".</summary>
    private static async Task<(MapPageFixture Page, List<string> Writes)> PageAsync(
        Dictionary<string, Func<Task<HttpResponseMessage>>> answers, params (string, string)[] values)
    {
        List<string> writes = [];
        var page = new MapPageFixture();
        page.Answer = request =>
        {
            if (request.Method == HttpMethod.Get) return null;
            string path = request.RequestUri!.AbsolutePath;
            // The contents of these calls are buffered already.
            string body = request.Content is { } content ? new StreamReader(content.ReadAsStream()).ReadToEnd() : "";
            writes.Add($"{request.Method} {path} {body}");
            return answers.FirstOrDefault(a => path.EndsWith(a.Key)).Value is { } answer
                ? answer()
                : Task.FromResult(Done());
        };
        await page.RenderAsync();
        await page.ReceiveAsync(Self, values);
        return (page, writes);
    }

    private static async Task OpenDropPanelAsync(MapPageFixture page)
    {
        await page.Cut.FindAll(".map-controls .ctrl-btn").First(b => b.TextContent.Trim().StartsWith("Anchor")).ClickAsync(new());
        await Assert.That(page.Cut.Find(Panel).TextContent).Contains("Drop anchor");
    }

    private static Task PressAsync(MapPageFixture page, string button) =>
        page.ClickElementAsync($"{Panel} {button}");

    private static List<string> Messages(MapPageFixture page) => [.. page.Toasts.Active.Select(t => t.Message)];

    [Test]
    public async Task An_Unanswered_Drop_Leaves_The_Course_And_Leads_To_The_Radius_Once_The_Anchor_Is_There()
    {
        var (page, writes) = await PageAsync(new() { [Drop] = NoAnswer }, Boat, Course);
        await using var _ = page;
        await OpenDropPanelAsync(page);

        await PressAsync(page, ".anchor-edit-drop");

        await Assert.That(Messages(page)).Contains(
            "No answer to the anchor drop - waiting to see whether it is down. The course is still active");
        await Assert.That(HasPanel(page)).IsFalse();
        await Assert.That(DroppingButtons(page)).IsEqualTo(1);
        await page.ReceiveAsync(Self, Pin, Radius("null"));
        await page.Until(() => HasPanel(page, "Set alarm radius"));
        await Assert.That(DroppingButtons(page)).IsEqualTo(0);
        await Assert.That(writes).DoesNotContain(w => w.StartsWith("DELETE"));
        await Assert.That(writes.Count(w => w.StartsWith("POST"))).IsEqualTo(1);
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_While_A_Drop_Gets_No_Answer_Is_Not_Taken_For_It()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await PageAsync(new() { [Drop] = () => answer.Task }, Boat, Course);
        await using var _ = page;
        await OpenDropPanelAsync(page);
        var dropping = PressAsync(page, ".anchor-edit-drop");
        await page.ReceiveAsync(Self, Pin, Radius("40"));

        answer.SetException(new HttpRequestException("connection reset"));
        await dropping;

        await Assert.That(Messages(page)).Contains(
            "An anchor is down already, dropped elsewhere - panel closed. The course is still active");
        await Assert.That(Messages(page)).DoesNotContain(m => m.StartsWith("Anchor dropped"));
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        await Assert.That(writes).DoesNotContain(w => w.StartsWith("DELETE"));
    }

    [Test]
    public async Task An_Anchor_Seen_Before_Its_Drop_Fails_Without_An_Answer_Is_Down()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await PageAsync(new() { [Drop] = () => answer.Task }, Boat);
        await using var __ = page;
        await OpenDropPanelAsync(page);
        var dropping = PressAsync(page, ".anchor-edit-drop");
        await page.ReceiveAsync(Self, Pin, Radius("null"));
        await Assert.That(page.Cut.Find(Panel).TextContent).DoesNotContain("Set alarm radius");

        answer.SetException(new HttpRequestException("connection reset"));
        await dropping;

        await Assert.That(page.Cut.Find(Panel).TextContent).Contains("Set alarm radius");
        await Assert.That(Messages(page)).DoesNotContain(m => m.StartsWith("No answer"));
    }

    [Test]
    public async Task A_Radius_Left_From_An_Earlier_Anchor_Is_Cleared_Before_The_Drop_And_Arms_Nothing()
    {
        var (page, writes) = await PageAsync([], Boat, Radius("40"));
        await using var _ = page;
        await OpenDropPanelAsync(page);

        await PressAsync(page, ".anchor-edit-drop");
        await page.ReceiveAsync(Self, Pin);

        await Assert.That(writes).Count().IsEqualTo(2);
        await Assert.That(writes[0]).StartsWith("PUT").And.EndsWith(Position + """ {"value":null}""");
        await Assert.That(writes[1]).StartsWith("POST").And.Contains(Drop);
        await page.Until(() => page.Cut.FindAll(".anchor-panel.anchor-incomplete").Count == 1);
        await Assert.That(page.Cut.Find(Panel).TextContent).Contains("Set alarm radius");
    }

    [Test]
    public async Task A_Radius_Set_Without_An_Answer_Is_Not_Taken_For_One_Set_Elsewhere()
    {
        var (page, writes) = await PageAsync(new() { [MaxRadius] = NoAnswer }, Boat, Pin, Radius("null"));
        await using var _ = page;
        await page.Until(() => page.Cut.FindAll($"{Panel} .anchor-edit-set").Count == 1);
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(Messages(page)).Contains(m => m.StartsWith("Set radius failed"));
        await Assert.That(page.Cut.FindAll(Panel)).Count().IsEqualTo(1);
        string sent = writes.Single(w => w.Contains(MaxRadius)).Split(':')[^1].TrimEnd('}');

        await page.ReceiveAsync(Self, Radius(sent));

        await page.Until(() => page.Cut.FindAll(Panel).Count == 0);
        await Assert.That(Messages(page)).DoesNotContain(m => m.Contains("set elsewhere"));
    }

    private const string RaisedElsewhere = "Anchor was raised by another plotter or the server - panel closed";
    private const string Handle = "SetAnchorMoveMode";
    private const string Dropping = "Anchor dropping, waiting for the server";

    private static Task<HttpResponseMessage> Status(HttpStatusCode code) => Task.FromResult(new HttpResponseMessage(code));

    private static bool HasPanel(MapPageFixture page) => page.Cut.FindAll(Panel).Count == 1;

    private static bool HasPanel(MapPageFixture page, string title) =>
        HasPanel(page) && page.Cut.Find(Panel).TextContent.Contains(title);

    /// <summary>How many buttons say that a drop is under way.</summary>
    private static int DroppingButtons(MapPageFixture page) =>
        page.Cut.FindAll($".map-controls button[title='{Dropping}']").Count;

    private static bool Says(MapPageFixture page, string message) =>
        page.Toasts.Active.Any(t => t.Message == message);

    /// <summary>The page with an anchor down that has no radius, and the
    /// panel that opens for it.</summary>
    private static async Task<(MapPageFixture Page, List<string> Writes)> FirstArmAsync(
        Dictionary<string, Func<Task<HttpResponseMessage>>> answers)
    {
        var (page, writes) = await PageAsync(answers, Boat, Pin, Radius("null"));
        await page.Until(() => HasPanel(page, "Set alarm radius"));
        await page.Until(() => page.Cut.FindAll($"{Panel} .anchor-edit-move").Count == 1);
        return (page, writes);
    }

    /// <summary>The page with an armed anchor and the panel the helm opened
    /// from its HUD card.</summary>
    private static async Task<(MapPageFixture Page, List<string> Writes)> AdjustAsync(
        Dictionary<string, Func<Task<HttpResponseMessage>>> answers, string radius = "50")
    {
        var (page, writes) = await PageAsync(answers, Boat, Pin, Radius(radius));
        await page.Until(() => page.Cut.FindAll(".anchor-panel-tappable").Count == 1);
        await OpenAdjustAsync(page);
        return (page, writes);
    }

    /// <summary>Returns once the page made what it makes of these values: the
    /// HUD, here with a new depth, is the last to follow.</summary>
    private static async Task ReceiveAndHandleAsync(MapPageFixture page, params (string, string)[] values)
    {
        await page.ReceiveAsync(Self, [.. values, ("environment.depth.belowTransducer", "7.7")]);
        await page.Until(() => page.Cut.Markup.Contains("7.7"));
    }

    private static Task OpenAdjustAsync(MapPageFixture page) =>
        page.ClickElementAsync(".anchor-panel-tappable");

    private static Task PickAsync(MapPageFixture page, int metres) =>
        page.ClickAsync($"{metres} m swing radius", Panel);

    private static async Task StartEditAsync(MapPageFixture page)
    {
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Region");
        await page.ClickAsync("Polygon");
        await page.ClickAsync("Start drawing");
    }

    private static Task EndEditAsync(MapPageFixture page) => page.ClickAsync("Cancel", ".route-edit-bar");

    // --- What the panel shows ---

    private static string Eyebrow(MapPageFixture page) => page.Cut.Find($"{Panel} .anchor-edit-sub").TextContent;

    [Test]
    public async Task Wind_Renders_The_Hud_But_Not_The_Page_With_The_Panel_Open()
    {
        var (page, _) = await AdjustAsync([]);
        await using var __ = page;
        var hud = page.Cut.FindComponent<MapHud>().Instance;
        // Two at a time, so that all the first one does is through. The first
        // data after the opening renders the page once.
        await WindAsync(("4", "7.8"), ("5", "9.7"));
        // Unannounced, so that only a render of the page hands it on.
        page.Settings.DepthAlarmThreshold = 4.5;

        await WindAsync(("6", "11.7"), ("7", "13.6"));

        await Assert.That(hud.DepthAlarmThreshold).IsNotEqualTo(4.5);
        // Auto's radius does render it.
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":46.9997,"longitude":8}"""));
        await page.Until(() => hud.DepthAlarmThreshold == 4.5);

        async Task WindAsync(params (string MetersPerSecond, string Knots)[] values)
        {
            foreach (var (metersPerSecond, knots) in values)
            {
                await page.ReceiveAsync(Self, ("environment.wind.speedApparent", metersPerSecond));
                await page.Until(() => page.Cut.Markup.Contains(knots));
            }
        }
    }

    [Test]
    public async Task The_Panel_Follows_The_Depth_The_Swing_And_The_Chain()
    {
        // No fix yet: nothing to work Auto out from.
        var (page, _) = await PageAsync([], Pin, Radius("null"), ("environment.depth.belowTransducer", "6"));
        await using var __ = page;
        await page.Until(() => HasPanel(page) && Eyebrow(page) == "5x 6.0 m depth");
        await page.ReceiveAsync(Self, ("environment.depth.belowTransducer", "7"));
        await page.Until(() => Eyebrow(page) == "5x 7.0 m depth");
        await Assert.That(Picked(page)).IsEqualTo("Auto");

        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => Picked(page) == "Auto:\u00a020m");
        await Assert.That(Eyebrow(page)).IsEqualTo("swing 11 m + 5 m margin");
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":46.9997,"longitude":8}"""));
        await page.Until(() => Picked(page) == "Auto:\u00a050m" && Eyebrow(page) == "swing 44 m + 5 m margin");

        // Entered in the panel, no data needed.
        await page.Cut.InvokeAsync(() => page.Cut.Find($"{Panel} .anchor-edit-chain-input").ChangeAsync(new() { Value = "80" }));
        await Assert.That(Picked(page)).IsEqualTo("Auto:\u00a085m");
        await Assert.That(Eyebrow(page)).IsEqualTo("rode 80 m + 5 m margin");
    }

    // --- Raise ---

    private static async Task<Task> RaiseAsync(MapPageFixture page)
    {
        await page.Until(() => page.Cut.FindAll("button[title='Raise anchor (A)']").Count == 1);
        await page.ClickAsync("Raise anchor (A)");
        return page.ClickElementAsync(".map-controls button[title='Tap again to raise anchor']");
    }

    [Test]
    public async Task Raising_Clears_The_Position_Once_And_Dims_The_Anchor_Meanwhile()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await PageAsync(new() { [Position] = () => answer.Task }, Boat, Pin, Radius("50"));
        await using var _ = page;

        var first = await RaiseAsync(page);
        await page.Until(() => page.LastCall("SetAnchorRaising") is [true]);
        var second = await RaiseAsync(page);
        answer.SetResult(Done());
        await Task.WhenAll(first, second);

        await Assert.That(writes).Count().IsEqualTo(1);
        await Assert.That(writes[0]).StartsWith("PUT").And.EndsWith(Position + """ {"value":null}""");
        await Assert.That(Messages(page)).Contains("Anchor raised");
    }

    [Test]
    public async Task A_Refused_Raise_Says_Why_And_Leaves_The_Anchor_As_It_Was()
    {
        var (page, writes) = await PageAsync(
            new() { [Position] = () => Status(HttpStatusCode.Forbidden) }, Boat, Pin, Radius("50"));
        await using var _ = page;

        await await RaiseAsync(page);

        await Assert.That(Messages(page)).Contains("Raise failed: permission denied - check your SignalK login role");
        await Assert.That(page.Toasts.Active.Single().ExpiresAt - page.Time.GetUtcNow().UtcDateTime)
            .IsEqualTo(TimeSpan.FromSeconds(6));
        await page.Until(() => page.LastCall("SetAnchorRaising") is [false]);
        await await RaiseAsync(page);
        await Assert.That(writes).Count().IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Raise_Without_An_Answer_Says_So_And_Then_What_Became_Of_The_Anchor(bool isGone)
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await PageAsync(new() { [Position] = () => answer.Task }, Boat, Pin, Radius("50"));
        await using var __ = page;
        var raising = await RaiseAsync(page);
        // The wait counts from here, not from the tap.
        await page.Until(() => page.LastCall("SetAnchorRaising") is [true]);
        // A timeout comes later than the wait for the anchor to go.
        page.Time.Advance(TimeSpan.FromSeconds(6));
        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => page.LastCall("SetAnchorRaising") is [false]);

        answer.SetException(new HttpRequestException("connection reset"));
        await raising;

        await Assert.That(Messages(page)).Contains("No answer to the anchor raise - the anchor watch may be gone, waiting to see");
        await Assert.That(Messages(page)).DoesNotContain(m => m.StartsWith("Raise failed"));
        await Assert.That(page.LastCall("SetAnchorRaising")!).IsEquivalentTo(new object?[] { true });
        // The wait's own warning from above is off the screen by the next one.
        if (!isGone) page.Time.Advance(TimeSpan.FromSeconds(6));
        await page.ReceiveAsync(Self, isGone ? ("navigation.anchor.position", "null") : Boat);
        await page.Until(() => Says(page, isGone ? "Anchor raised" : "Anchor raise not confirmed by server - still anchored"));
        if (!isGone) await page.Until(() => page.LastCall("SetAnchorRaising") is [false]);
    }

    [Test]
    public async Task The_Reminder_Of_The_Radius_Waits_For_A_Raise_Under_Way()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await PageAsync(new() { [Position] = () => answer.Task }, Boat, Pin, Radius("50"));
        await using var __ = page;
        var raising = await RaiseAsync(page);
        await page.ReceiveAsync(Self, Radius("null"));
        await page.Until(() => page.Cut.FindAll(".anchor-panel.anchor-incomplete").Count == 1);
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();

        answer.SetResult(new(HttpStatusCode.Forbidden));
        await raising;
        await page.ReceiveAsync(Self, Boat);

        await page.Until(() => HasPanel(page, "Set alarm radius"));
    }

    /// <summary>Waits for a command that has to end by itself.</summary>
    private static Task EndsAsync(Task command) => command.WaitAsync(TimeSpan.FromSeconds(10));

    [Test]
    public async Task A_Raise_Without_An_Answer_Is_Given_Up_Though_The_Data_Tick_Hangs()
    {
        var (page, writes) = await AdjustAsync(new() { [Position] = NoAnswer });
        await using var _ = page;
        await PickAsync(page, 75);
        var asked = new TaskCompletionSource();
        page.Routes.GeometryHook = () =>
        {
            asked.TrySetResult();
            return new TaskCompletionSource().Task;
        };
        await page.ReceiveAsync(Self, ("navigation.course.activeRoute",
            """{"href":"/resources/routes/away","pointIndex":0,"pointTotal":2,"reverse":false}"""));
        await page.Until(() => asked.Task.IsCompleted);
        await await RaiseAsync(page);

        page.Time.Advance(TimeSpan.FromSeconds(6));
        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => Says(page, "Anchor raise not confirmed by server - still anchored"));
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(page.LastCall("SetAnchorRaising")!).IsEquivalentTo(new object?[] { false });
        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":75}""");
    }

    [Test]
    public async Task A_Raise_Stops_A_Move_That_Is_Out_And_Its_Radius()
    {
        var move = new TaskCompletionSource<HttpResponseMessage>();
        int calls = 0;
        var (page, writes) = await AdjustAsync(
            new() { [Position] = () => calls++ == 0 ? move.Task : Task.FromResult(Done()) });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        var setting = PressAsync(page, ".anchor-edit-set");

        await await RaiseAsync(page);
        await EndsAsync(setting);

        await Assert.That(writes).Count().IsEqualTo(2);
        await Assert.That(writes[0]).Contains("47.0005");
        await Assert.That(writes[1]).EndsWith(Position + """ {"value":null}""");
        await Assert.That(Messages(page)).IsEquivalentTo(["Anchor raised"]);
        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        await page.Until(() => !HasPanel(page));
        await Assert.That(Messages(page)).IsEquivalentTo(["Anchor raised"]);
    }

    [Test]
    public async Task A_Raise_That_Fails_Says_That_It_Stopped_A_Radius_Which_Can_Be_Set_Again()
    {
        var radius = new TaskCompletionSource<HttpResponseMessage>();
        int calls = 0;
        var (page, writes) = await AdjustAsync(new()
        {
            [MaxRadius] = () => calls++ == 0 ? radius.Task : Task.FromResult(Done()),
            [Position] = () => Status(HttpStatusCode.Forbidden),
        });
        await using var _ = page;
        await PickAsync(page, 75);
        var setting = PressAsync(page, ".anchor-edit-set");

        await await RaiseAsync(page);
        await EndsAsync(setting);

        await Assert.That(Messages(page)).IsEquivalentTo(["Raise failed: permission denied - check your SignalK login role."
            + " It stopped a change of the anchor's radius or position - check that and set it again"]);
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":75}""");
        await Assert.That(HasPanel(page)).IsFalse();
    }

    [Test]
    public async Task No_Radius_Follows_A_Raise_Until_The_Server_Showed_What_Became_Of_It()
    {
        var raise = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await AdjustAsync(new() { [Position] = () => raise.Task });
        await using var _ = page;
        await PickAsync(page, 75);
        var raising = await RaiseAsync(page);

        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(Messages(page)).IsEquivalentTo(["The anchor is being raised - radius and position are not sent"]);
        // An answer that takes longer than the wait for the anchor to go.
        page.Time.Advance(TimeSpan.FromSeconds(6));
        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => Says(page, "Anchor raise not confirmed by server - still anchored"));
        raise.SetResult(Done());
        await raising;
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes.Single()).Contains(Position);
        // Still there after another wait: the radius can be set.
        page.Time.Advance(TimeSpan.FromSeconds(6));
        await ReceiveAndHandleAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":75}""");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Refused_Raise_Of_An_Anchor_That_Went_Meanwhile_Says_That_It_Is_Gone(bool isPanelOpen)
    {
        var raise = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await AdjustAsync(new() { [Position] = () => raise.Task });
        await using var __ = page;
        if (!isPanelOpen) await page.ClickAsync("Close", Panel);
        var raising = await RaiseAsync(page);
        await ReceiveAndHandleAsync(page, ("navigation.anchor.position", "null"));

        raise.SetResult(new(HttpStatusCode.Forbidden));
        await raising;

        await Assert.That(Messages(page)).IsEquivalentTo(["Raise failed: permission denied - check your SignalK login role."
            + " The anchor is gone all the same - there is no anchor watch"]);
    }

    [Test]
    public async Task A_Refused_Raise_Says_That_Another_Anchor_Is_Down_By_Now()
    {
        var raise = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await AdjustAsync(new() { [Position] = () => raise.Task });
        await using var __ = page;
        var raising = await RaiseAsync(page);
        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        await page.ReceiveAsync(Self, ("navigation.anchor.position", """{"latitude":47.0009,"longitude":8}"""), Radius("40"));

        raise.SetResult(new(HttpStatusCode.Forbidden));
        await raising;

        await Assert.That(Messages(page)).IsEquivalentTo(["Raise failed: permission denied - check your SignalK login role."
            + " The anchor was replaced elsewhere meanwhile - check the new one and its radius"]);
    }

    [Test]
    public async Task An_Unanswered_Raise_Has_Its_Wait_Anew_After_An_Outage()
    {
        var (page, writes) = await AdjustAsync(new() { [Position] = NoAnswer });
        await using var _ = page;
        await PickAsync(page, 75);
        await ReceiveAndHandleAsync(page);
        await await RaiseAsync(page);
        page.Signalk.MarkConnectionClosed();
        page.Signalk.RaiseConnectionChanged();
        // The page follows once more when the values are too old, then no more.
        page.Time.Advance(TimeSpan.FromMinutes(1));
        await page.Until(() => !page.Cut.Markup.Contains("7.7"));
        page.Time.Advance(TimeSpan.FromMinutes(2));

        // The link is down: nobody knows what became of the anchor.
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(Messages(page)).Contains("The anchor is being raised - radius and position are not sent");

        // The first news after it need not be about the anchor.
        page.Signalk.MarkConnectionOpened();
        page.Signalk.RaiseConnectionChanged();
        await ReceiveAndHandleAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));

        await page.Until(() => Says(page, "Anchor raised"));
        await Assert.That(writes.Single()).Contains(Position);
        await Assert.That(Messages(page)).DoesNotContain(m => m.Contains("still anchored"));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Anchor_That_Goes_After_An_Unanswered_And_A_Refused_Raise_Was_Raised_By_Us(bool isSeenBetween)
    {
        int calls = 0;
        var (page, _) = await AdjustAsync(
            new() { [Position] = () => calls++ == 0 ? NoAnswer() : Status(HttpStatusCode.Forbidden) });
        await using var __ = page;
        await await RaiseAsync(page);
        await await RaiseAsync(page);
        if (isSeenBetween) await ReceiveAndHandleAsync(page);

        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));

        await page.Until(() => Says(page, "Anchor raised"));
        await page.Until(() => !HasPanel(page));
        await Assert.That(Messages(page)).DoesNotContain(m => m.Contains("another plotter"));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Raise_Is_Through_Though_A_New_Anchor_Follows_At_Once(bool isAnswered)
    {
        var raise = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await PageAsync(
            new() { [Position] = () => isAnswered ? raise.Task : NoAnswer() }, Boat, Pin, Radius("50"));
        await using var __ = page;
        var raising = await RaiseAsync(page);
        if (!isAnswered) await raising;

        await page.ReceiveAsync(Self, Boat);
        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"), Radius("null"));
        await page.ReceiveAsync(Self, ("navigation.anchor.position", """{"latitude":47.0009,"longitude":8}"""));
        raise.SetResult(Done());
        await raising;
        await page.ReceiveAsync(Self, Boat);

        await page.Until(() => HasPanel(page, "Set alarm radius"));
        await Assert.That(Messages(page)).Contains("Anchor raised");
    }

    [Test]
    public async Task A_Raise_Is_Sent_And_Answered_Though_The_Chart_Fails()
    {
        var (page, writes) = await PageAsync([], Boat, Pin, Radius("50"));
        await using var _ = page;
        page.Fail("SetAnchorRaising");

        await EndsAsync(await RaiseAsync(page));

        await Assert.That(writes.Single()).EndsWith(Position + """ {"value":null}""");
        await Assert.That(Messages(page)).Contains("Anchor raised");
    }

    // --- Drop ---

    [Test]
    public async Task Without_A_Fix_There_Is_No_Drop()
    {
        var (page, writes) = await PageAsync([]);
        await using var _ = page;

        await page.ClickAsync("Drop anchor (A)");

        await Assert.That(Messages(page)).Contains("No GPS fix - can't drop anchor");
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        await Assert.That(writes).IsEmpty();
    }

    /// <summary>No fix since a while: the last one is stale.</summary>
    private static void LoseFix(MapPageFixture page) =>
        page.Time.Advance(InstrumentFreshness.PositionStaleAfter + TimeSpan.FromSeconds(1));

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task On_A_Stale_Fix_There_Is_No_Drop(bool isPanelOpen)
    {
        var (page, writes) = await PageAsync([], Boat);
        await using var _ = page;
        if (isPanelOpen) await OpenDropPanelAsync(page);
        LoseFix(page);

        if (isPanelOpen) await PressAsync(page, ".anchor-edit-drop");
        else await page.ClickAsync("Drop anchor (A)");

        await Assert.That(Messages(page)).Contains("No GPS fix - can't drop anchor");
        await Assert.That(HasPanel(page)).IsEqualTo(isPanelOpen);
        await Assert.That(writes).IsEmpty();
    }

    [Test]
    public async Task On_A_Stale_Fix_The_Radius_Can_Be_Set_And_The_Anchor_Raised()
    {
        var (page, writes) = await AdjustAsync([]);
        await using var _ = page;
        LoseFix(page);

        await PickAsync(page, 75);
        await PressAsync(page, ".anchor-edit-set");
        await await RaiseAsync(page);

        await Assert.That(writes).Count().IsEqualTo(2);
        await Assert.That(writes[0]).EndsWith(MaxRadius + """ {"value":75}""");
        await Assert.That(writes[1]).EndsWith(Position + """ {"value":null}""");
    }

    [Test]
    [Arguments(HttpStatusCode.OK)]
    [Arguments(HttpStatusCode.Forbidden)]
    public async Task A_Drop_That_Is_Down_Asks_For_The_Radius_And_Stops_The_Course(HttpStatusCode stopAnswer)
    {
        var (page, writes) = await PageAsync(new() { ["navigation/course"] = () => Status(stopAnswer) }, Boat, Course);
        await using var _ = page;
        await OpenDropPanelAsync(page);

        await PressAsync(page, ".anchor-edit-drop");

        await Assert.That(Messages(page)).Contains("Anchor dropped - back down, then tap Auto or pick a radius");
        await Assert.That(writes.Select(w => w.Split(' ')[0])).IsEquivalentTo(["PUT", "POST", "DELETE"]);
        await Assert.That(page.Toasts.Active.Any(t => t.Message.StartsWith("Stop course failed: ")
            && t.Message.EndsWith(" - still navigating"))).IsEqualTo(stopAnswer != HttpStatusCode.OK);
        // Step 2 of the drop is not to be skipped: no way to close it.
        await Assert.That(HasPanel(page, "Set alarm radius")).IsTrue();
        await Assert.That(page.Cut.FindAll($"{Panel} button").Select(b => b.TextContent.Trim())).DoesNotContain("Close");
    }

    [Test]
    public async Task A_Refused_Drop_Says_Why_And_Can_Be_Tried_Again()
    {
        var (page, writes) = await PageAsync(new() { [Drop] = () => Status(HttpStatusCode.NotFound) }, Boat, Course);
        await using var _ = page;
        await OpenDropPanelAsync(page);

        await PressAsync(page, ".anchor-edit-drop");
        await Assert.That(Messages(page)).Contains(m => m.StartsWith("Drop failed: anchor plugin v2.0.0+ required"));
        await Assert.That(writes).DoesNotContain(w => w.StartsWith("DELETE"));

        await PressAsync(page, ".anchor-edit-drop");
        await Assert.That(writes.Count(w => w.StartsWith("POST"))).IsEqualTo(2);
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_Closes_The_Drop_Panel()
    {
        var (page, writes) = await PageAsync([], Boat);
        await using var _ = page;
        await OpenDropPanelAsync(page);

        await page.ReceiveAsync(Self, Pin, Radius("40"));

        await page.Until(() => !HasPanel(page));
        await Assert.That(Messages(page)).Contains("An anchor is down already, dropped elsewhere - panel closed");
        await Assert.That(writes).IsEmpty();
    }

    [Test]
    public async Task An_Anchor_Dropped_Elsewhere_Turns_The_Drop_Panel_Into_Its_Radius()
    {
        var (page, writes) = await PageAsync([], Boat);
        await using var _ = page;
        await OpenDropPanelAsync(page);

        await page.ReceiveAsync(Self, Pin);

        await page.Until(() => HasPanel(page, "Set alarm radius"));
        await Assert.That(writes).IsEmpty();
    }

    [Test]
    public async Task A_Tap_While_The_Drop_Waits_For_Its_Position_Offers_The_Radius_With_A_Way_Out()
    {
        var (page, writes) = await PageAsync([], Boat);
        await using var _ = page;
        await OpenDropPanelAsync(page);
        await PressAsync(page, ".anchor-edit-drop");

        await page.ClickAsync(Dropping, ".map-controls");

        await Assert.That(Messages(page)).Contains("Anchor drop sent - waiting for its position from the server");
        await Assert.That(writes.Count(w => w.StartsWith("POST"))).IsEqualTo(1);
        await page.ClickAsync("Close", Panel);
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        // The panel comes back with the pin, as a reminder.
        await page.ReceiveAsync(Self, Pin);
        await page.Until(() => HasPanel(page, "Set alarm radius"));
    }

    [Test]
    public async Task A_Tap_While_The_Drop_Is_Asked_For_Sends_No_Second_One()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await PageAsync(new() { [Drop] = () => answer.Task }, Boat);
        await using var _ = page;
        await OpenDropPanelAsync(page);
        var dropping = PressAsync(page, ".anchor-edit-drop");

        await page.ClickAsync(Dropping, ".map-controls");

        await Assert.That(Messages(page)).Contains("Anchor drop already in progress");
        answer.SetResult(Done());
        await dropping;
        await Assert.That(writes.Count(w => w.StartsWith("POST"))).IsEqualTo(1);
    }

    [Test]
    public async Task An_Accepted_Drop_That_Never_Arrives_Closes_The_Panel_And_Warns()
    {
        var (page, _) = await PageAsync([], Boat);
        await using var __ = page;
        await OpenDropPanelAsync(page);
        await PressAsync(page, ".anchor-edit-drop");
        await Assert.That(HasPanel(page, "Set alarm radius")).IsTrue();

        // Timers run on the page's thread, as in the browser.
        await page.Cut.InvokeAsync(() =>
        {
            for (int i = 0; i < AnchorDropFlow.LinkSeconds; i++) page.Time.Advance(TimeSpan.FromSeconds(1));
        });

        await page.Until(() => !HasPanel(page));
        await Assert.That(Messages(page)).Contains(AnchorDropFlow.NotConfirmed);
        await Assert.That(Messages(page)).DoesNotContain(m => m.Contains("raised"));
    }

    [Test]
    public async Task A_Drop_Answered_During_An_Edit_Asks_For_The_Radius_After_It()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await PageAsync(new() { [Drop] = () => answer.Task }, Boat);
        await using var __ = page;
        await OpenDropPanelAsync(page);
        var dropping = PressAsync(page, ".anchor-edit-drop");
        await StartEditAsync(page);

        answer.SetResult(Done());
        await dropping;
        await ReceiveAndHandleAsync(page, Pin);

        await Assert.That(HasPanel(page)).IsFalse();
        await EndEditAsync(page);
        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => HasPanel(page, "Set alarm radius"));
    }

    [Test]
    public async Task A_Radius_May_Follow_The_Drop_At_Once_Unless_One_Came_From_Elsewhere()
    {
        var (page, writes) = await PageAsync(new() { [MaxRadius] = () => Status(HttpStatusCode.BadGateway) }, Boat);
        await using var _ = page;
        await OpenDropPanelAsync(page);
        await PressAsync(page, ".anchor-edit-drop");
        await PickAsync(page, 75);

        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":75}""");
        int sent = writes.Count;
        await page.ReceiveAsync(Self, Radius("40"));
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes).Count().IsEqualTo(sent);
        await Assert.That(HasPanel(page)).IsFalse();
        await Assert.That(Messages(page)).Contains("Alarm radius was set elsewhere - panel closed");
    }

    [Test]
    public async Task A_Radius_Does_Not_Wait_For_The_Course_To_Be_Cleared()
    {
        var cleared = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await PageAsync(new() { ["navigation/course"] = () => cleared.Task }, Boat, Course);
        await using var _ = page;
        await OpenDropPanelAsync(page);
        var dropping = PressAsync(page, ".anchor-edit-drop");
        await page.Until(() => writes.Count > 0 && writes[^1].StartsWith("DELETE"));

        await PickAsync(page, 75);
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":75}""");
        await Assert.That(HasPanel(page)).IsFalse();
        cleared.SetResult(Done());
        await dropping;
    }

    [Test]
    public async Task A_Drop_Survives_A_Reconnect_While_Its_Position_Is_Due()
    {
        var (page, writes) = await PageAsync([], Boat);
        await using var _ = page;
        await OpenDropPanelAsync(page);
        await PressAsync(page, ".anchor-edit-drop");

        page.Signalk.MarkConnectionClosed();
        page.Signalk.MarkConnectionOpened();
        await page.ReceiveAsync(Self, Boat);
        await Assert.That(HasPanel(page, "Set alarm radius")).IsTrue();
        await page.ReceiveAsync(Self, Pin);
        await page.Until(() => page.Cut.FindAll(".anchor-panel.anchor-incomplete").Count == 1);
        await PickAsync(page, 30);
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":30}""");
        await page.ReceiveAsync(Self, Radius("30"));
        await page.Until(() => !HasPanel(page) && page.Cut.FindAll(".anchor-panel.anchor-incomplete").Count == 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Dropped_Anchor_Moved_After_It_Arrived_Is_Armed_Only_When_The_Move_Is_Ours(bool isOurs)
    {
        bool isRefused = isOurs;
        var (page, writes) = await PageAsync(
            new() { [MaxRadius] = () => isRefused ? Status(HttpStatusCode.Forbidden) : Task.FromResult(Done()) }, Boat);
        await using var _ = page;
        await OpenDropPanelAsync(page);
        await PressAsync(page, ".anchor-edit-drop");
        await page.ReceiveAsync(Self, Pin);
        await page.Until(() => page.Cut.FindAll($"{Panel} .anchor-edit-move").Count == 1);
        await PickAsync(page, 75);
        if (isOurs)
        {
            await DragAsync(page);
            await PressAsync(page, ".anchor-edit-set");
        }
        int sent = writes.Count;

        await ReceiveAndHandleAsync(page, Moved);
        isRefused = false;
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes).Count().IsEqualTo(isOurs ? sent + 1 : sent);
        await Assert.That(Says(page, "Anchor was moved elsewhere - panel closed")).IsEqualTo(!isOurs);
    }

    // --- Set, first radius ---

    [Test]
    public async Task A_Radius_Is_Written_Once_And_Closes_The_Panel()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await FirstArmAsync(new() { [MaxRadius] = () => answer.Task });
        await using var _ = page;
        await PickAsync(page, 75);

        // Both taps are in before the panel shows that it is busy.
        var set = page.Cut.Find($"{Panel} .anchor-edit-set");
        var taps = page.Cut.InvokeAsync(() => Task.WhenAll(set.ClickAsync(new()), set.ClickAsync(new())));
        await page.Until(() => page.Cut.Find($"{Panel} .anchor-edit-set").TextContent.Trim() == "Setting...");
        answer.SetResult(Done());
        await taps;

        await Assert.That(writes.Single()).EndsWith(MaxRadius + """ {"value":75}""");
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_Closes_The_Panel_Of_Its_First_Radius()
    {
        var (page, writes) = await FirstArmAsync([]);
        await using var _ = page;

        await page.ReceiveAsync(Self, Radius("40"));

        await page.Until(() => !HasPanel(page));
        await Assert.That(Messages(page)).Contains("Alarm radius was set elsewhere - panel closed");
        await Assert.That(writes).IsEmpty();
    }

    [Test]
    public async Task An_Anchor_Raised_Elsewhere_While_Its_Radius_Is_Written_Closes_The_Panel()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await FirstArmAsync(new() { [MaxRadius] = () => answer.Task });
        await using var __ = page;
        await PickAsync(page, 75);
        var setting = PressAsync(page, ".anchor-edit-set");

        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        await page.Until(() => !HasPanel(page));
        answer.SetResult(Done());
        await setting;

        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        await Assert.That(Messages(page)).Contains(RaisedElsewhere);
    }

    [Test]
    public async Task A_Set_That_Comes_After_Its_Panel_Closed_Sends_Nothing()
    {
        var (page, writes) = await FirstArmAsync([]);
        await using var _ = page;
        var set = page.Cut.FindComponent<AnchorEditPanel>().Instance.OnSetRadius;
        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        await page.Until(() => !HasPanel(page));

        await page.Cut.InvokeAsync(() => set.InvokeAsync(new(75, FromAuto: false)));

        await Assert.That(writes).IsEmpty();
        await Assert.That(Messages(page)).Contains(RaisedElsewhere);
    }

    [Test]
    public async Task A_Closed_Panel_Stays_Closed_For_Its_Pin_And_Returns_For_Another()
    {
        var (page, _) = await FirstArmAsync([]);
        await using var __ = page;

        await page.ClickAsync("Close", Panel);
        await ReceiveAndHandleAsync(page);
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        // The button and the card still say that no alarm is set; the card
        // is the way back to the radius.
        await Assert.That(page.Cut.Find(".map-container").GetAttribute("data-anchor-state")).IsEqualTo("incomplete");
        await Assert.That(page.Cut.Find(".ctrl-btn-warn").TextContent).Contains("Not armed");
        await page.ClickElementAsync(".anchor-panel.anchor-incomplete");
        await Assert.That(HasPanel(page, "Set alarm radius")).IsTrue();
        await page.ClickAsync("Close", Panel);

        await page.ReceiveAsync(Self, ("navigation.anchor.position", """{"latitude":47.0012,"longitude":8}"""));
        await page.Until(() => HasPanel(page, "Set alarm radius"));
    }

    [Test]
    public async Task A_Radius_Written_While_An_Edit_Replaced_Its_Panel_Closes_The_Next_One_Without_A_Warning()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await FirstArmAsync(new() { [MaxRadius] = () => answer.Task });
        await using var _ = page;
        await PickAsync(page, 75);
        var setting = PressAsync(page, ".anchor-edit-set");
        await StartEditAsync(page);
        await Assert.That(HasPanel(page)).IsFalse();
        await EndEditAsync(page);
        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => HasPanel(page, "Set alarm radius"));
        await Assert.That(page.Cut.Find($"{Panel} .anchor-edit-set").HasAttribute("disabled")).IsTrue();

        answer.SetResult(Done());
        await setting;
        await Assert.That(HasPanel(page)).IsTrue();
        await page.ReceiveAsync(Self, Radius("75"));

        await page.Until(() => !HasPanel(page));
        await Assert.That(writes).Count().IsEqualTo(1);
        await Assert.That(Messages(page)).DoesNotContain(m => m.Contains("elsewhere"));
    }

    [Test]
    [Arguments(".anchor-edit-drop", Drop)]
    [Arguments(".anchor-edit-set", MaxRadius)]
    public async Task An_Answer_After_The_Helm_Left_The_Chart_Ends_The_Command(string button, string path)
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var answers = new Dictionary<string, Func<Task<HttpResponseMessage>>> { [path] = () => answer.Task };
        bool isDrop = path == Drop;
        var (page, writes) = isDrop ? await PageAsync(answers, Boat, Course) : await FirstArmAsync(answers);
        await using var _ = page;
        if (isDrop) await OpenDropPanelAsync(page);
        else await PickAsync(page, 75);
        var command = PressAsync(page, button);

        await page.LeaveAsync();
        answer.SetResult(Done());
        await command;

        if (isDrop) await Assert.That(writes[^1]).StartsWith("DELETE");
        else await Assert.That(writes.Single()).EndsWith(MaxRadius + """ {"value":75}""");
    }

    [Test]
    public async Task A_Drop_Still_Out_When_The_Helm_Left_The_Chart_Is_Not_Sent_Again_On_Return()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await PageAsync(new() { [Drop] = () => answer.Task }, Boat);
        await using var _ = page;
        await OpenDropPanelAsync(page);
        var dropping = PressAsync(page, ".anchor-edit-drop");
        await page.LeaveAsync();
        await page.RenderAsync();

        await page.ClickAsync(Dropping, ".map-controls");
        await Assert.That(Messages(page)).Contains("Anchor drop already in progress");
        await Assert.That(HasPanel(page)).IsFalse();

        answer.SetResult(Done());
        await dropping;
        await Assert.That(Messages(page)).Contains(m => m.StartsWith("Anchor dropped - back down"));
        await page.ClickAsync(Dropping, ".map-controls");
        await Assert.That(HasPanel(page, "Set alarm radius")).IsTrue();
        await page.ReceiveAsync(Self, Pin, Radius("null"));
        await page.Until(() => page.Cut.FindAll(".anchor-panel.anchor-incomplete").Count == 1);
        await Assert.That(writes.Count(w => w.StartsWith("POST"))).IsEqualTo(1);
    }

    // --- Set, armed anchor ---

    [Test]
    public async Task A_Radius_Changed_Elsewhere_Is_Said_While_The_Panel_Is_Open()
    {
        var (page, _) = await AdjustAsync([]);
        await using var __ = page;

        await page.ReceiveAsync(Self, Radius("80"));

        await page.Until(() => Says(page, "Alarm radius changed elsewhere to 80 m"));
        await Assert.That(HasPanel(page)).IsTrue();
    }

    [Test]
    public async Task A_Move_Alone_Sends_The_Radius_The_Anchor_Has_Also_One_Changed_Elsewhere_Meanwhile()
    {
        var (page, writes) = await AdjustAsync([], "60.25");
        await using var _ = page;
        await DragAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":60.25}""");

        await OpenAdjustAsync(page);
        await DragAsync(page, 47.0009);
        await page.ReceiveAsync(Self, Radius("62.25"));
        await page.Until(() => page.Cut.Find(Panel + " [aria-checked=true]").TextContent.Contains("62"));
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":62.25}""");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_First_Change_After_Our_Own_Radius_Is_Not_From_Elsewhere_But_The_Next_One_Is(bool isAnswered)
    {
        var (page, _) = await AdjustAsync(new() { [MaxRadius] = isAnswered ? () => Task.FromResult(Done()) : NoAnswer });
        await using var __ = page;
        await PickAsync(page, 75);
        await PressAsync(page, ".anchor-edit-set");
        // Without an answer the panel stays, to try again.
        await Assert.That(HasPanel(page)).IsEqualTo(!isAnswered);
        if (!isAnswered) await page.ClickAsync("Close", Panel);
        await OpenAdjustAsync(page);

        await ReceiveAndHandleAsync(page, Radius("75"));
        await Assert.That(Messages(page)).DoesNotContain(m => m.Contains("changed elsewhere"));
        await page.ReceiveAsync(Self, Radius("50"));
        await page.Until(() => Says(page, "Alarm radius changed elsewhere to 50 m"));
        await page.ReceiveAsync(Self, Radius("75"));

        await page.Until(() => Says(page, "Alarm radius changed elsewhere to 75 m"));
    }

    /// <summary>What the panel starts on, as its chip reads.</summary>
    private static string Picked(MapPageFixture page) =>
        page.Cut.Find($"{Panel} .anchor-edit-chips [aria-checked=true]").TextContent.Trim();

    private static Task PickAutoAsync(MapPageFixture page) => page.ClickElementAsync($"{Panel} .anchor-edit-auto");

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task After_Set_On_Auto_The_Panel_Starts_On_A_Radius_Set_Elsewhere_Since(bool isPanelOpen)
    {
        var (page, writes) = await AdjustAsync([]);
        await using var _ = page;
        await PickAutoAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await ReceiveAndHandleAsync(page, Radius("20"));

        if (isPanelOpen) await OpenAdjustAsync(page);
        await page.ReceiveAsync(Self, Radius("80"));
        await page.Until(() => page.Cut.Find(".anchor-panel-tappable").TextContent.Contains("80"));
        if (!isPanelOpen) await OpenAdjustAsync(page);

        await page.Until(() => Picked(page).StartsWith("80"));
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(writes[^1]).EndsWith(MaxRadius + """ {"value":80}""");
    }

    [Test]
    public async Task After_A_Lost_Set_On_Auto_The_Panel_Starts_On_A_Radius_Set_Elsewhere_Since()
    {
        var (page, _) = await AdjustAsync(new() { [MaxRadius] = NoAnswer });
        await using var __ = page;
        await PickAutoAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await page.ClickAsync("Close", Panel);
        await ReceiveAndHandleAsync(page, Radius("80"));

        await OpenAdjustAsync(page);

        await Assert.That(Picked(page)).StartsWith("80");
    }

    [Test]
    public async Task After_Set_On_Auto_The_Panel_Starts_On_Auto_Also_Before_The_Radius_Arrives()
    {
        var (page, _) = await AdjustAsync([]);
        await using var __ = page;
        await PickAutoAsync(page);
        await PressAsync(page, ".anchor-edit-set");

        await OpenAdjustAsync(page);
        await Assert.That(Picked(page)).StartsWith("Auto");
        await page.ClickAsync("Close", Panel);
        await ReceiveAndHandleAsync(page, Radius("20"));

        await OpenAdjustAsync(page);
        await Assert.That(Picked(page)).StartsWith("Auto");
    }

    [Test]
    public async Task A_Radius_Picked_After_Auto_Is_Kept_Also_When_Its_Answer_Was_Lost()
    {
        bool isLost = false;
        var (page, _) = await AdjustAsync(new() { [MaxRadius] = () => isLost ? NoAnswer() : Task.FromResult(Done()) });
        await using var __ = page;
        await PickAutoAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await ReceiveAndHandleAsync(page, Radius("20"));
        isLost = true;
        await OpenAdjustAsync(page);
        await PickAsync(page, 75);
        await PressAsync(page, ".anchor-edit-set");
        await page.ClickAsync("Close", Panel);
        await page.ReceiveAsync(Self, Radius("75"));
        await page.Until(() => page.Cut.Find(".anchor-panel-tappable").TextContent.Contains("75"));

        await OpenAdjustAsync(page);

        await Assert.That(Picked(page)).StartsWith("75");
    }

    [Test]
    public async Task A_Radius_Answered_After_Its_Anchor_Is_Gone_Is_Not_Ours_On_The_Next_One()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await AdjustAsync(new() { [MaxRadius] = () => answer.Task });
        await using var __ = page;
        await PickAsync(page, 75);
        var setting = PressAsync(page, ".anchor-edit-set");
        await ReceiveAndHandleAsync(page, ("navigation.anchor.position", "null"), Radius("null"));
        answer.SetResult(Done());
        await setting;

        await page.ReceiveAsync(Self, Pin, Radius("50"));
        await page.Until(() => page.Cut.FindAll(".anchor-panel-tappable").Count == 1);
        await OpenAdjustAsync(page);
        await page.ReceiveAsync(Self, Radius("75"));

        await page.Until(() => Says(page, "Alarm radius changed elsewhere to 75 m"));
    }

    [Test]
    public async Task A_Radius_Cleared_Elsewhere_Closes_The_Panel_And_Asks_For_A_New_One()
    {
        var (page, _) = await AdjustAsync([]);
        await using var __ = page;
        await PickAsync(page, 75);

        await page.ReceiveAsync(Self, Radius("null"));

        await page.Until(() => Says(page, "Alarm radius was cleared elsewhere - panel closed"));
        await page.Until(() => HasPanel(page, "Set alarm radius"));
        // A new panel: the pick of the one before is gone.
        await page.Until(() => page.Cut.Find($"{Panel} .anchor-edit-auto").GetAttribute("aria-checked") == "true");
    }

    // --- Move ---

    private static readonly (string, string) Moved = ("navigation.anchor.position", """{"latitude":47.0005,"longitude":8}""");

    private static async Task DragAsync(MapPageFixture page, double lat = 47.0005)
    {
        await PressAsync(page, ".anchor-edit-move");
        page.DragAnchorTo(lat, 8);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Move_Is_Sent_Before_The_Radius(bool isArmed)
    {
        var (page, writes) = isArmed ? await AdjustAsync([]) : await FirstArmAsync([]);
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);

        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes).Count().IsEqualTo(2);
        await Assert.That(writes[0]).EndsWith(Position + """ {"value":{"latitude":47.0005,"longitude":8}}""");
        await Assert.That(writes[1]).EndsWith(MaxRadius + """ {"value":75}""");
        await Assert.That(Messages(page)).Contains("Anchor moved");
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        await page.Until(() => page.LastCall(Handle) is [false]);
    }

    [Test]
    [Arguments(47.0001 + 0.000004)]     // less than half a metre
    [Arguments(double.NaN)]
    public async Task A_Drag_To_The_Same_Or_No_Position_Is_No_Move_And_The_Radius_Is_Set(double latitude)
    {
        var (page, writes) = await AdjustAsync([]);
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page, latitude);

        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes.Single()).EndsWith(MaxRadius + """ {"value":75}""");
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        await page.Until(() => page.LastCall(Handle) is [false]);
    }

    [Test]
    public async Task A_Move_Answered_After_The_Anchor_Was_Raised_Elsewhere_Sets_No_Radius()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await FirstArmAsync(new() { [Position] = () => answer.Task });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        var setting = PressAsync(page, ".anchor-edit-set");
        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        await page.Until(() => !HasPanel(page));

        answer.SetResult(Done());
        await setting;

        await Assert.That(writes.Single()).Contains(Position);
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        await Assert.That(Messages(page)).Contains(RaisedElsewhere);
        // The handle goes with its anchor.
        await page.Until(() => page.LastCall("ClearAnchor") is not null);
    }

    [Test]
    [Arguments(Position, HttpStatusCode.Forbidden)]
    [Arguments(MaxRadius, HttpStatusCode.Forbidden)]
    [Arguments(MaxRadius, HttpStatusCode.OK)]
    public async Task A_Set_Whose_Panel_An_Edit_Closed_Says_That_The_Anchor_Is_Gone(string path, HttpStatusCode status)
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, _) = await AdjustAsync(new() { [path] = () => answer.Task });
        await using var __ = page;
        await PickAsync(page, 75);
        if (path == Position) await DragAsync(page);
        var setting = PressAsync(page, ".anchor-edit-set");
        await StartEditAsync(page);

        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        answer.SetResult(new(status));
        await setting;

        await Assert.That(Messages(page)).IsEquivalentTo([RaisedElsewhere]);
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_After_Ours_Was_Raised_During_Our_Move_Keeps_Its_Radius()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await AdjustAsync(new() { [Position] = () => answer.Task });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        var setting = PressAsync(page, ".anchor-edit-set");

        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        await page.ReceiveAsync(Self, ("navigation.anchor.position", """{"latitude":47.0009,"longitude":8}"""), Radius("40"));
        answer.SetResult(Done());
        await setting;

        await Assert.That(writes.Single()).Contains(Position);
        await Assert.That(Messages(page)).IsEquivalentTo([RaisedElsewhere]);
    }

    [Test]
    public async Task A_Refused_Move_Sends_No_Radius_And_Keeps_The_Drag()
    {
        var (page, writes) = await FirstArmAsync(new() { [Position] = () => Status(HttpStatusCode.Forbidden) });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);

        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(Messages(page)).Contains("Move anchor failed: permission denied - check your SignalK login role");
        await Assert.That(writes).DoesNotContain(w => w.Contains(MaxRadius));
        await Assert.That(page.Cut.Find($"{Panel} .anchor-edit-move").TextContent.Trim()).IsEqualTo("Moving");
        await Assert.That(page.LastCall(Handle)!).IsEquivalentTo(new object?[] { true });
    }

    [Test]
    public async Task A_Drag_That_Cannot_Be_Read_Sends_Nothing()
    {
        var (page, writes) = await FirstArmAsync([]);
        await using var _ = page;
        await PickAsync(page, 75);
        await PressAsync(page, ".anchor-edit-move");
        page.FailAnchorDrag();

        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes).IsEmpty();
        await Assert.That(HasPanel(page, "Drag the pin")).IsTrue();
    }

    [Test]
    public async Task A_Radius_Refused_After_Its_Move_Is_Set_By_A_Second_Try()
    {
        bool isRefused = true;
        var (page, writes) = await FirstArmAsync(
            new() { [MaxRadius] = () => isRefused ? Status(HttpStatusCode.Forbidden) : Task.FromResult(Done()) });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(Messages(page)).Contains(
            "Anchor moved, but the alarm radius is NOT set - Set radius failed: permission denied - check your SignalK login role");

        // The move has arrived: the pin is another one, but ours.
        await ReceiveAndHandleAsync(page, Moved);
        isRefused = false;
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes.Count(w => w.Contains(Position))).IsEqualTo(1);
        await Assert.That(writes.Count(w => w.Contains(MaxRadius))).IsEqualTo(2);
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        await Assert.That(Messages(page)).DoesNotContain(m => m.Contains("elsewhere"));
    }

    [Test]
    public async Task A_Move_Without_An_Answer_That_Arrives_Is_Ours()
    {
        var (page, writes) = await FirstArmAsync(new() { [Position] = NoAnswer });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await Assert.That(Messages(page)).Contains(m => m.StartsWith("Move anchor failed: "));

        await ReceiveAndHandleAsync(page, Moved);
        await PressAsync(page, ".anchor-edit-set");

        // Dragged to where the anchor now is, there is nothing left to move.
        await Assert.That(writes.Count(w => w.Contains(Position))).IsEqualTo(1);
        await Assert.That(writes[^1]).Contains(MaxRadius);
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
    }

    [Test]
    public async Task A_Move_Without_An_Answer_Is_Ours_Also_In_The_Panel_After_An_Edit()
    {
        var (page, writes) = await FirstArmAsync(new() { [Position] = NoAnswer });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await StartEditAsync(page);
        await EndEditAsync(page);
        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => HasPanel(page, "Set alarm radius"));

        await ReceiveAndHandleAsync(page, Moved);
        await PickAsync(page, 75);
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes[^1]).Contains(MaxRadius);
        await Assert.That(Messages(page)).DoesNotContain(m => m.Contains("elsewhere"));
    }

    [Test]
    public async Task A_Late_Move_Does_Not_Arm_An_Anchor_Dropped_Elsewhere_Meanwhile()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await FirstArmAsync(new() { [Position] = () => answer.Task });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        var setting = PressAsync(page, ".anchor-edit-set");
        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        await page.Until(() => !HasPanel(page));
        await page.ReceiveAsync(Self, ("navigation.anchor.position", """{"latitude":47.0009,"longitude":8}"""));
        await page.Until(() => HasPanel(page, "Set alarm radius"));

        answer.SetResult(Done());
        await setting;

        await Assert.That(writes.Single()).Contains(Position);
        await Assert.That(HasPanel(page, "Set alarm radius")).IsTrue();
    }

    [Test]
    public async Task Where_We_Moved_An_Anchor_That_Is_Gone_Is_Elsewhere_For_The_Next_One()
    {
        var (page, writes) = await FirstArmAsync(new() { [Position] = NoAnswer });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        await PressAsync(page, ".anchor-edit-set");
        await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
        await page.Until(() => !HasPanel(page));
        await page.ReceiveAsync(Self, ("navigation.anchor.position", """{"latitude":47.0009,"longitude":8}"""));
        await page.Until(() => HasPanel(page, "Set alarm radius"));
        await PickAsync(page, 75);

        await ReceiveAndHandleAsync(page, Moved);
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(Messages(page)).Contains("Anchor was moved elsewhere - panel closed");
        await Assert.That(writes).DoesNotContain(w => w.Contains(MaxRadius));
    }

    [Test]
    public async Task An_Anchor_Moved_Elsewhere_Is_Neither_Moved_Nor_Armed()
    {
        var (page, writes) = await FirstArmAsync([]);
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);

        await ReceiveAndHandleAsync(page, ("navigation.anchor.position", """{"latitude":47.0009,"longitude":8}"""));
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(Messages(page)).Contains("Anchor was moved elsewhere - panel closed");
        await Assert.That(writes).IsEmpty();
        await page.Until(() => page.LastCall(Handle) is [false]);
        // The anchor still has no radius.
        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => HasPanel(page, "Set alarm radius"));
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_During_Our_Move_Keeps_That_Radius()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await FirstArmAsync(new() { [Position] = () => answer.Task });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        var setting = PressAsync(page, ".anchor-edit-set");
        await page.ReceiveAsync(Self, Radius("40"));

        answer.SetResult(Done());
        await setting;

        await Assert.That(Messages(page)).Contains("Anchor moved; alarm radius was set elsewhere - panel closed");
        await Assert.That(writes).DoesNotContain(w => w.Contains(MaxRadius));
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
    }

    [Test]
    [Arguments("navigation.anchor.position", false, RaisedElsewhere)]
    [Arguments("navigation.anchor.position", true, RaisedElsewhere)]
    [Arguments("navigation.anchor.maxRadius", false, "Anchor moved; alarm radius was cleared elsewhere - panel closed")]
    [Arguments("navigation.anchor.maxRadius", true, "Anchor moved; alarm radius was cleared elsewhere - panel closed")]
    public async Task A_Watch_That_Ended_Elsewhere_During_Our_Move_Gets_No_Radius(string cleared, bool isEditOpen, string message)
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var (page, writes) = await AdjustAsync(new() { [Position] = () => answer.Task });
        await using var _ = page;
        await PickAsync(page, 75);
        await DragAsync(page);
        var setting = PressAsync(page, ".anchor-edit-set");
        if (isEditOpen) await StartEditAsync(page);
        await ReceiveAndHandleAsync(page, (cleared, "null"));

        answer.SetResult(Done());
        await setting;

        await Assert.That(writes.Single()).Contains(Position);
        await Assert.That(Messages(page)).Contains(message);
        if (cleared == Pin.Item1) await Assert.That(Messages(page)).DoesNotContain("Anchor moved");
        await Assert.That(page.Cut.FindAll(Panel)).IsEmpty();
        if (isEditOpen) await EndEditAsync(page);
        if (cleared == Pin.Item1) return;
        // The anchor is still down, without a radius.
        await page.ReceiveAsync(Self, Boat);
        await page.Until(() => HasPanel(page, "Set alarm radius"));
    }

    [Test]
    public async Task A_Move_Tap_That_Comes_After_Its_Panel_Closed_Shows_No_Handle()
    {
        var (page, _) = await AdjustAsync([]);
        await using var __ = page;
        var move = page.Cut.FindComponent<AnchorEditPanel>().Instance.OnToggleMove;
        await page.ClickAsync("Close", Panel);

        await page.Cut.InvokeAsync(() => move.InvokeAsync(true));

        await Assert.That(page.LastCall(Handle) is [true]).IsFalse();
    }

    [Test]
    [Arguments("Moving")]
    [Arguments("Close")]
    [Arguments("Adjust")]
    [Arguments("Edit")]
    public async Task A_Drag_That_Is_Given_Up_Puts_The_Pin_Back(string wayOut)
    {
        var (page, writes) = await AdjustAsync([]);
        await using var _ = page;
        await DragAsync(page);

        await (wayOut switch
        {
            "Adjust" => OpenAdjustAsync(page),
            "Edit" => StartEditAsync(page),
            _ => page.ClickAsync(wayOut, Panel),
        });

        await page.Until(() => page.LastCall(Handle) is [false]
            && page.LastCall("SetAnchorPosition") is [47.0001, 8.0]);
        await Assert.That(writes).IsEmpty();
    }

    /// <summary>Drags the pin on the chart itself, <paramref name="dx"/>
    /// pixels to the right.</summary>
    private static Task DragOnChartAsync(MapPageFixture page, double dx) => page.Cut.InvokeAsync(() =>
    {
        // The handle is on the chart from the next frame on.
        page.Bridge.Frame();
        var camera = page.Session.Host!.Camera;
        var pin = camera.WorldToScreen(Projection.ToWorld(47.0001, 8));
        page.Bridge.Pointer(PointerEventType.Down, 7, pin.X, pin.Y);
        page.Bridge.Pointer(PointerEventType.Move, 7, pin.X + dx / 2, pin.Y, atMs: 4);
        page.Bridge.Pointer(PointerEventType.Move, 7, pin.X + dx, pin.Y, atMs: 8);
        page.Bridge.Pointer(PointerEventType.Up, 7, pin.X + dx, pin.Y, buttons: 0, atMs: 12);
        page.Bridge.Frame();
    });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_Armed_Anchor_Moved_Elsewhere_During_Our_Drag_Is_Not_Put_Back(bool isMovedElsewhere)
    {
        var (page, writes) = await AdjustAsync([]);
        await using var _ = page;
        await PickAsync(page, 75);
        await PressAsync(page, ".anchor-edit-move");
        await DragOnChartAsync(page, 60);

        if (isMovedElsewhere) await ReceiveAndHandleAsync(page, Moved);
        await PressAsync(page, ".anchor-edit-set");

        // Without the other's move the drag is sent.
        await Assert.That(writes.Count(w => w.Contains(Position))).IsEqualTo(isMovedElsewhere ? 0 : 1);
        await Assert.That(writes.Count(w => w.Contains(MaxRadius))).IsEqualTo(1);
        await Assert.That(HasPanel(page)).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Auto_Set_With_A_Dragged_Pin_Keeps_The_Boat_In_The_Circle(bool isSeen)
    {
        var (page, writes) = await AdjustAsync([]);
        await using var _ = page;
        await PickAutoAsync(page);
        await Assert.That(Picked(page)).IsEqualTo("Auto:\u00a020m");
        await PressAsync(page, ".anchor-edit-move");
        await DragOnChartAsync(page, 60);

        // The chip follows with the next data; Set does not wait for it.
        if (isSeen)
        {
            await page.ReceiveAsync(Self, Boat);
            await page.Until(() => Picked(page) != "Auto:\u00a020m");
        }
        string shown = Picked(page);
        await PressAsync(page, ".anchor-edit-set");

        var pin = JsonNode.Parse(writes[0].Split(' ', 3)[2])!["value"]!;
        double radius = JsonNode.Parse(writes[1].Split(' ', 3)[2])!["value"]!.GetValue<double>();
        double distance = GeoMath.HaversineMeters(47, 8, (double)pin["latitude"]!, (double)pin["longitude"]!);
        await Assert.That(distance).IsGreaterThan(20);
        await Assert.That(radius).IsBetween(distance + page.Settings.AnchorAutoRadiusSafetyMargin,
            distance + page.Settings.AnchorAutoRadiusSafetyMargin + AnchorRadiusHeuristic.AutoStepMeters);
        if (isSeen) await Assert.That(shown).IsEqualTo($"Auto:\u00a0{radius}m");
    }

    [Test]
    public async Task Auto_Without_A_Radius_For_The_Dragged_Pin_Sends_Nothing()
    {
        var (page, writes) = await AdjustAsync([]);
        await using var _ = page;
        await PickAutoAsync(page);
        await PressAsync(page, ".anchor-edit-move");
        LoseFix(page);
        await DragOnChartAsync(page, 60);

        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes).IsEmpty();
        await Assert.That(page.Cut.Find($"{Panel} .anchor-edit-set").HasAttribute("disabled")).IsTrue();
    }

    [Test]
    public async Task Adjust_During_A_Move_Drops_The_Drag_And_Sets_The_Radius_Alone()
    {
        var (page, writes) = await AdjustAsync([]);
        await using var _ = page;
        await DragAsync(page);

        await OpenAdjustAsync(page);
        await Assert.That(page.Cut.Find($"{Panel} .anchor-edit-move").GetAttribute("aria-pressed")).IsEqualTo("false");
        await PickAsync(page, 75);
        await PressAsync(page, ".anchor-edit-set");

        await Assert.That(writes.Single()).EndsWith(MaxRadius + """ {"value":75}""");
    }
}

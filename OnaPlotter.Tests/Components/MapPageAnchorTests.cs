using System.Net;
using Bunit;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// What the Map page makes of an anchor drop or radius whose answer is lost:
/// the panel it shows, what the helm is told, and that the course is left
/// alone. When a drop counts as down is in AnchorDropFlowTests.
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
        page.Cut.Find($"{Panel} {button}").ClickAsync(new());

    private static List<string> Messages(MapPageFixture page) => [.. page.Toasts.Active.Select(t => t.Message)];

    [Test]
    public async Task An_Unanswered_Drop_Leaves_The_Course_And_Says_So()
    {
        var (page, writes) = await PageAsync(new() { [Drop] = NoAnswer }, Boat, Course);
        await using var _ = page;
        await OpenDropPanelAsync(page);

        await PressAsync(page, ".anchor-edit-drop");

        await Assert.That(Messages(page)).Contains(
            "No answer to the anchor drop - waiting to see whether it is down. The course is still active");
        await Assert.That(writes).DoesNotContain(w => w.StartsWith("DELETE"));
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
}

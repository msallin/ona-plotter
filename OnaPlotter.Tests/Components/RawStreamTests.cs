using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests.Components;

/// <summary>The data stream page: every delta gets a row, the last one of
/// a burst included, an opened row shows its value formatted, and the
/// search looks through the whole delta.</summary>
public sealed class RawStreamTests
{
    private const string Depth = "environment.depth.belowKeel";
    private const string Position = "navigation.course.nextPoint.position";

    private sealed record Rig(BunitContext Context, SignalkClient Client, FakeTimeProvider Time,
        IRenderedComponent<RawStream> Page) : IAsyncDisposable
    {
        public Task SendAsync(string path, string value) => Page.InvokeAsync(() => Client.ProcessMessage(
            $$"""{"context":"vessels.self","updates":[{"$source":"n2k.7","timestamp":"2026-05-01T10:00:00Z","values":[{"path":"{{path}}","value":{{value}}}]}]}"""));

        public string[] Values() => [.. Page.FindAll(".rawstream-value").Select(v => v.TextContent)];

        public Task ToggleFilterAsync() => Page.Find(".rawstream-filter").TriggerEventAsync("ontoggle", EventArgs.Empty);

        public Task ClickAsync(string selector, string text) =>
            Page.FindAll(selector).Single(e => e.TextContent.Trim() == text).ClickAsync(new());

        /// <summary>Lets the page draw whatever it has held back.</summary>
        public Task SettleAsync() => Page.InvokeAsync(() => Time.Advance(TimeSpan.FromSeconds(1)));

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private static Rig Render(FakeStreamSocket? socket = null)
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var client = new SignalkClient(ApiTestHelpers.FixedBaseUrl(), NullLoggerFactory.Instance,
            new NavigationData(), new TrackBuffer(TimeProvider.System), TestAis.Store(time),
            ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), new FakeSettings(),
            new ServerNotificationStore(), TestAis.Atons(time), new RadarStateStore(time, new FakeBaseUrl()), time, tokens: new FakeTokens(),
            connect: (_, _) => Task.FromResult<WebSocket>(socket ?? new FakeStreamSocket()));
        client.MarkConnectionOpened();
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(client);
        ctx.Services.AddSingleton<TimeProvider>(time);
        return new Rig(ctx, client, time, ctx.Render<RawStream>());
    }

    [Test]
    public async Task A_Burst_Is_Drawn_In_One_Go_With_Its_Last_Delta()
    {
        await using var rig = Render();
        await rig.SendAsync(Depth, "1");
        await Assert.That(rig.Values()).IsEquivalentTo(["1"]);

        int before = rig.Page.RenderCount;
        for (int i = 2; i <= 8; i++) await rig.SendAsync(Depth, i.ToString(CultureInfo.InvariantCulture));
        await Assert.That(rig.Page.RenderCount).IsEqualTo(before);

        await rig.SettleAsync();
        await Assert.That(rig.Values()).IsEquivalentTo(["1", "2", "3", "4", "5", "6", "7", "8"]);
        await Assert.That(rig.Page.RenderCount).IsEqualTo(before + 1);
    }

    [Test]
    public async Task A_New_Row_Is_Scrolled_To_Until_The_Tail_Is_Let_Go()
    {
        await using var rig = Render();
        await rig.SendAsync(Depth, "1");
        var scrolls = rig.Context.JSInterop.Invocations["scrollElementToBottom"];
        await Assert.That(scrolls.Count).IsEqualTo(1);

        await rig.Page.Find(".rawstream-toggle input").ChangeAsync(new() { Value = false });
        await rig.SendAsync(Depth, "2");
        await rig.SettleAsync();
        await Assert.That(rig.Values()).IsEquivalentTo(["1", "2"]);
        await Assert.That(rig.Context.JSInterop.Invocations["scrollElementToBottom"].Count).IsEqualTo(1);
    }

    [Test]
    public async Task An_Opened_Row_Shows_Its_Value_Formatted_And_Stays_Open()
    {
        await using var rig = Render();
        await rig.SendAsync(Position, """{"latitude":47.5,"longitude":8.5}""");
        await Assert.That(rig.Page.FindAll(".rawstream-json").Count).IsEqualTo(0);

        await rig.Page.Find(".rawstream-row").ClickAsync(new());
        string[] formatted = ["{", "  \"path\": \"navigation.course.nextPoint.position\",", "  \"value\": {", "    \"latitude\": 47.5,",
            "    \"longitude\": 8.5", "  }", "}"];
        await Assert.That(rig.Page.Find(".rawstream-json").TextContent.ReplaceLineEndings("\n")).IsEqualTo(string.Join('\n', formatted));

        await rig.SendAsync(Depth, "3");
        await rig.SettleAsync();
        await Assert.That(rig.Page.FindAll(".rawstream-entry").Count).IsEqualTo(2);
        await Assert.That(rig.Page.Find(".rawstream-entry.expanded .rawstream-path").TextContent).IsEqualTo(Position);
    }

    [Test]
    public async Task An_Opened_Row_Shows_A_Text_Cut_Within_An_Emoji_As_It_Came()
    {
        await using var rig = Render();
        await rig.SendAsync(Position, """{"name":"Bad \ud83d"}""");

        await rig.Page.Find(".rawstream-row").ClickAsync(new());

        await Assert.That(rig.Page.Find(".rawstream-json").TextContent).Contains("""{"name":"Bad \ud83d"}""");
    }

    [Test, TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
    public async Task Choosing_Paths_And_Leaving_The_Page_Asks_The_Server_For_Nothing()
    {
        // signalk-server ends the whole connection for an unsubscribe of a
        // single path: no alarm gets through until the reconnect.
        var socket = new FakeStreamSocket();
        await using var rig = Render(socket);
        await using var client = rig.Client;
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnDataChanged += () => heard.TrySetResult();
        await client.StartAsync();
        int subscribed = socket.Sent.Length;
        await Assert.That(subscribed).IsEqualTo(SignalkSubscriptions.Tiers.Length);

        await rig.ToggleFilterAsync();
        await rig.ClickAsync(".path-chip", "navigation.position");
        await rig.ClickAsync(".path-chip", "navigation.position");
        foreach (var choice in new[] { "All", "None", "All", "Defaults", "All" })
            await rig.ClickAsync(".rawstream-filter-actions button", choice);
        await rig.Context.DisposeComponentsAsync();

        await Assert.That(socket.Sent.Length).IsEqualTo(subscribed);
        socket.Deliver("""{"context":"vessels.self","updates":[{"values":[{"path":"environment.depth.belowKeel","value":3}]}]}""");
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task A_Chosen_Path_Shows_And_One_Let_Go_Does_Not()
    {
        await using var rig = Render();
        await rig.ToggleFilterAsync();

        await rig.SendAsync("navigation.speedOverGround", "1");
        await rig.ClickAsync(".path-chip", "navigation.speedOverGround");
        await rig.SendAsync("navigation.speedOverGround", "2");
        await rig.ClickAsync(".path-chip", Depth);
        await rig.SendAsync(Depth, "3");
        await rig.SettleAsync();

        await Assert.That(rig.Values()).IsEquivalentTo(["2"]);
        await Assert.That(rig.Page.Find(".rawstream-filter-count").TextContent.Trim())
            .IsEqualTo($"({SignalkSubscriptions.SelfPaths.Count} selected)");
    }

    [Test]
    public async Task A_Notification_Shows_Without_Choosing_Anything()
    {
        await using var rig = Render();

        await rig.SendAsync("notifications.mob", "null");

        await Assert.That(rig.Values()).IsEquivalentTo(["null"]);
    }

    [Test]
    public async Task A_Message_That_Is_No_Delta_Gets_A_Row_Too()
    {
        await using var rig = Render();

        await rig.Page.InvokeAsync(() => rig.Client.ProcessMessage($$"""[{"path":"{{Depth}}"}]"""));

        await Assert.That(rig.Page.Find(".rawstream-path").TextContent).IsEqualTo("(raw)");
        await Assert.That(rig.Values()).IsEquivalentTo([$$"""[{"path":"{{Depth}}"}]"""]);
    }

    [Test]
    public async Task The_List_Of_Paths_Is_There_Only_While_It_Is_Open()
    {
        await using var rig = Render();
        await Assert.That(rig.Page.FindAll(".path-chip").Count).IsEqualTo(0);

        await rig.ToggleFilterAsync();
        await Assert.That(rig.Page.FindAll(".path-chip").Count).IsEqualTo(SignalkSubscriptions.OwnBoatPaths.Count);

        await rig.ToggleFilterAsync();
        await Assert.That(rig.Page.FindAll(".path-chip").Count).IsEqualTo(0);
    }

    [Test]
    public async Task The_Search_Looks_Through_The_Whole_Delta_And_Counts_Its_Rows()
    {
        await using var rig = Render();
        await rig.SendAsync(Depth, "3");
        await rig.SendAsync(Position, """{"latitude":47.5,"longitude":8.5}""");
        await rig.SettleAsync();

        // The coordinate is in the delta, not in the row's one-line summary.
        await rig.Page.Find(".rawstream-search").InputAsync("47.5");

        await Assert.That(rig.Page.FindAll(".rawstream-path").Select(p => p.TextContent)).IsEquivalentTo([Position]);
        await Assert.That(rig.Page.Find(".rawstream-footer").TextContent).Contains("1 match \"47.5\"");
    }
}

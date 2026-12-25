using System.Globalization;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;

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

        /// <summary>Lets the page draw whatever it has held back.</summary>
        public Task SettleAsync() => Page.InvokeAsync(() => Time.Advance(TimeSpan.FromSeconds(1)));

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private static Rig Render()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var client = new SignalkClient(ApiTestHelpers.FixedBaseUrl(), NullLoggerFactory.Instance,
            new NavigationData(), new TrackBuffer(), new AisStore(), new HttpClient(), new FakeSettings(),
            new ServerNotificationStore(), new AtonStore(), new RadarStateStore(time, new FakeBaseUrl()), time);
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
        await Assert.That(scrolls.Select(s => s.Arguments[1])).IsEquivalentTo(new object?[] { "instant" });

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

using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using Bunit;
using Microsoft.JSInterop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The Dashboard over a live feed: when it draws, what it says while
/// something is silent or missing, and what it builds.</summary>
public sealed class DashboardTests
{
    private sealed class Rig : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();

        public FakeTimeProvider Clock { get; } = TestClock.New();
        public SignalkClient Client { get; }

        public FakeSettings Settings { get; } = new();
        public RecordingLogger<Dashboard> Log { get; } = new();

        public Rig()
        {
            Client = new SignalkClient(new FakeBaseUrl(), NullLoggerFactory.Instance, new NavigationData(Clock), new TrackBuffer(Clock),
                TestAis.Store(Clock), ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), Settings,
                new ServerNotificationStore(), TestAis.Atons(Clock), new OnaPlotter.Services.Radar.RadarStateStore(Clock, new FakeBaseUrl()),
                Clock, tokens: new FakeTokens(), connect: (_, _) => Task.FromResult<WebSocket>(new FakeStreamSocket()));
            StaleBadgesTests.AddDashboardServices(_ctx, Client, Clock, Settings);
            _ctx.Services.AddSingleton<ILogger<Dashboard>>(Log);
        }

        public IRenderedComponent<Dashboard> Open() => _ctx.Render<Dashboard>();

        public Task LoadPolar(string csv) => _ctx.Services.GetRequiredService<IPolarService>().ImportAsync(csv);

        public void UseScripts(IJSRuntime scripts) => _ctx.Services.AddSingleton(scripts);

        public void OnAPhone() => _ctx.JSInterop.SetupModule("./js/platform/viewport.js").Setup<bool>("isMobile").SetResult(true);

        public void Receive(string path, double value) => Receive(path, value.ToString(CultureInfo.InvariantCulture));

        public void Receive(string path, string json) => Client.ProcessMessage(
            $$"""{"context":"vessels.self","updates":[{"$source":"bus","timestamp":"{{Clock.GetUtcNow():O}}","values":[{"path":"{{path}}","value":{{json}} }]}]}""");

        public async ValueTask DisposeAsync()
        {
            await _ctx.DisposeAsync();
            await Client.DisposeAsync();
        }
    }

    /// <summary>The viewport script of a phone, which notes that it was let
    /// go.</summary>
    private sealed class PhoneScript : IJSRuntime, IJSObjectReference
    {
        public bool Disposed { get; private set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            ValueTask.FromResult((T)(object)(identifier == "import" ? this : true));

        // The analyser (BL0016) wants every interop call in a try.
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            try { return InvokeAsync<T>(identifier, args); }
            catch (JSDisconnectedException) { throw; }
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task TheViewportScript_IsLetGo_AfterItsOneAnswer()
    {
        await using var rig = new Rig();
        var phone = new PhoneScript();
        rig.UseScripts(phone);

        rig.Open();

        await Assert.That(phone.Disposed).IsTrue();
    }

    private static string Sog(IRenderedComponent<Dashboard> page) => page.Find(".metric-xl").TextContent.Trim();

    private static AngleSharp.Dom.IElement Section(IRenderedComponent<Dashboard> page, string title) =>
        page.FindAll("details.dashboard-section").Single(d => d.QuerySelector(".page-section-header")!.TextContent.Trim() == title);

    private static int Cards(IRenderedComponent<Dashboard> page, string title) => Section(page, title).QuerySelectorAll(".card").Length;

    [Test]
    [Arguments(null, 6.0, 3.0, "Waiting for TWA")]
    [Arguments(0.9, null, 3.0, "Waiting for TWS")]
    [Arguments(null, null, null, "Waiting for TWA, TWS and boat speed")]
    [Arguments(0.9, null, null, "Waiting for TWS and boat speed")]
    [Arguments(0.9, 6.0, null, "needs boat speed, by SOG")]
    [Arguments(0.0, 6.0, 3.0, "No target for this wind")]
    public async Task ThePolarCard_NamesWhatIsMissing(double? twa, double? tws, double? sog, string words)
    {
        await using var rig = new Rig();
        // Head to wind the polar gives no speed.
        await rig.LoadPolar("TWA,10\n0,0\n90,6");
        if (twa is double angle) rig.Receive("environment.wind.angleTrueWater", angle);
        if (tws is double wind) rig.Receive("environment.wind.speedTrue", wind);
        if (sog is double speed) rig.Receive("navigation.speedOverGround", speed);

        var page = rig.Open();

        await Assert.That(Section(page, "Polar performance").TextContent).Contains(words);
    }

    [Test]
    public async Task OnAPhone_OnlyThePrimarySection_HasItsCards()
    {
        await using var rig = new Rig();
        rig.OnAPhone();
        var page = rig.Open();

        await Assert.That(Cards(page, "Primary")).IsEqualTo(3);
        await Assert.That(Cards(page, "Wind")).IsEqualTo(0);
        await Assert.That(Cards(page, "Navigation")).IsEqualTo(0);
        await Assert.That(Section(page, "Wind").QuerySelector("summary")).IsNotNull();
    }

    [Test]
    public async Task AClosedSection_HasItsCards_AfterATap_AndKeepsThemOverNewData()
    {
        await using var rig = new Rig();
        rig.OnAPhone();
        var page = rig.Open();

        Section(page, "Wind").QuerySelector("summary")!.Click();
        await Assert.That(Cards(page, "Wind")).IsEqualTo(4);
        await Assert.That(Section(page, "Wind").HasAttribute("open")).IsTrue();

        await page.InvokeAsync(() => rig.Receive("environment.wind.speedApparent", Unit.Knots.ToSi(12)));
        await Assert.That(Section(page, "Wind").TextContent).Contains("12.0");

        Section(page, "Wind").QuerySelector("summary")!.Click();
        await Assert.That(Cards(page, "Wind")).IsEqualTo(0);
    }

    [Test]
    public async Task ABurstOfValues_IsDrawnAtOnce_AndOnceMoreAtTheEndOfTheInterval()
    {
        await using var rig = new Rig();
        var page = rig.Open();

        await page.InvokeAsync(() =>
        {
            for (int knots = 1; knots <= 5; knots++)
                rig.Receive("navigation.speedOverGround", Unit.Knots.ToSi(knots));
        });
        await Assert.That(Sog(page)).StartsWith("1.0");

        await page.InvokeAsync(() => rig.Clock.Advance(TimeSpan.FromMilliseconds(250)));
        await Assert.That(Sog(page)).StartsWith("5.0");
    }

    [Test]
    public async Task ThePosition_BringsItsOwnTwoParagraphs()
    {
        await using var rig = new Rig();
        var page = rig.Open();

        var card = page.FindAll(".card-body").Single(c => c.TextContent.Contains("Position"));

        await Assert.That(card.QuerySelectorAll("p").Length).IsEqualTo(2);
    }

    [Test]
    public async Task APosition_ThatAgesOut_IsMarkedStale_WithoutAnotherReading()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await page.InvokeAsync(() => rig.Receive("navigation.position", """{"latitude":54,"longitude":11}"""));
        await Assert.That(page.FindAll(".dash-stale")).IsEmpty();

        // In steps, so that the client's watch looks at each second.
        await page.InvokeAsync(() =>
        {
            for (int second = 0; second <= InstrumentFreshness.PositionStaleAfter.TotalSeconds + 1; second++)
                rig.Clock.Advance(TimeSpan.FromSeconds(1));
        });

        await Assert.That(page.Markup).Contains("No live fix");
        await Assert.That(page.FindAll(".dash-stale").Count).IsEqualTo(2);
    }

    [Test]
    public async Task AConnect_WithoutADelta_IsNoLongerOffline()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await Assert.That(page.Markup).Contains("Offline");

        await page.InvokeAsync(() => rig.Client.StartAsync());

        page.WaitForAssertion(() => page.Find(".loading-state"));
        await Assert.That(page.Markup).DoesNotContain("Offline");
    }

    [Test]
    public async Task AReadingThatCannotBeShown_IsLogged_AndCostsNothingElse()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        rig.Settings.PositionFormatFails = true;

        await page.InvokeAsync(() => rig.Receive("navigation.speedOverGround", 3));

        await Assert.That(rig.Log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }
}

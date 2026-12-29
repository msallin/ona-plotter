using System.Globalization;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Components.Wind;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>The wind page over a live feed and the server's history: what
/// the rose shows, and when the history is asked for.</summary>
public sealed class WindRoseTests
{
    private sealed class Rig : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();
        private readonly SignalkClient _client;

        public FakeTimeProvider Clock { get; } = TestClock.New();
        public FakeTrackApi Track { get; } = new();

        public Rig()
        {
            _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            _client = StaleBadgesTests.ClientOver(new NavigationData(Clock), Clock);
            _ctx.Services.AddSingleton(_client);
            _ctx.Services.AddSingleton<IPolarService>(new PolarService(new InMemoryKv(), NullLogger<PolarService>.Instance));
            _ctx.Services.AddSingleton<TimeProvider>(Clock);
            _ctx.Services.AddSingleton<IAppSettings>(new FakeSettings());
            _ctx.Services.AddSingleton<INavigationAverages>(new NavigationAverages(_client, Track, Clock));
        }

        public IRenderedComponent<WindRose> Open() => _ctx.Render<WindRose>();

        private void Receive(string path, double value) => _client.ProcessMessage(
            $$"""{"context":"vessels.self","updates":[{"$source":"mast","timestamp":"{{Clock.GetUtcNow():O}}","values":[{"path":"{{path}}","value":{{value.ToString(CultureInfo.InvariantCulture)}} }]}]}""");

        /// <summary>A reading of the apparent wind, and time for the page to
        /// draw it.</summary>
        public void Wind()
        {
            Receive("environment.wind.angleApparent", 0.6);
            Receive("environment.wind.speedApparent", 7);
            Clock.Advance(TimeSpan.FromSeconds(1));
        }

        /// <summary>A reading that is not of the wind, and the time given.</summary>
        public void OtherReading(TimeSpan time)
        {
            Receive("navigation.speedOverGround", 3);
            Clock.Advance(time);
        }

        /// <summary>A true wind from about west that scatters by a few
        /// degrees, a reading every 5 s.</summary>
        public void ScatteredWind(int seconds)
        {
            double[] scatterRad = [0, 0.07, -0.05, 0.03, 0.09, -0.07];
            for (int i = 0; i <= seconds / 5; i++)
            {
                Receive("environment.wind.directionTrue", 4.71 + scatterRad[i % scatterRad.Length]);
                Clock.Advance(TimeSpan.FromSeconds(5));
            }
        }

        /// <summary>The masthead unit is silent for a while; another sensor
        /// makes the page draw afterwards.</summary>
        public void Silence(TimeSpan time)
        {
            Clock.Advance(time);
            _client.Data.RefreshFreshness();
            Receive("navigation.speedOverGround", 3);
        }

        public async ValueTask DisposeAsync()
        {
            await _ctx.DisposeAsync();
            await _client.DisposeAsync();
        }
    }

    private static int Dots(IRenderedComponent<WindRose> page) => page.FindAll(".wind-rose-svg .wind-rose-speed circle").Count;

    private static void Show(IRenderedComponent<WindRose> page, int minutes) => page.Find("select").Change(minutes.ToString(CultureInfo.InvariantCulture));

    [Test]
    public async Task ASample_LeavesTheRose_WithTheWindow()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        Show(page, 1);
        rig.Wind();
        await Assert.That(Dots(page)).IsEqualTo(1);

        rig.Silence(TimeSpan.FromSeconds(61));

        await Assert.That(Dots(page)).IsEqualTo(0);
    }

    [Test]
    public async Task ASecondVisit_ShowsTheSamplesOfTheSession_WithoutAServerHistory()
    {
        await using var rig = new Rig();
        rig.Wind();
        await Assert.That(Dots(rig.Open())).IsEqualTo(1);

        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Wind();
        await Assert.That(Dots(rig.Open())).IsEqualTo(2);
    }

    [Test]
    public async Task TheHistory_IsAskedForAgain_OnlyForALongerWindow()
    {
        await using var rig = new Rig();
        var now = rig.Clock.GetUtcNow().UtcDateTime;
        rig.Track.Points = [.. new[] { 90, 30 }.Select(minutes => new TrackPoint(now.AddMinutes(-minutes), 47.4, 8.5, null, null, null,
            WindAngleApparent: 1, WindSpeedApparent: 5, WindSpeedTrue: null))];
        var page = rig.Open();
        await Assert.That(Dots(page)).IsEqualTo(1);

        Show(page, 240);
        await Assert.That(Dots(page)).IsEqualTo(2);
        Show(page, 10);
        await Assert.That(Dots(page)).IsEqualTo(0);
        Show(page, 60);
        await Assert.That(Dots(page)).IsEqualTo(1);

        await Assert.That(rig.Track.Requests.Select(r => r.Window)
            .SequenceEqual([TimeSpan.FromHours(1), TimeSpan.FromHours(4)])).IsTrue();
    }

    /// <summary>Where the line of the apparent wind speed chart ends, in the
    /// chart's units from 40, its start, to 410, now.</summary>
    private static double SpeedLineEnd(IRenderedComponent<WindRose> page) => double.Parse(
        page.Find(".card-spd polyline").GetAttribute("points")!.Split(' ')[^1].Split(',')[0], CultureInfo.InvariantCulture);

    [Test]
    public async Task TheCharts_RunOn_WhileNothingComesInAtAll()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        for (int i = 0; i < 60; i++) rig.Wind();
        await Assert.That(SpeedLineEnd(page)).IsGreaterThan(370);

        // Half an hour; after the first minute every reading has aged and
        // nothing tells the page. In steps: a timer runs at its own time only so.
        for (int second = 0; second < 1800; second++) rig.Clock.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(SpeedLineEnd(page)).IsLessThan(60);
    }

    [Test]
    public async Task TheCharts_AreNotDrawnAgain_WithinASamplePeriodWithoutASample()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        for (int i = 0; i < 60; i++) rig.Wind();
        var chart = page.FindComponents<WindHistoryChart>()[^1];
        // The period's own sample is taken with this one, and drawn.
        rig.OtherReading(TimeSpan.FromSeconds(2));
        int renders = chart.RenderCount;

        rig.OtherReading(TimeSpan.FromSeconds(2));

        await Assert.That(chart.RenderCount).IsEqualTo(renders);
    }

    [Test]
    [Arguments(3, "once 2 more land")]
    [Arguments(4, "once 1 more lands")]
    [Arguments(6, "in a few seconds")]
    public async Task AChartWithoutEnoughHistory_SaysWhatItWaitsFor(int samples, string words)
    {
        await using var rig = new Rig();
        var page = rig.Open();

        // One sample each 5 s, the last one seen at once.
        for (int i = 0; i < samples; i++)
        {
            rig.Wind();
            if (i < samples - 1) rig.Clock.Advance(TimeSpan.FromSeconds(4));
        }

        await Assert.That(page.Find(".card-spd .wind-history-empty").TextContent).Contains(words);
    }

    [Test]
    public async Task TheShift_IsToldOnlyOnceItsWindowIsHalfCovered()
    {
        await using var rig = new Rig();
        var page = rig.Open();

        rig.ScatteredWind(25);
        await Assert.That(page.Find(".wind-shift-headline").TextContent).Contains("Awaiting samples");

        rig.ScatteredWind(150);
        await Assert.That(page.Find(".wind-shift-headline").TextContent).Contains("TWD over last 5 min");
    }
}

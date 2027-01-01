using System.Globalization;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Components.Wind;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The wind page over a live feed and the server's history: what
/// the rose shows, and when the history is asked for.</summary>
public sealed class WindRoseTests
{
    private sealed class Rig : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();
        private readonly SignalkClient _client;
        private readonly PolarService _polar;

        public FakeTimeProvider Clock { get; } = TestClock.New();
        public FakeTrackApi Track { get; } = new();
        public FakeSettings Settings { get; } = new();
        public RecordingLogger<WindRose> Log { get; } = new();

        public Rig(IKeyValueStore? polarStore = null)
        {
            _polar = new(polarStore ?? new InMemoryKv(), NullLogger<PolarService>.Instance);
            _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            _client = StaleBadgesTests.ClientOver(new NavigationData(Clock), Clock);
            _ctx.Services.AddSingleton(_client);
            _ctx.Services.AddSingleton<IPolarService>(_polar);
            _ctx.Services.AddSingleton<TimeProvider>(Clock);
            _ctx.Services.AddSingleton<ILogger<WindRose>>(Log);
            _ctx.Services.AddSingleton<IAppSettings>(Settings);
            _ctx.Services.AddSingleton<INavigationAverages>(new NavigationAverages(_client, Track, Clock));
        }

        public IRenderedComponent<WindRose> Open() => _ctx.Render<WindRose>();

        public Task LoadPolarAsync() => _polar.ImportAsync("TWA,6,12\n40,4,5\n150,5,7");

        /// <summary>A true wind of this speed, and time for the page to draw
        /// it.</summary>
        public void TrueSpeed(double knots)
        {
            Receive("environment.wind.speedTrue", Unit.Knots.ToSi(knots));
            Clock.Advance(TimeSpan.FromSeconds(1));
        }

        /// <summary>One value of the wind, and time for the page to draw
        /// it.</summary>
        public void Reading(string path)
        {
            Receive(path, 1);
            Clock.Advance(TimeSpan.FromSeconds(1));
        }

        /// <summary>An apparent wind speed with no angle yet.</summary>
        public void SpeedAlone()
        {
            Receive("environment.wind.speedApparent", 7);
            Clock.Advance(TimeSpan.FromSeconds(1));
        }

        public Task LeaveAsync() => _ctx.DisposeComponentsAsync();

        public void Disconnect()
        {
            _client.MarkConnectionClosed();
            _client.RaiseConnectionChanged();
        }

        public void Reconnect()
        {
            _client.MarkConnectionOpened();
            _client.RaiseConnectionChanged();
        }

        public int ApparentAngles => _ctx.Services.GetRequiredService<INavigationAverages>().Awa.Count;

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

        /// <summary>A reading of both winds, and time for the page to draw
        /// it.</summary>
        public void BothWinds()
        {
            Receive("environment.wind.directionTrue", 4.71);
            Receive("environment.wind.speedTrue", 5);
            Wind();
        }

        /// <summary>A true wind from 90° that turns at a steady rate, a
        /// reading every 5 s for three minutes.</summary>
        public void TurningWind(double degPerMin)
        {
            for (int i = 0; i <= 36; i++)
            {
                Receive("environment.wind.directionTrue", (90 + degPerMin * i / 12) * GeoMath.DegToRad);
                Clock.Advance(TimeSpan.FromSeconds(5));
            }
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

    private static string Hero(IRenderedComponent<WindRose> page) => string.Join(" ",
        new[] { ".wind-hero-eyebrow", ".wind-hero-value", ".wind-hero-angle" }.Select(c => page.Find(".card-hero " + c).TextContent.Trim()));

    private static string MeanChip(IRenderedComponent<WindRose> page) => string.Join(" ",
        page.Find(".wind-badges [title^='Mean']").TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void Choose(IRenderedComponent<WindRose> page, string reference) =>
        page.FindAll("[aria-label='Wind reference'] button").Single(b => b.TextContent.Trim() == reference).Click();

    [Test]
    public async Task TheChosenWind_IsShown_AndKept()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        rig.BothWinds();
        rig.Clock.Advance(NavigationAverages.WindSamplePeriod);
        rig.BothWinds();
        await Assert.That(Hero(page)).IsEqualTo("Apparent wind 13.6 34° STBD");
        await Assert.That(page.Find(".card-spd .wind-hero-eyebrow").TextContent).IsEqualTo("AWS");
        await Assert.That(MeanChip(page)).IsEqualTo("Mean 13.6 kn");

        Choose(page, "True");

        await Assert.That(Hero(page)).IsEqualTo("True wind 9.7 270°T");
        await Assert.That(page.Find(".card-spd .wind-hero-eyebrow").TextContent).IsEqualTo("TWS");
        await Assert.That(page.Find(".card-dir .wind-hero-eyebrow").TextContent).IsEqualTo("TWD");
        await Assert.That(MeanChip(page)).IsEqualTo("Mean 9.7 kn");
        await Assert.That(rig.Settings.WindHeroMode).IsEqualTo(WindReference.True);

        Choose(page, "Apparent");
        await Assert.That(Hero(page)).IsEqualTo("Apparent wind 13.6 34° STBD");
        await Assert.That(rig.Settings.WindHeroMode).IsEqualTo(WindReference.Apparent);
    }

    [Test]
    [Arguments(0, "Steady", "wind-shift-weak")]
    [Arguments(2, "▲ +2.0°/min Veering", "wind-shift-mid")]
    [Arguments(-4, "▼ -4.0°/min Backing", "wind-shift-strong")]
    public async Task TheShift_IsNamedAndGraded(double degPerMin, string words, string grade)
    {
        await using var rig = new Rig();
        var page = rig.Open();

        rig.TurningWind(degPerMin);

        var headline = page.Find(".wind-shift-headline");
        string text = string.Join(" ", headline.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        await Assert.That(text).StartsWith(words);
        await Assert.That(headline.QuerySelector(".wind-shift-value")!.ClassList).Contains(grade);
    }

    [Test]
    public async Task ASpeed_IsShown_BeforeItsAngle()
    {
        await using var rig = new Rig();
        var page = rig.Open();

        rig.SpeedAlone();

        await Assert.That(Hero(page)).IsEqualTo("Apparent wind 13.6 --");
    }

    [Test]
    public async Task ThePolar_IsDrawnAgain_OnlyForAnotherTenthOfTheTrueWind()
    {
        await using var rig = new Rig();
        await rig.LoadPolarAsync();
        var page = rig.Open();
        rig.TrueSpeed(9);
        var polar = page.FindComponent<WindRosePolar>();
        string points = polar.Find("polyline").GetAttribute("points")!;
        int renders = polar.RenderCount;

        rig.TrueSpeed(9.04);
        await Assert.That(polar.RenderCount).IsEqualTo(renders);

        rig.TrueSpeed(9.2);
        await Assert.That(polar.RenderCount).IsEqualTo(renders + 1);
        await Assert.That(polar.Find("polyline").GetAttribute("points")).IsNotEqualTo(points);
        await Assert.That(polar.Find("title").TextContent).Contains("9.2 kn");
    }

    [Test]
    public async Task APageLeftWhileItLoads_AsksForNoHistory()
    {
        await using var rig = new Rig();
        var storage = new TaskCompletionSource();
        rig.Settings.Loaded = storage.Task;
        rig.Open();

        await rig.LeaveAsync();
        storage.SetResult();

        await Assert.That(rig.Track.Requests).IsEmpty();
    }

    /// <summary>A storage that answers for the polar once it is let.</summary>
    private sealed class SlowStore(Task until) : IKeyValueStore
    {
        public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            await until;
            return null;
        }

        public Task SetAsync(string key, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Test]
    public async Task APageLeftWhileThePolarLoads_AsksForNoHistory()
    {
        var storage = new TaskCompletionSource();
        await using var rig = new Rig(new SlowStore(storage.Task));
        rig.Open();

        await rig.LeaveAsync();
        storage.SetResult();

        await Assert.That(rig.Track.Requests).IsEmpty();
    }

    [Test]
    public async Task TheHelp_OpensAndShuts()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await Assert.That(page.FindAll(".wind-help-panel")).IsEmpty();
        await Assert.That(page.Find(".wind-help-btn").GetAttribute("aria-pressed")).IsEqualTo("false");

        page.Find(".wind-help-btn").Click();

        await Assert.That(page.Find(".wind-help-panel").TextContent).Contains("Apparent vs True");
        await Assert.That(page.Find(".wind-help-btn").GetAttribute("aria-pressed")).IsEqualTo("true");

        page.Find(".wind-help-btn").Click();

        await Assert.That(page.FindAll(".wind-help-panel")).IsEmpty();
    }

    [Test]
    public async Task ATapOnTheChosenWind_KeepsNothing()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        // Chosen elsewhere meanwhile: the page has nothing new to say.
        rig.Settings.WindHeroMode = WindReference.True;

        Choose(page, "Apparent");

        await Assert.That(rig.Settings.WindHeroMode).IsEqualTo(WindReference.True);
    }

    [Test]
    [Arguments("7")]
    [Arguments("an hour")]
    [Arguments(null)]
    public async Task AWindowThatIsNoneOfThoseOffered_ChangesNothing(string? value)
    {
        await using var rig = new Rig();
        var page = rig.Open();
        rig.Wind();
        rig.Clock.Advance(NavigationAverages.WindSamplePeriod);
        rig.Wind();

        page.Find("select").Change(value);

        await Assert.That(page.Find(".wind-badges [title^='Mean']").GetAttribute("title")).EndsWith("over the last 1h");
        await Assert.That(rig.Track.Requests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("environment.wind.directionTrue")]
    [Arguments("environment.wind.speedTrue")]
    [Arguments("environment.wind.angleApparent")]
    [Arguments("environment.wind.speedApparent")]
    public async Task AnyReadingOfTheSession_IsNotAMissingSensor(string path)
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await Assert.That(page.FindAll(".instrument-empty-state")).IsNotEmpty();

        rig.Reading(path);

        await Assert.That(page.FindAll(".instrument-empty-state")).IsEmpty();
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

    [Test]
    public async Task AHistoryThatThrows_IsLogged_AndTheRoseGoesOnWithLiveData()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        var failure = new InvalidOperationException("no such points");
        rig.Track.Answer = (_, _) => throw failure;

        Show(page, 240);

        await Assert.That(rig.Log.Entries.Single()).IsEqualTo(
            (LogLevel.Error, "[wind] reading the server's history failed", failure));
        await Assert.That(page.Find("select option[selected]").GetAttribute("value")).IsEqualTo("240");
        rig.Wind();
        await Assert.That(Dots(page)).IsEqualTo(1);
    }

    [Test]
    public async Task AHistoryThatThrows_OnAPageThatHasLeft_IsSilent()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        var gate = new TaskCompletionSource();
        (rig.Track.Gate, rig.Track.Deaf) = (gate.Task, true);
        Show(page, 240);
        await rig.LeaveAsync();

        gate.SetException(new InvalidOperationException("no such points"));

        // Behind the page's own work on its dispatcher.
        await page.InvokeAsync(() => { });
        await Assert.That(rig.Log.Entries).IsEmpty();
    }

    /// <summary>A history of apparent wind, a sample at each of the given
    /// ages.</summary>
    private static TrackPoint[] WindAt(Rig rig, params int[] minutesAgo) =>
        [.. minutesAgo.Select(minutes => new TrackPoint(rig.Clock.GetUtcNow().UtcDateTime.AddMinutes(-minutes), 47.4, 8.5, null, null, null,
            WindAngleApparent: 1, WindSpeedApparent: 5, WindSpeedTrue: null))];

    [Test]
    public async Task AReconnect_FillsTheHoleOfTheOutage()
    {
        await using var rig = new Rig();
        rig.Track.Points = WindAt(rig, 30);
        var page = rig.Open();
        rig.Disconnect();
        rig.Clock.Advance(TimeSpan.FromMinutes(20));
        rig.Track.Points = WindAt(rig, 10);
        await Assert.That(rig.Track.Requests.Count).IsEqualTo(1);

        rig.Reconnect();

        // Behind the page's own work on its dispatcher.
        await page.InvokeAsync(() => { });
        await Assert.That(Dots(page)).IsEqualTo(2);
        await Assert.That(rig.Track.Requests.Select(r => r.Window)).IsEquivalentTo(
            new TimeSpan?[] { TimeSpan.FromHours(1), TimeSpan.FromHours(1) });
    }

    [Test]
    public async Task AReconnect_AsksForTheLongestWindowRead_NotTheOneShown()
    {
        await using var rig = new Rig();
        rig.Track.Points = WindAt(rig, 30);
        var page = rig.Open();
        Show(page, 240);
        Show(page, 10);

        rig.Reconnect();

        await Assert.That(rig.Track.Requests.Select(r => r.Window)).IsEquivalentTo(
            new TimeSpan?[] { TimeSpan.FromHours(1), TimeSpan.FromHours(4), TimeSpan.FromHours(4) });
    }

    [Test]
    public async Task APageLeftDuringARead_TakesNothingOfItAndAsksNoMore()
    {
        await using var rig = new Rig();
        rig.Open();
        var gate = new TaskCompletionSource();
        rig.Track.Gate = gate.Task;
        rig.Track.Points = WindAt(rig, 10);
        rig.Reconnect();
        await Assert.That(rig.Track.Requests.Count).IsEqualTo(2);

        await rig.LeaveAsync();
        gate.SetResult();
        rig.Reconnect();

        await Assert.That(rig.ApparentAngles).IsEqualTo(0);
        await Assert.That(rig.Track.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ASecondReconnect_DropsTheReadOfTheFirst()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        var gate = new TaskCompletionSource();
        rig.Track.Gate = gate.Task;
        rig.Track.Points = WindAt(rig, 30, 20);
        rig.Reconnect();
        rig.Disconnect();
        rig.Track.Points = WindAt(rig, 10);
        rig.Reconnect();

        gate.SetResult();

        // Behind the page's own work on its dispatcher.
        await page.InvokeAsync(() => { });
        await Assert.That(Dots(page)).IsEqualTo(1);
        await Assert.That(rig.ApparentAngles).IsEqualTo(1);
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
    public async Task TheTrueWindsDirectionAxis_ReadsThreeDigitBearings()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        rig.TurningWind(2);

        Choose(page, "True");

        string[] ticks = [.. page.FindAll(".card-dir text[text-anchor='end']").Select(t => t.TextContent).Where(t => t != "°")];
        await Assert.That(ticks.Length).IsEqualTo(5);
        await Assert.That(ticks.All(t => t.Length == 3)).IsTrue();
        await Assert.That(ticks).Contains("090");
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

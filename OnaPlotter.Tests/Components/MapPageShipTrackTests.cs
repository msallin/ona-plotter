using System.Globalization;
using Bunit;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The ship track on the Map page is one line from the server's oldest point
/// to the boat: no hole and no second line where the server's track and the
/// live trail meet. The boat sails straight north, one unit of latitude per
/// second, so what is drawn reads as stretches of time.
/// </summary>
public class MapPageShipTrackTests
{
    private const double DegreesPerSecond = 1e-5;
    private static readonly TimeSpan Fix = TimeSpan.FromSeconds(5);

    /// <summary>A page over a server that records the boat all the time, by
    /// a clock that is <c>behind</c> the page's.</summary>
    private sealed class Passage(string resolution, TimeSpan behind = default)
    {
        private static readonly DateTime Start = TestClock.FixedUtcNow.AddDays(-2);

        public MapPageFixture Page { get; } = new();
        public bool HistoryFails { get; set; }
        /// <summary>Only the request for the fine end of a coarse track fails.</summary>
        public bool FineEndFails { get; set; }
        public int Fetches => Asked.Count;
        /// <summary>The windows asked for, and their time between two
        /// points.</summary>
        public List<(TimeSpan Window, TimeSpan Every)> Asked { get; } = [];

        private DateTime ServerNow => Page.Time.GetUtcNow().UtcDateTime - behind;

        private double LatitudeAt(DateTime server) => 40 + (server + behind - Start).TotalSeconds * DegreesPerSecond;

        private TrackPoint[]? History(TimeSpan window, TimeSpan every)
        {
            Asked.Add((window, every));
            if (HistoryFails || (FineEndFails && every != _resolution)) return null;
            var points = new List<TrackPoint>();
            var from = ServerNow - window;
            for (var at = new DateTime(from.Ticks / every.Ticks * every.Ticks, DateTimeKind.Utc); at <= ServerNow; at += every)
                if (at >= from) points.Add(new(at, LatitudeAt(at), 8, 1, null, null, null, null, null));
            return [.. points];
        }

        private readonly TimeSpan _resolution = TrackChoices.SpanOf(resolution, TimeSpan.Zero);

        public async Task<Passage> OpenAsync()
        {
            Page.Settings.ServerTrackVisible = true;
            Page.Settings.ServerTrackResolution = resolution;
            Page.Settings.ServerTrackDuration = _resolution < TimeSpan.FromMinutes(5) ? "1h" : "1d";
            Page.Track.Answer = History;
            await Page.RenderAsync();
            await SendAsync($$"""{"name":"sk","version":"2.0.0","self":"vessels.self","timestamp":"{{Stamp}}"}""");
            return this;
        }

        private string Stamp => ServerNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        public Task SendAsync(string message) => Page.Cut.InvokeAsync(() => Page.Signalk.ProcessMessage(message));

        public Task SendPositionAsync() => SendAsync(string.Create(CultureInfo.InvariantCulture, $$$"""
            {"context":"vessels.self","updates":[{"$source":"gps","timestamp":"{{{Stamp}}}","values":[
             {"path":"navigation.position","value":{"latitude":{{{LatitudeAt(ServerNow)}}},"longitude":8}}]}]}
            """));

        /// <summary>The time sailed since the page opened.</summary>
        public TimeSpan Sailed { get; private set; }

        public async Task<object?[]> LastCallAsync(string function)
        {
            object?[] arguments = [];
            await Page.Cut.InvokeAsync(() => arguments = [.. Page.Log.Last(c => c.Function == function).Arguments]);
            return arguments;
        }

        /// <summary>The boat's latitude <paramref name="ago"/>.</summary>
        public double LatitudeBefore(TimeSpan ago) => LatitudeAt(ServerNow - ago);

        /// <summary>Sails on with a position every <see cref="Fix"/>.</summary>
        public async Task SailAsync(TimeSpan time)
        {
            for (var sailed = TimeSpan.Zero; sailed < time; sailed += Fix)
            {
                Page.Time.Advance(Fix);
                Sailed += Fix;
                await SendPositionAsync();
                await Page.Cut.InvokeAsync(() => Page.Bridge.Settle());
            }
        }

        /// <summary>The lines on the chart, each from and to in seconds
        /// before now, the server's track first.</summary>
        public async Task<List<(double From, double To)>> DrawnAsync()
        {
            TrackFix[] server = [];
            List<double[]> trail = [];
            await Page.Cut.InvokeAsync(() =>
            {
                var track = (OwnTrackLayer)Page.Layers.Track;
                server = track.ServerFixes ?? [];
                for (long i = track.Trail.First; i < track.Trail.End; i++)
                {
                    var s = track.Trail[i];
                    trail.Add([Projection.ToLatLon(s.Start).Lat, Projection.ToLatLon(s.End).Lat]);
                }
            });
            double boat = LatitudeAt(ServerNow);
            return [.. Lines([.. server.Select(f => f.Lat)]).Concat(trail)
                .Select(l => (Math.Round((boat - l[0]) / DegreesPerSecond), Math.Round((boat - l[1]) / DegreesPerSecond)))];
        }

        private static IEnumerable<double[]> Lines(double[] points) => points.Zip(points.Skip(1), (a, b) => new[] { a, b });
    }

    /// <summary>Every line starts where the one before it ends, from a day
    /// or an hour back up to the boat. The trail grows every 5 s, so its end
    /// may be one fix behind.</summary>
    private static async Task IsOneLine(Passage passage, string when)
    {
        var lines = await passage.DrawnAsync();
        await Assert.That(lines[0].From).IsGreaterThanOrEqualTo(3000).Because(when);
        for (int i = 1; i < lines.Count; i++)
            await Assert.That(lines[i].From).IsEqualTo(lines[i - 1].To).Because($"{when}, line {i} of {lines.Count}");
        await Assert.That(lines[^1].To).IsBetween(0, Fix.TotalSeconds).Because(when);
    }

    [Test]
    [Arguments("1s")]
    [Arguments("30s")]
    [Arguments("1m")]
    [Arguments("5m")]
    [Arguments("15m")]
    [Arguments("1h")]
    [Arguments("4h")]
    public async Task Is_One_Line_At_Every_Resolution(string resolution)
    {
        var passage = new Passage(resolution);
        await using var page = passage.Page;
        await passage.OpenAsync();
        int opened = passage.Fetches;

        await passage.SailAsync(TimeSpan.FromMinutes(1));
        await IsOneLine(passage, "opened under way");
        await passage.SailAsync(TimeSpan.FromMinutes(3));
        await IsOneLine(passage, "between two fetches");
        while (passage.Fetches == opened) await passage.SailAsync(TimeSpan.FromMinutes(1));
        await IsOneLine(passage, "refreshed");
    }

    /// <summary>A boat's whole history on every refresh stalls the chart for
    /// as long as it takes to read.</summary>
    [Test]
    public async Task Asks_For_The_Whole_History_Once()
    {
        var passage = new Passage("15m", behind: TimeSpan.FromMinutes(10));
        await using var page = passage.Page;
        await passage.OpenAsync();
        await passage.SailAsync(TimeSpan.FromMinutes(16));
        await IsOneLine(passage, "refreshed");

        await page.LeaveAsync();
        page.Time.Advance(TimeSpan.FromMinutes(30));
        var answer = new TaskCompletionSource();
        page.Track.Gate = answer.Task;
        await page.RenderAsync();
        await Assert.That((await passage.DrawnAsync())[0].From).IsGreaterThan(TimeSpan.FromHours(23).TotalSeconds)
            .Because("the points of the first visit are drawn at once");
        await page.Cut.InvokeAsync(answer.SetResult);
        await passage.SailAsync(TimeSpan.FromSeconds(30));
        await IsOneLine(passage, "on the second visit");

        var coarse = passage.Asked.Where(a => a.Every == TimeSpan.FromMinutes(15)).Select(a => a.Window).ToList();
        await Assert.That(coarse.Count).IsEqualTo(3);
        await Assert.That(coarse[0]).IsEqualTo(TimeSpan.FromDays(1));
        await Assert.That(coarse.Skip(1).Max()).IsLessThan(TimeSpan.FromHours(2));
    }

    [Test]
    public async Task Stays_One_Line_While_The_History_Fails_And_After()
    {
        var passage = new Passage("15m");
        await using var page = passage.Page;
        await passage.OpenAsync();
        await passage.SailAsync(TimeSpan.FromMinutes(14));

        passage.HistoryFails = true;
        await passage.SailAsync(TimeSpan.FromMinutes(20));
        await IsOneLine(passage, "failing");
        await Assert.That(page.Toasts.Active).IsEmpty();

        passage.HistoryFails = false;
        await passage.SailAsync(TimeSpan.FromMinutes(6));
        await IsOneLine(passage, "back");
    }

    [Test]
    public async Task Closes_The_Hole_Of_A_Frozen_Tab_Or_A_Lost_Link()
    {
        var passage = new Passage("4h");
        await using var page = passage.Page;
        await passage.OpenAsync();
        await passage.SailAsync(TimeSpan.FromMinutes(3));

        page.Time.Advance(TimeSpan.FromMinutes(10));
        await passage.SailAsync(TimeSpan.FromSeconds(10));

        await IsOneLine(passage, "awake again");
    }

    [Test]
    public async Task Is_One_Line_With_A_Server_Clock_That_Is_Off()
    {
        var passage = new Passage("15m", behind: TimeSpan.FromMinutes(10));
        await using var page = passage.Page;
        await passage.OpenAsync();

        await passage.SailAsync(TimeSpan.FromMinutes(16));

        await IsOneLine(passage, "refreshed");
    }

    [Test]
    public async Task Goes_On_And_Off_As_One()
    {
        var passage = new Passage("15m");
        await using var page = passage.Page;
        await passage.OpenAsync();
        await passage.SailAsync(TimeSpan.FromMinutes(2));

        await page.ToggleLayerAsync("Own ship", "Ship track", false);
        await passage.SailAsync(TimeSpan.FromMinutes(1));
        await Assert.That(await passage.DrawnAsync()).IsEmpty();

        await page.ToggleLayerAsync("Own ship", "Ship track", true);
        await passage.SailAsync(TimeSpan.FromSeconds(10));
        await IsOneLine(passage, "on again");
    }

    /// <summary>Nothing the boat did in the last <paramref name="time"/> is
    /// drawn as a straight line longer than an unbroken trail has.</summary>
    private static async Task IsDrawnFine(Passage passage, TimeSpan time)
    {
        var recent = (await passage.DrawnAsync()).Where(l => l.To < time.TotalSeconds).ToList();
        await Assert.That(recent).IsNotEmpty();
        await Assert.That(recent.Max(l => l.From - l.To)).IsLessThanOrEqualTo(75);
    }

    [Test]
    public async Task Keeps_Its_Fine_End_While_The_Server_Gives_Only_The_Coarse_Track()
    {
        var passage = new Passage("4h");
        await using var page = passage.Page;
        await passage.OpenAsync();

        passage.FineEndFails = true;
        await passage.SailAsync(TimeSpan.FromMinutes(62));
        await IsOneLine(passage, "failing");
        await IsDrawnFine(passage, TimeSpan.FromHours(5));

        passage.FineEndFails = false;
        int failed = passage.Fetches;
        await passage.SailAsync(TimeSpan.FromMinutes(5));
        await Assert.That(passage.Fetches).IsGreaterThan(failed);
        await IsOneLine(passage, "back");
        await IsDrawnFine(passage, TimeSpan.FromHours(5));
    }

    [Test]
    public async Task Gets_Its_Fine_End_Soon_After_An_Opening_Without()
    {
        var passage = new Passage("4h") { FineEndFails = true };
        await using var page = passage.Page;
        await passage.OpenAsync();
        await passage.SailAsync(TimeSpan.FromMinutes(1));
        await IsOneLine(passage, "coarse alone");

        passage.FineEndFails = false;
        await passage.SailAsync(TimeSpan.FromMinutes(5));

        await IsOneLine(passage, "with the fine end");
        await IsDrawnFine(passage, TimeSpan.FromHours(5));
    }

    [Test]
    [Arguments(180, 0)]
    [Arguments(1, 183)]
    public async Task Leaves_A_Hole_The_History_Did_Not_Fill_Open(int frozenMinutes, int failingMinutes)
    {
        var passage = new Passage("4h");
        await using var page = passage.Page;
        await passage.OpenAsync();
        passage.HistoryFails = true;
        await passage.SailAsync(TimeSpan.FromMinutes(failingMinutes));

        page.Time.Advance(TimeSpan.FromMinutes(frozenMinutes));
        await passage.SailAsync(TimeSpan.FromMinutes(1));

        await IsDrawnFine(passage, TimeSpan.FromHours(5));

        passage.HistoryFails = false;
        await passage.SailAsync(TimeSpan.FromMinutes(6));
        await IsOneLine(passage, "filled");
    }

    [Test]
    public async Task Closes_A_Hole_When_A_Load_From_Before_It_Ends_First()
    {
        var passage = new Passage("4h");
        await using var page = passage.Page;
        await passage.OpenAsync();
        int opened = passage.Fetches;
        var answer = new TaskCompletionSource();
        page.Track.Gate = answer.Task;
        while (passage.Fetches == opened) await passage.SailAsync(Fix);

        page.Time.Advance(TimeSpan.FromMinutes(3));
        // This one takes the page's data tick; the position waits for the next.
        await passage.SendAsync("""{"context":"vessels.self","updates":[{"$source":"gps","values":[{"path":"environment.depth.belowTransducer","value":5}]}]}""");
        await passage.SendPositionAsync();
        page.Track.Gate = Task.CompletedTask;
        await page.Cut.InvokeAsync(answer.SetResult);
        await passage.SailAsync(TimeSpan.FromMinutes(2));

        await IsOneLine(passage, "awake again");
        await IsDrawnFine(passage, TimeSpan.FromHours(5));
    }

    [Test]
    public async Task Fit_Track_Shows_The_Way_Sailed_With_The_Page_Open_Not_The_Server_Tracks_Day()
    {
        var passage = new Passage("5m");
        await using var page = passage.Page;
        await passage.OpenAsync();
        await passage.SailAsync(TimeSpan.FromMinutes(30));
        for (int fetched = passage.Fetches; passage.Fetches == fetched;) await passage.SailAsync(Fix);

        await page.ClickAsync("Fit track (T)");

        double south = passage.LatitudeBefore(passage.Sailed - Fix), north = passage.LatitudeBefore(TimeSpan.Zero);
        var box = (await passage.LastCallAsync("FitBounds")).Take(4).Select(v => Math.Round((double)v!, 6));
        await Assert.That(box).IsEquivalentTo([Math.Round(south, 6), 8, Math.Round(north, 6), 8],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await page.Cut.InvokeAsync(() => page.Bridge.Settle(200));
        var center = page.Session.Layers.View.GetMapCenter();
        await Assert.That(center!.Value.Lat).IsEqualTo((south + north) / 2).Within(1e-4);
    }

    [Test]
    public async Task Fit_Track_Shows_The_Boat_While_The_Ship_Track_Is_Hidden()
    {
        var passage = new Passage("5m");
        await using var page = passage.Page;
        await passage.OpenAsync();
        await passage.SailAsync(TimeSpan.FromMinutes(1));
        await page.ToggleLayerAsync("Own ship", "Ship track", false);

        await page.ClickAsync("Fit track (T)");

        await Assert.That(await passage.LastCallAsync("ZoomToBoat")).IsEmpty();
    }
}

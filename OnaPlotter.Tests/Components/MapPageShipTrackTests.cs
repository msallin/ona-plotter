using System.Globalization;
using System.Xml;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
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

        public MapPageFixture Page { get; } = new(MapEngineKind.Leaflet);
        private IReadOnlyList<JSRuntimeInvocation> _calls = [];
        public bool HistoryFails { get; set; }
        public int Fetches { get; private set; }

        private DateTime ServerNow => Page.Time.GetUtcNow().UtcDateTime - behind;

        private double LatitudeAt(DateTime server) => 40 + (server + behind - Start).TotalSeconds * DegreesPerSecond;

        private TrackPoint[]? History(string? timespan, string step)
        {
            Fetches++;
            if (HistoryFails) return null;
            var every = Span(step);
            var points = new List<TrackPoint>();
            var from = ServerNow - Span(timespan!);
            for (var at = new DateTime(from.Ticks / every.Ticks * every.Ticks, DateTimeKind.Utc); at <= ServerNow; at += every)
                if (at >= from) points.Add(new(at, LatitudeAt(at), 8, 1, null, null, null, null, null, null));
            return [.. points];
        }

        private static TimeSpan Span(string text) => text[0] == 'P' ? XmlConvert.ToTimeSpan(text)
            : int.Parse(text[..^1], CultureInfo.InvariantCulture)
                * text[^1] switch { 's' => TimeSpan.FromSeconds(1), 'm' => TimeSpan.FromMinutes(1), 'h' => TimeSpan.FromHours(1), _ => TimeSpan.FromDays(1) };

        public async Task<Passage> OpenAsync()
        {
            Page.Settings.ServerTrackVisible = true;
            Page.Settings.ServerTrackResolution = resolution;
            Page.Settings.ServerTrackDuration = Span(resolution) < TimeSpan.FromMinutes(5) ? "1h" : "1d";
            Page.Track.Answer = History;
            _calls = Page.RecordLeaflet();
            await Page.RenderAsync();
            await SendAsync($$"""{"name":"sk","version":"2.0.0","self":"vessels.self","timestamp":"{{Stamp}}"}""");
            return this;
        }

        private string Stamp => ServerNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        private Task SendAsync(string message) => Page.Cut.InvokeAsync(() => Page.Signalk.ProcessMessage(message));

        /// <summary>Sails on with a position every <see cref="Fix"/>.</summary>
        public async Task SailAsync(TimeSpan time)
        {
            for (var sailed = TimeSpan.Zero; sailed < time; sailed += Fix)
            {
                Page.Time.Advance(Fix);
                await SendAsync(string.Create(CultureInfo.InvariantCulture, $$$"""
                    {"context":"vessels.self","updates":[{"$source":"gps","timestamp":"{{{Stamp}}}","values":[
                     {"path":"navigation.position","value":{"latitude":{{{LatitudeAt(ServerNow)}}},"longitude":8}}]}]}
                    """));
            }
        }

        /// <summary>The lines on the chart, each from and to in seconds
        /// before now, the server's track first.</summary>
        public async Task<List<(double From, double To)>> DrawnAsync()
        {
            double[][] server = [];
            List<double[]> trail = [];
            await Page.Cut.InvokeAsync(() =>
            {
                foreach (var call in _calls)
                {
                    if (call.Identifier == "setServerTrack") server = (double[][])call.Arguments[0]!;
                    else if (call.Identifier == "clearServerTrack") server = [];
                    else if (call.Identifier == "setColoredTrack")
                        trail = [.. ((TrackPolylineRun[])call.Arguments[0]!).SelectMany(r => Lines([.. r.Coords.Select(c => c[0])]))];
                    else if (call.Arguments.OfType<FramePayload>().FirstOrDefault() is { Track: { } segment })
                        trail.Add([segment[3], segment[0]]);
                }
            });
            double boat = LatitudeAt(ServerNow);
            return [.. Lines([.. server.Select(c => c[0])]).Concat(trail)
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
    [Arguments("30m")]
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
}

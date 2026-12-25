using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// When the live trail is drawn anew, and from where. The boat sails north,
/// one degree per minute, so a latitude is a time in minutes.
/// </summary>
public class ShipTrackTests
{
    private sealed class ChartJs : IMapOverlaysJs
    {
        /// <summary>The first latitude of the drawn trail; null while it is
        /// empty.</summary>
        public double? TrailFrom { get; private set; }
        public int TrailsDrawn { get; private set; }

        public Task SetColoredTrackAsync(TrackPolylineRun[] runs)
        {
            TrailsDrawn++;
            TrailFrom = runs.Length == 0 ? null : Math.Round(runs[0].Coords[0][0], 6);
            return Task.CompletedTask;
        }

        public Task SetServerTrackAsync(double[][] coords, bool clipToBounds) => Task.CompletedTask;
        public Task ClearServerTrackAsync() => Task.CompletedTask;
        public Task SetServerTrackClipToBoundsAsync(bool enabled) => throw new NotSupportedException();
        public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity, double[]? bounds, int upscaleLevels, string attribution, bool overlay, string? vectorStyle = null) => throw new NotSupportedException();
        public Task RemoveChartLayerAsync(string id) => throw new NotSupportedException();
        public Task SetChartLayerOrderAsync(string[] orderedIds) => throw new NotSupportedException();
        public Task SetWeatherOverlayAsync(string tileUrl, double opacity) => throw new NotSupportedException();
        public Task SetWeatherOverlayOpacityAsync(double opacity) => throw new NotSupportedException();
        public Task ClearWeatherOverlayAsync() => throw new NotSupportedException();
        public Task SetChartFilterAsync(string cssFilter) => throw new NotSupportedException();
    }

    private sealed class HistoryApi : ITrackApi
    {
        /// <summary>The time of the track's last point by the server's clock.</summary>
        public Func<DateTime> End { get; set; } = () => Start;
        public Task Gate { get; set; } = Task.CompletedTask;
        public int Fetches { get; private set; }

        public async Task<TrackPoint[]?> GetServerTrackPointsAsync(
            DateTimeOffset? from, DateTimeOffset? to, string? timespan, string resolution = "30s",
            TrackFetchPathSet pathSet = TrackFetchPathSet.Rich, CancellationToken ct = default)
        {
            Fetches++;
            await Gate;
            return [At(End().AddMinutes(-1)), At(End())];
        }
    }

    private static readonly DateTime Start = TestClock.FixedUtcNow;
    private static readonly TimeSpan Sample = OwnTrackRecorder.SampleInterval;

    private readonly FakeTimeProvider _time = new(Start);
    private readonly ChartJs _chart = new();
    private readonly HistoryApi _history = new();
    private readonly TrackBuffer _local = new();
    private readonly MapFrameBuilder _frames = new();

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private ShipTrack New(TimeSpan serverBehind = default) => new(
        new ServerTrackController(_chart, _history, _time, _ => { }), _chart, _local, _frames, _time,
        serverUtc => Now - serverBehind - serverUtc);

    private static TrackPoint At(DateTime utc) =>
        new(utc, Minutes(utc), 8, 1, null, null, null, null, null);

    private static double Minutes(DateTime utc) => Math.Round((utc - Start).TotalMinutes, 6);

    /// <summary>Sails on, with a point and a tick every sample.</summary>
    private async Task SailAsync(ShipTrack track, TimeSpan time)
    {
        for (var sailed = TimeSpan.Zero; sailed < time; sailed += Sample)
        {
            _time.Advance(Sample);
            _local.Add(At(Now));
            await track.TickAsync();
        }
    }

    [Test]
    public async Task The_Trail_Is_Drawn_At_Once_And_Again_From_The_End_Of_The_Server_Track()
    {
        var track = New();
        await SailAsync(track, TimeSpan.FromMinutes(2));
        _history.End = () => Start.AddMinutes(1);
        var answer = new TaskCompletionSource();
        _history.Gate = answer.Task;

        var switched = track.ToggleAsync(true);
        await Assert.That(_chart.TrailFrom).IsEqualTo(Minutes(Start + Sample));

        answer.SetResult();
        await switched;
        await Assert.That(_chart.TrailFrom).IsEqualTo(1);
    }

    [Test]
    public async Task Hidden_It_Has_No_Trail_And_Draws_None()
    {
        var track = New();
        _history.End = () => Start;
        await track.ToggleAsync(true);
        await SailAsync(track, TimeSpan.FromMinutes(1));
        await Assert.That(track.Sailed).IsNotNull();

        await track.ToggleAsync(false);
        await Assert.That(_chart.TrailFrom).IsNull();
        await Assert.That(track.Sailed).IsNull();

        int drawn = _chart.TrailsDrawn, fetched = _history.Fetches;
        _time.Advance(TimeSpan.FromHours(2));
        await SailAsync(track, TimeSpan.FromMinutes(1));
        await Assert.That((_chart.TrailsDrawn, _history.Fetches)).IsEqualTo((drawn, fetched));
    }

    [Test]
    public async Task The_End_Of_The_Server_Track_Is_Placed_On_This_Devices_Clock()
    {
        var track = New(serverBehind: TimeSpan.FromMinutes(10));
        await SailAsync(track, TimeSpan.FromMinutes(3));
        // By the server's clock; here it was a minute ago.
        _history.End = () => Now.AddMinutes(-11);

        await track.ToggleAsync(true);
        await SailAsync(track, Sample);

        // Joined to the server's point, then only what came after it.
        await Assert.That(_chart.TrailFrom).IsEqualTo(-8);
    }

    [Test]
    public async Task The_Next_Segment_Goes_On_From_The_Newer_Of_The_Two_Ends()
    {
        var track = New();
        _local.Add(At(Now.AddSeconds(-4)));

        _history.End = () => Now.AddSeconds(-2);
        await track.ToggleAsync(true);
        await Assert.That(_frames.PrevLat).IsEqualTo(Minutes(Now.AddSeconds(-2)));

        _history.End = () => Now.AddSeconds(-6);
        await track.SetDurationAsync("6h");
        await Assert.That(_frames.PrevLat).IsEqualTo(Minutes(Now.AddSeconds(-4)));
    }

    [Test]
    public async Task A_Tick_Draws_The_Trail_Anew_Only_For_Its_First_Point_And_After_A_Hole()
    {
        var track = New();
        _history.End = () => Start.AddMinutes(-30);
        await track.ToggleAsync(true);
        int drawn = _chart.TrailsDrawn;

        await SailAsync(track, Sample);
        await Assert.That(_chart.TrailsDrawn).IsEqualTo(drawn + 1);
        await SailAsync(track, TimeSpan.FromSeconds(30));
        await Assert.That(_chart.TrailsDrawn).IsEqualTo(drawn + 1);

        _time.Advance(OwnTrackRecorder.MaxTrailGap);
        await SailAsync(track, Sample);
        await Assert.That(_chart.TrailsDrawn).IsEqualTo(drawn + 2);
    }

    [Test]
    public async Task A_Hole_Is_Filled_From_The_Server_Soon_And_The_Trail_Starts_There()
    {
        var track = New();
        _history.End = () => Now;
        await track.ToggleAsync(true);
        await SailAsync(track, TimeSpan.FromMinutes(1));

        _time.Advance(TimeSpan.FromMinutes(2));
        await SailAsync(track, Sample);

        await Assert.That(_history.Fetches).IsEqualTo(2);
        // The end is the newest point: no trail until the next one.
        await Assert.That(_chart.TrailFrom).IsNull();
    }

    [Test]
    public async Task A_Tick_Does_Not_Wait_For_The_Refresh()
    {
        var track = New();
        _history.End = () => Now;
        await track.ToggleAsync(true);
        await SailAsync(track, Sample);
        var answer = new TaskCompletionSource();
        _history.Gate = answer.Task;

        _time.Advance(ServerTrackController.MaxRefreshInterval);
        await Assert.That(track.TickAsync().IsCompleted).IsTrue();
        await Assert.That(_history.Fetches).IsEqualTo(2);

        int drawn = _chart.TrailsDrawn;
        answer.SetResult();
        await Assert.That(_chart.TrailsDrawn).IsEqualTo(drawn + 1);
    }

    [Test]
    public async Task Sailed_Begins_When_The_Track_Was_Switched_On()
    {
        var track = New();
        await SailAsync(track, TimeSpan.FromMinutes(30));
        await track.ToggleAsync(true);
        await SailAsync(track, TimeSpan.FromMinutes(5));

        var box = track.Sailed!.Value;
        await Assert.That(box.North).IsEqualTo(35);
        await Assert.That(box.South).IsEqualTo(30 - LiveTrail.ExtentLead.TotalMinutes).Within(1e-6);
    }

    [Test]
    public async Task A_New_Window_Or_Resolution_Draws_The_Trail_From_Its_End()
    {
        var track = New();
        await SailAsync(track, TimeSpan.FromMinutes(5));
        _history.End = () => Start.AddMinutes(1);
        await track.ToggleAsync(true);

        _history.End = () => Start.AddMinutes(2);
        await track.SetDurationAsync("6h");
        await Assert.That(_chart.TrailFrom).IsEqualTo(2);

        _history.End = () => Start.AddMinutes(3);
        await track.SetResolutionAsync("30s");
        await Assert.That(_chart.TrailFrom).IsEqualTo(3);
    }
}

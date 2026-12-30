using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.History;
using OnaPlotter.Models;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>Playback of a track: which point is shown when, and that nothing
/// plays on after its end, a pause or the strip's own.</summary>
public sealed class HistoryPlaybackTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
    private readonly RecordingLogger<HistoryPlayback> _log = new();
    private readonly BunitContext _ctx = new();
    private readonly List<int> _shown = [];
    private double _chosenSpeed;

    public HistoryPlaybackTests()
    {
        _ctx.Services.AddSingleton<TimeProvider>(_time);
        _ctx.Services.AddSingleton<ILogger<HistoryPlayback>>(_log);
    }

    public void Dispose() => _ctx.Dispose();

    private static TrackPoint[] Track(int points, int stepMinutes = 1) =>
        [.. Enumerable.Range(0, points).Select(i => new TrackPoint(
            TestClock.FixedUtcNow.AddMinutes(i * stepMinutes), 47 + i * 0.001, 8, 4, null, null, null, null, null))];

    private IRenderedComponent<HistoryPlayback> Render(TrackPoint[] track, int start = 0, double speed = 1, Action<int>? onShow = null) =>
        _ctx.Render<HistoryPlayback>(p => p
            .Add(x => x.Points, track)
            .Add(x => x.StartIndex, start)
            .Add(x => x.Speed, speed)
            .Add(x => x.SpeedChanged, s => _chosenSpeed = s)
            .Add(x => x.OnShow, onShow ?? _shown.Add));

    private static void Tap(IRenderedComponent<HistoryPlayback> cut, string button) =>
        cut.FindAll("button").Single(b => b.TextContent == button).Click();

    private static bool Offers(IRenderedComponent<HistoryPlayback> cut, string button) =>
        cut.FindAll("button").Any(b => b.TextContent == button && !b.HasAttribute("disabled"));

    private static string? Slider(IRenderedComponent<HistoryPlayback> cut) => cut.Find("input").GetAttribute("value");

    private void After(int milliseconds) => _time.Advance(TimeSpan.FromMilliseconds(milliseconds));

    [Test]
    public async Task It_Ends_At_The_Last_Point_And_Plays_On_From_An_Earlier_One_At_The_Same_Pace()
    {
        var cut = Render(Track(5));

        Tap(cut, "Play");
        await Assert.That(_shown).IsEmpty();
        After(5000);
        await Assert.That(_shown).IsEquivalentTo([1, 2, 3, 4], CollectionOrdering.Matching);
        await Assert.That(Offers(cut, "Play")).IsTrue();

        cut.Find("input").Input("1");
        Tap(cut, "Play");
        _shown.Clear();
        After(200);
        await Assert.That(_shown).IsEquivalentTo([2], CollectionOrdering.Matching);
        Tap(cut, "Pause");
        After(5000);
        await Assert.That(_shown).IsEquivalentTo([2], CollectionOrdering.Matching);
        await Assert.That(Slider(cut)).IsEqualTo("2");
    }

    [Test]
    public async Task A_Tick_On_Its_Way_When_Playback_Is_Paused_Shows_Nothing()
    {
        var cut = Render(Track(5));
        Tap(cut, "Play");

        // The renderer is held by the pause while the timer fires on another thread.
        await cut.InvokeAsync(() =>
        {
            if (!Task.Run(() => After(200)).Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("the timer did not fire");
            Tap(cut, "Pause");
        });
        await cut.InvokeAsync(() => { });

        await Assert.That(_shown).IsEmpty();
        await Assert.That(Slider(cut)).IsEqualTo("0");
    }

    [Test]
    public async Task Play_At_The_End_Starts_At_The_First_Point()
    {
        var cut = Render(Track(5), start: 4);

        Tap(cut, "Play");
        After(200);

        await Assert.That(_shown).IsEquivalentTo([0, 1], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0.5, 5)]
    [Arguments(1, 10)]
    [Arguments(2, 20)]
    [Arguments(5, 50)]
    [Arguments(10, 100)]
    public async Task A_Speed_Covers_Its_Multiple_Of_The_Points_In_At_Most_Ten_Steps_A_Second(double speed, int points)
    {
        var cut = Render(Track(200), speed: speed);

        Tap(cut, "Play");
        After(2000);

        // The last step may be on its way.
        await Assert.That(_shown[^1]).IsBetween(points - 2, points);
        await Assert.That(_shown.Count).IsLessThanOrEqualTo(20);
    }

    [Test]
    public async Task Steps_Of_Several_Points_End_On_The_Last()
    {
        var cut = Render(Track(8), speed: 10);

        Tap(cut, "Play");
        After(1000);

        await Assert.That(_shown).IsEquivalentTo([5, 7], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Chosen_Speed_Counts_At_Once_And_Is_Told(bool playing)
    {
        var cut = Render(Track(100));
        if (playing) Tap(cut, "Play");

        cut.Find("select").Change("10");
        After(100);

        await Assert.That(_chosenSpeed).IsEqualTo(10);
        await Assert.That(_shown).IsEquivalentTo(playing ? [5] : Array.Empty<int>());
        After(100);
        await Assert.That(_shown.Count).IsEqualTo(playing ? 2 : 0);
    }

    [Test]
    public async Task The_Steps_Stay_Within_The_Track()
    {
        var cut = Render(Track(14));
        await Assert.That((Offers(cut, "<<"), Offers(cut, "<"), Offers(cut, ">"), Offers(cut, ">>"))).IsEqualTo((false, false, true, true));

        foreach (string button in new[] { ">", ">>", ">>" }) Tap(cut, button);
        await Assert.That((Offers(cut, "<<"), Offers(cut, "<"), Offers(cut, ">"), Offers(cut, ">>"))).IsEqualTo((true, true, false, false));
        foreach (string button in new[] { "<", "<<", "<<" }) Tap(cut, button);

        await Assert.That(_shown).IsEquivalentTo([1, 11, 13, 12, 2, 0], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Another_Track_Stops_It_And_A_Render_With_The_Same_Does_Not()
    {
        var track = Track(50);
        var cut = Render(track);
        Tap(cut, "Play");

        cut.Render(p => p.Add(x => x.Points, track));
        After(200);
        await Assert.That(_shown).IsEquivalentTo([1], CollectionOrdering.Matching);

        cut.Render(p => p.Add(x => x.Points, Track(30)).Add(x => x.StartIndex, 3));
        After(5000);
        await Assert.That(_shown).IsEquivalentTo([1], CollectionOrdering.Matching);
        await Assert.That((Slider(cut), cut.Find("input").GetAttribute("max"))).IsEqualTo(("3", "29"));
    }

    [Test]
    public async Task Nothing_Plays_On_After_The_Strip_Has_Gone()
    {
        var cut = Render(Track(50));
        Tap(cut, "Play");

        await _ctx.DisposeComponentsAsync();
        After(5000);

        await Assert.That(_shown).IsEmpty();
    }

    [Test]
    public async Task A_Step_That_Fails_Is_Logged_And_The_Next_One_Comes()
    {
        var cut = Render(Track(50), onShow: i =>
        {
            _shown.Add(i);
            if (i == 1) throw new InvalidOperationException("no map");
        });
        Tap(cut, "Play");

        After(400);

        await Assert.That(_shown).IsEquivalentTo([1, 2], CollectionOrdering.Matching);
        await Assert.That(_log.Entries.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(24 * 60, "01:00", "01:00")]
    [Arguments(24 * 60 + 1, "2025-01-02 01:00", "2025-01-03 01:01")]
    public async Task The_Times_Are_The_Helms_And_Dated_Where_The_Clock_Is_Not_Enough(int minutes, string from, string to)
    {
        _time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromHours(13), "helm", "helm"));

        var cut = Render(Track(2, minutes));

        await Assert.That(cut.FindAll("span").Select(s => s.TextContent)).IsEquivalentTo([from, "2025-01-02 01:00", to], CollectionOrdering.Matching);
    }
}

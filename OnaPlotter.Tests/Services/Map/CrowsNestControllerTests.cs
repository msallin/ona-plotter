using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Pois;
using OnaPlotter.Tests.Startup;

namespace OnaPlotter.Tests.Services.Map;

public class CrowsNestControllerTests
{
    private static readonly CrowsNestPoint Marina = FakeCrowsNestNotesApi.Point("a", sources: "activecaptain");
    private static readonly CrowsNestPoint Ramp =
        FakeCrowsNestNotesApi.Point("r", CrowsNestType.BoatRamp, sources: "openseamap");

    private sealed class Rig : ICrowsNestLayer, IDisposable
    {
        public FakeCrowsNestNotesApi Api { get; } = new() { Points = FakeCrowsNestNotesApi.Answer(Marina, Ramp) };
        public FakeSettings Settings { get; } = new();
        public TimerAwareFakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public FakeSignalkClient Client { get; } = new();
        public CrowsNestPresence Presence { get; }
        public CrowsNestController Sut { get; }
        public List<string[]> Pushed { get; } = [];
        private readonly LoginStatusPoller _login;

        public Rig(params CrowsNestType[] ticked)
        {
            _login = new LoginStatusPoller(new LoginStatusPollerTests.FakeAuthApi(), new FakeBaseUrl(), Time,
                NullLogger<LoginStatusPoller>.Instance);
            Presence = new CrowsNestPresence(Api, new FakeSignalkClient(), _login, Time,
                NullLogger<CrowsNestPresence>.Instance);
            Presence.Refresh();
            foreach (var type in ticked) _ = Settings.SetCrowsNestAsync(type, true);
            var chart = new PoiChart(new FakeMapLayers(MapLayers.Silent with { CrowsNest = this }),
                NullLogger<PoiChart>.Instance);
            Sut = new CrowsNestController(Api, Presence, chart, Settings, Client, Time,
                NullLogger<CrowsNestController>.Instance);
        }

        /// <summary>The layer fails at points.</summary>
        public bool IsBroken { get; set; }

        void ICrowsNestLayer.SetPoints(CrowsNestMark[] marks)
        {
            if (IsBroken && marks.Length > 0) throw new InvalidOperationException("layer");
            Pushed.Add([.. marks.Select(m => m.Point.Id).Order()]);
        }

        public string[] Drawn => Pushed is [.., var last] ? last : [];

        /// <summary>A view 0.2 degrees each way, left alone for the
        /// debounce.</summary>
        public void Show(double west = -74.6, double south = 40.4) =>
            Sut.OnBoundsChanged(west, south, west + 0.2, south + 0.2, 12);

        /// <summary>Loads the view and its repeat.</summary>
        public async Task LoadAsync()
        {
            Show();
            Time.Advance(MarinePoiController.FetchDebounce);
            await Time.WaitForTimerAsync(CrowsNestController.RepeatAfter, 1);
            Time.Advance(CrowsNestController.RepeatAfter);
            await Eventually.Is(() => Api.Boxes.Count == 2);
        }

        public void Dispose()
        {
            Presence.Dispose();
            _login.Dispose();
        }
    }

    [Test]
    public async Task With_Nothing_Ticked_Nothing_Is_Asked_For()
    {
        using var rig = new Rig();

        rig.Show();

        await Assert.That(rig.Time.TimersCreated).IsEqualTo(0);
        await Assert.That(rig.Drawn).IsEmpty();
    }

    [Test]
    public async Task A_View_Is_Loaded_With_A_Margin_And_Repeated_Once()
    {
        using var rig = new Rig(CrowsNestType.Marina);

        await rig.LoadAsync();

        var box = rig.Api.Boxes[0];
        await Assert.That(box.West).IsEqualTo(-74.7).Within(1e-9);
        await Assert.That(box.North).IsEqualTo(40.7).Within(1e-9);
        await Assert.That(rig.Drawn).IsEquivalentTo(["a"]);
        await Assert.That(rig.Sut.Status).IsEqualTo(CrowsNestStatus.Ready);
        // The debounce and the wait for the repeat: no third request is due.
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(2);

        // A move within the margin asks nothing, and a tick only filters.
        rig.Show(-74.55);
        await rig.Settings.SetCrowsNestAsync(CrowsNestType.BoatRamp, true);
        rig.Sut.OnSettingsChanged();
        await Assert.That(rig.Drawn).IsEquivalentTo(["a", "r"]);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(2);
    }

    [Test]
    public async Task A_View_Too_Large_Is_Not_Asked_For_And_Keeps_What_Is_Drawn()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        await rig.LoadAsync();

        rig.Sut.OnBoundsChanged(-76, 39, -73, 42, 8);

        await Assert.That(rig.Sut.Status).IsEqualTo(CrowsNestStatus.ZoomIn);
        await Assert.That(rig.Drawn).IsEquivalentTo(["a"]);
        await Assert.That(rig.Api.Boxes.Count).IsEqualTo(2);

        rig.Show();
        await Assert.That(rig.Sut.Status).IsEqualTo(CrowsNestStatus.Ready);
    }

    [Test]
    public async Task A_Failure_Keeps_The_Points_And_Is_Tried_Again_Doubling_Until_It_Succeeds()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        await rig.LoadAsync();
        rig.Api.Points = ApiResult<CrowsNestAnswer>.Fail("HTTP 503", 503);

        rig.Show(-70);
        rig.Time.Advance(MarinePoiController.FetchDebounce);
        await rig.Time.WaitForTimerAsync(CrowsNestController.FirstRetry, 1);
        await Assert.That(rig.Sut.Status).IsEqualTo(CrowsNestStatus.Failed);
        await Assert.That(rig.Drawn).IsEquivalentTo(["a"]);

        rig.Time.Advance(CrowsNestController.FirstRetry);
        await rig.Time.WaitForTimerAsync(CrowsNestController.FirstRetry * 2, 1);
        rig.Api.Points = FakeCrowsNestNotesApi.Answer(FakeCrowsNestNotesApi.Point("b", lon: -69.9));
        rig.Time.Advance(CrowsNestController.FirstRetry * 2);
        await rig.Time.WaitForTimerAsync(CrowsNestController.RepeatAfter, 2);
        await Assert.That(rig.Drawn).IsEquivalentTo(["b"]);

        // The repeat fails: the points are fresh, so nothing is said, and the
        // count of failures began anew.
        rig.Api.Points = ApiResult<CrowsNestAnswer>.Fail("HTTP 503", 503);
        rig.Time.Advance(CrowsNestController.RepeatAfter);
        await rig.Time.WaitForTimerAsync(CrowsNestController.FirstRetry, 2);
        await Assert.That(rig.Sut.Status).IsEqualTo(CrowsNestStatus.Ready);
    }

    [Test]
    public async Task A_404_Asks_Whether_The_Plugin_Is_Still_There_And_Its_Return_Loads_Again()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        await rig.LoadAsync();
        rig.Api.Points = ApiResult<CrowsNestAnswer>.Fail("HTTP 404", 404);
        rig.Api.Presence = ApiResult<bool>.Ok(false);

        rig.Show(-70);
        rig.Time.Advance(MarinePoiController.FetchDebounce);
        await Eventually.Is(() => !rig.Presence.IsPresent);
        await Eventually.Is(() => rig.Drawn.Length == 0);

        rig.Api.Presence = ApiResult<bool>.Ok(true);
        rig.Api.Points = FakeCrowsNestNotesApi.Answer(FakeCrowsNestNotesApi.Point("b", lon: -69.9));
        rig.Presence.Refresh();
        rig.Time.Advance(MarinePoiController.FetchDebounce);
        await Eventually.Is(() => rig.Drawn is ["b"]);
    }

    [Test]
    public async Task A_Disposed_Controller_Draws_Nothing_More()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        rig.Api.Gate = new();
        rig.Show();
        rig.Time.Advance(MarinePoiController.FetchDebounce);
        await Eventually.Is(() => rig.Api.Boxes.Count == 1);
        int pushes = rig.Pushed.Count;

        await rig.Sut.DisposeAsync();
        rig.Api.Gate.SetResult(FakeCrowsNestNotesApi.Answer(Marina));
        rig.Show(-70);

        await Assert.That(rig.Api.LastPointsToken.IsCancellationRequested).IsTrue();
        await Assert.That(rig.Pushed.Count).IsEqualTo(pushes);
    }

    [Test]
    public async Task A_Repeat_Lost_To_Another_View_Is_Made_On_The_Way_Back()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        rig.Show();
        rig.Time.Advance(MarinePoiController.FetchDebounce);
        await rig.Time.WaitForTimerAsync(CrowsNestController.RepeatAfter, 1);
        rig.Sut.OnBoundsChanged(-76, 39, -73, 42, 8);
        rig.Time.Advance(TimeSpan.FromMinutes(20));

        rig.Show();
        rig.Time.Advance(MarinePoiController.FetchDebounce);

        await Eventually.Is(() => rig.Api.Boxes.Count == 2);
        await Assert.That(rig.Api.Boxes[1]).IsEqualTo(rig.Api.Boxes[0]);
        await Assert.That(rig.Drawn).IsEquivalentTo(["a"]);
    }

    [Test]
    public async Task A_Cut_Answer_Is_Asked_For_Again_Only_For_A_Clearly_Smaller_Box()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        rig.Api.Points = ApiResult<CrowsNestAnswer>.Ok(FakeCrowsNestNotesApi.Answer(Marina).Value! with { IsCut = true });
        await rig.LoadAsync();
        await Assert.That(rig.Sut.Status).IsEqualTo(CrowsNestStatus.Cut);

        rig.Show(-74.55);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(2);

        rig.Sut.OnBoundsChanged(-74.55, 40.45, -74.5, 40.5, 14);
        rig.Time.Advance(MarinePoiController.FetchDebounce);

        await Eventually.Is(() => rig.Api.Boxes.Count == 3);
        await Assert.That(rig.Api.Boxes[2].North - rig.Api.Boxes[2].South).IsEqualTo(0.1).Within(1e-9);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task After_Long_Failing_A_Link_Or_A_New_View_Asks_Soon(bool byLink)
    {
        using var rig = new Rig(CrowsNestType.Marina);
        rig.Api.Points = ApiResult<CrowsNestAnswer>.Fail("HTTP 503", 503);
        rig.Show();
        rig.Time.Advance(MarinePoiController.FetchDebounce);
        for (int failure = 1; failure <= 7; failure++)
        {
            var wait = TimeSpan.FromSeconds(Math.Min(300, 10 << (failure - 1)));
            // The longest wait comes twice.
            await rig.Time.WaitForTimerAsync(wait, failure == 7 ? 2 : 1);
            if (failure < 7) rig.Time.Advance(wait);
        }
        rig.Api.Points = FakeCrowsNestNotesApi.Answer(Marina);

        if (byLink) rig.Client.Connect();
        else
        {
            rig.Show(-74.55);
            rig.Time.Advance(MarinePoiController.FetchDebounce);
            // Not with every move.
            await Assert.That(rig.Api.Boxes.Count).IsEqualTo(7);
            rig.Time.Advance(CrowsNestController.FirstRetry);
        }

        await Eventually.Is(() => rig.Drawn is ["a"]);
        await Assert.That(rig.Api.Boxes.Count).IsEqualTo(8);
    }

    [Test]
    public async Task An_Answer_For_A_View_Left_Behind_Is_Not_Drawn()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        var late = rig.Api.Gate = new();
        rig.Show();
        rig.Time.Advance(MarinePoiController.FetchDebounce);
        await Eventually.Is(() => rig.Api.Boxes.Count == 1);
        int pushes = rig.Pushed.Count;

        rig.Show(-70);
        late.SetResult(FakeCrowsNestNotesApi.Answer(Marina));

        await Assert.That(rig.Pushed.Count).IsEqualTo(pushes);
    }

    [Test]
    public async Task Points_Are_Asked_For_Again_After_A_Sleep()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        await rig.LoadAsync();

        // The monotonic clock stood still.
        rig.Time.AdjustTime(TestClock.FixedUtcNow.AddHours(10));
        rig.Show();
        rig.Time.Advance(MarinePoiController.FetchDebounce);

        await Eventually.Is(() => rig.Api.Boxes.Count == 3);
    }

    [Test]
    public async Task A_Draw_That_Fails_Leaves_The_Status_And_The_Repeat()
    {
        using var rig = new Rig(CrowsNestType.Marina);
        rig.IsBroken = true;

        await rig.LoadAsync();

        await Assert.That(rig.Sut.Status).IsEqualTo(CrowsNestStatus.Ready);
    }

    // Held points against an answer of one source, activecaptain, for the box.
    [Test]
    // A silent source's point stays, an answering source's missing one goes.
    [Arguments("openseamap", 40.5, -74.5, true)]
    [Arguments("activecaptain", 40.5, -74.5, false)]
    // Of two sources, one answered.
    [Arguments("openseamap,activecaptain", 40.5, -74.5, false)]
    [Arguments("openseamap", 41.5, -74.5, false)]
    public async Task Combine_Keeps_What_No_Answering_Source_Has(string sources, double lat, double lon, bool stays)
    {
        var held = FakeCrowsNestNotesApi.Point("held", lat: lat, lon: lon, sources: sources);

        var points = CrowsNestController.Combine([held], FakeCrowsNestNotesApi.Answer(Marina).Value!,
            new GeoBounds(40, -75, 41, -74));

        await Assert.That(points.Contains(held)).IsEqualTo(stays);
        await Assert.That(points).Contains(Marina);
    }

    [Test]
    public async Task A_Cut_Answer_Takes_No_Held_Hazard_Off()
    {
        var hazard = FakeCrowsNestNotesApi.Point("h", CrowsNestType.Hazard, sources: "activecaptain");

        var points = CrowsNestController.Combine([hazard], FakeCrowsNestNotesApi.Answer(Marina).Value! with { IsCut = true },
            new GeoBounds(40, -75, 41, -74));

        await Assert.That(points).Contains(hazard);
    }

    [Test]
    public async Task Combine_Reads_A_Box_Across_The_Antimeridian()
    {
        var east = FakeCrowsNestNotesApi.Point("east", lat: -17, lon: -179.9);

        var points = CrowsNestController.Combine([east], FakeCrowsNestNotesApi.Answer().Value!,
            new GeoBounds(-18, 179.5, -16, 180.5));

        await Assert.That(points).IsEquivalentTo([east]);
    }
}

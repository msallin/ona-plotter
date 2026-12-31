using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Weather;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// The tidal current on the chart (<see cref="CurrentOverlayController"/>) as
/// the page drives it, through <see cref="ForecastOverlays"/>: that it never
/// shows another hour than the bar says, what it asks the server for and when,
/// and what it tells the helm. What it shares with the wind is in
/// <see cref="ForecastOverlaysTests"/>.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class CurrentOverlayTests
{
    private const double Zoom = 9;
    private static readonly GeoBounds View = new(54, 9.5, 54.6, 10.7);
    private static readonly DateTime Noon = TestClock.FixedUtcNow;
    private static readonly TimeSpan Settle = CurrentOverlayController.SettleTime;

    /// <summary>The chart's layer: what it shows now.</summary>
    private sealed class CurrentLayer : ICurrentLayer
    {
        public FlowSymbol[] Shown { get; private set; } = [];
        public Exception? Failure { get; set; }

        public void Set(IReadOnlyList<FlowSymbol> symbols)
        {
            if (Failure is not null) throw Failure;
            Shown = [.. symbols];
        }

        public void Clear() => Shown = [];
        public void SetUnits(UnitSystem units) { }
    }

    private sealed class Rig
    {
        public FakeTimeProvider Clock { get; }
        public FakeCurrentsApi Api { get; } = new();
        public CurrentLayer Layer { get; } = new();
        public FakePageVisibility Page { get; } = new();
        public ForecastOverlays Overlays { get; }
        public List<ForecastState> States { get; } = [];

        /// <param name="minute">Minutes past noon at the start.</param>
        public Rig(int minute = 0)
        {
            Clock = new FakeTimeProvider(TestClock.FixedUtcNow.AddMinutes(minute));
            // The current of a time n minutes after noon is n m/s.
            Api.Grid = (area, time) => FakeCurrentsApi.Ok(new TidalCurrent((area.South + area.North) / 2, (area.West + area.East) / 2,
                (float)(time - Noon).TotalMinutes, 2));
            Overlays = new ForecastOverlays(new FakeMapLayers(MapLayers.Silent with { Current = Layer }),
                new PointForecastSource(new FakeWeatherApi(), new PointForecastCache(Clock), Clock), new WeatherForecastStore(),
                new TidalCurrentSource(Api, new FakeBaseUrl(), Clock), Page, Clock, NullLogger<ForecastOverlays>.Instance);
            Overlays.Current.StatusChanged += () => States.Add(State);
        }

        public Rig On()
        {
            Overlays.SetView(View, Zoom);
            Overlays.SetCurrent(true);
            return this;
        }

        public void Move(double east, double height = 0) =>
            Overlays.SetView(View with { West = View.West + east, East = View.East + east, North = View.North + height }, Zoom);

        public void Choose(int step)
        {
            Overlays.Time.Choose(step);
            Clock.Advance(Settle);
        }

        /// <summary>Lets the time go by as a clock does: an advance in one go
        /// has every timer find itself late.</summary>
        public void Wait(TimeSpan time)
        {
            for (var step = TimeSpan.FromSeconds(1); time > step; time -= step) Clock.Advance(step);
            Clock.Advance(time);
        }

        public void Fail(int? status) => Api.Grid = (_, _) => FakeCurrentsApi.Fail(status);

        /// <summary>Holds the answers back until <see cref="Answer"/>.</summary>
        public void Hold() => Api.Pending = new HeldAnswers();

        public async Task Answer()
        {
            var pending = Api.Pending!;
            Api.Pending = null;
            pending.SetResult();
            await Eventually.Is(() => State != ForecastState.Loading);
        }

        public ForecastState State => Overlays.Current.Status.State;
        public int Asked => Api.Calls.Count;
        /// <summary>The minutes after noon the shown currents are of; null
        /// without any.</summary>
        public float? Shown => Layer.Shown is [var only] ? only.SpeedMs : null;
    }

    // --- What is shown ------------------------------------------------------------------------------

    [Test]
    public async Task It_Shows_The_Current_Of_The_Last_Ten_Minutes_Or_Of_The_Hour_Chosen()
    {
        var rig = new Rig(minute: 17).On();
        await Assert.That((rig.Shown, rig.State, rig.Asked)).IsEqualTo((10f, ForecastState.Ready, 1));
        var (area, _, places) = rig.Api.Calls[0];
        await Assert.That((Math.Round(area.West, 6), Math.Round(area.East, 6))).IsEqualTo((9.2, 11.0));
        await Assert.That(places).IsBetween(CurrentBox.FewestPoints, CurrentBox.MostPoints);

        rig.Choose(2);
        await Assert.That((rig.Shown, rig.State, rig.Asked)).IsEqualTo((120f, ForecastState.Ready, 2));

        // What is held asks nothing.
        rig.Choose(0);
        rig.Choose(2);
        await Assert.That((rig.Shown, rig.Asked)).IsEqualTo((120f, 2));

        rig.Overlays.SetCurrent(false);
        await Assert.That((rig.Shown, rig.State, rig.Overlays.AnyEnabled)).IsEqualTo((null, ForecastState.Off, false));
    }

    [Test]
    public async Task Another_Hour_Is_Never_Shown_While_The_Chosen_One_Is_On_Its_Way()
    {
        var rig = new Rig().On();
        rig.Hold();

        rig.Overlays.Time.Choose(1);
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((null, ForecastState.Loading));
        rig.Clock.Advance(Settle);
        await Assert.That((rig.Shown, rig.State, rig.Asked)).IsEqualTo((null, ForecastState.Loading, 2));

        await rig.Answer();
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((60f, ForecastState.Ready));
    }

    [Test]
    public async Task Now_Goes_On_With_The_Clock_And_The_Last_One_Bridges_The_Wait()
    {
        var rig = new Rig().On();
        rig.Hold();
        rig.Wait(ForecastTime.Tick + Settle);
        await Assert.That((rig.Shown, rig.State, rig.Api.Calls[^1].TimeUtc)).IsEqualTo((0f, ForecastState.Loading, Noon.AddMinutes(10)));

        await rig.Answer();
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((10f, ForecastState.Ready));
    }

    [Test]
    public async Task Without_A_Link_The_Last_Current_Goes_When_It_Is_Too_Old_For_Now()
    {
        var rig = new Rig().On();
        rig.Choose(1);
        rig.Choose(0);
        rig.Overlays.SetConnected(false);
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((0f, ForecastState.Stale));

        rig.Wait(ForecastTime.Tick);
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((0f, ForecastState.Stale));
        rig.Wait(ForecastTime.Tick);
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((null, ForecastState.NotLoaded));

        // An hour that was seen before is right for its time.
        rig.Choose(1);
        await Assert.That((rig.Shown, rig.State, rig.Asked)).IsEqualTo((60f, ForecastState.Stale, 2));
        await Assert.That(rig.Overlays.Current.Status.FetchedUtc).IsEqualTo(Noon + Settle);
    }

    [Test]
    public async Task The_Last_Current_Stands_For_Now_Only_So_Long_After_Its_Time()
    {
        var rig = new Rig().On();
        rig.Overlays.SetConnected(false);

        rig.Wait(CurrentOverlayController.NowLastsFor - ForecastTime.Tick);
        await Assert.That(rig.Shown).IsEqualTo(0f);
        rig.Wait(ForecastTime.Tick);
        await Assert.That(rig.Shown).IsNull();
    }

    [Test]
    public async Task No_Current_In_View_Is_Told_From_None_At_All()
    {
        var rig = new Rig();
        rig.Api.Grid = (area, _) => FakeCurrentsApi.Ok(new TidalCurrent(area.South, area.West, 1, 1));
        rig.On();
        await Assert.That((rig.State, rig.Layer.Shown.Length)).IsEqualTo((ForecastState.NoneInView, 1));

        rig.Move(-0.29);
        await Assert.That(rig.State).IsEqualTo(ForecastState.NoneInView);
        rig.Overlays.SetView(View with { South = 53.86, West = 9.21 }, Zoom);
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.NoneInView, 1));
        rig.Overlays.SetView(View with { South = 53.85, West = 9.2 }, Zoom);
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.Ready, 1));

        // Past the end of the data.
        rig.Api.Grid = (_, _) => FakeCurrentsApi.Ok();
        rig.Choose(40);
        await Assert.That((rig.State, rig.Layer.Shown.Length)).IsEqualTo((ForecastState.NoForecast, 0));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Data_That_Is_Downloaded_Meanwhile_Shows_Soon(bool anyBeside)
    {
        var rig = new Rig();
        rig.Api.Grid = (area, _) => anyBeside ? FakeCurrentsApi.Ok(new TidalCurrent(area.South, area.West, 1, 1)) : FakeCurrentsApi.Ok();
        rig.On();
        rig.States.Clear();
        rig.Wait(CurrentOverlayController.RefreshNothingAfter - TimeSpan.FromSeconds(1));
        await Assert.That(rig.Asked).IsEqualTo(1);

        rig.Api.Grid = (_, _) => FakeCurrentsApi.Ok(new TidalCurrent(54.3, 10.1, 3, 1));
        rig.Wait(TimeSpan.FromSeconds(1));
        await Assert.That((rig.Shown, rig.Asked)).IsEqualTo((3f, 2));
        await Assert.That(rig.States).IsEquivalentTo([ForecastState.Ready]);
    }

    [Test]
    public async Task Switched_On_Before_The_Chart_Has_Reported_A_View_It_Waits_For_One()
    {
        var rig = new Rig();
        rig.Overlays.SetCurrent(true);
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.Loading, 0));

        rig.Overlays.SetView(View, Zoom);

        await Assert.That((rig.Shown, rig.State, rig.Asked)).IsEqualTo((0f, ForecastState.Ready, 1));
    }

    [Test]
    public async Task Every_Current_In_View_Is_Drawn()
    {
        var rig = new Rig();
        rig.Api.Grid = (_, _) => FakeCurrentsApi.Ok(new TidalCurrent(54.2, 10, 1, 1), new TidalCurrent(54.4, 10.2, 2, 1));

        rig.On();

        await Assert.That(rig.Layer.Shown.Select(s => s.SpeedMs)).IsEquivalentTo([1f, 2f]);
    }

    [Test]
    public async Task The_Current_Of_A_Chosen_Hour_Goes_When_It_Is_A_Day_Old()
    {
        var rig = new Rig().On();
        rig.Choose(30);
        rig.Overlays.SetConnected(false);

        rig.Clock.Advance(CurrentOverlayController.KeepFor);

        await Assert.That((rig.Shown, rig.State)).IsEqualTo((null, ForecastState.NotLoaded));
    }

    // --- What is asked for --------------------------------------------------------------------------

    [Test]
    public async Task A_Small_Pan_Asks_Nothing_And_A_Far_One_Keeps_The_Arrows_Until_The_Answer()
    {
        var rig = new Rig().On();
        rig.Move(0.2);
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.Ready, 1));

        rig.Hold();
        rig.Move(0.5);
        await Assert.That((rig.Shown, rig.State, rig.Asked)).IsEqualTo((0f, ForecastState.Loading, 2));
        await rig.Answer();
        await Assert.That(rig.Layer.Shown.Single().Lon).IsEqualTo(10.6).Within(1e-9);

        // Back where it came from: held.
        rig.Move(0);
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.Ready, 2));
        await Assert.That(rig.Layer.Shown.Single().Lon).IsEqualTo(10.1).Within(1e-9);
    }

    [Test]
    public async Task A_Drag_Of_The_Slider_Asks_For_The_Hour_It_Ends_On()
    {
        var rig = new Rig().On();
        for (int step = 1; step <= 5; step++)
        {
            rig.Overlays.Time.Choose(step);
            rig.Clock.Advance(Settle / 2);
        }
        await Assert.That(rig.Asked).IsEqualTo(1);
        rig.Clock.Advance(Settle / 2);
        await Assert.That((rig.Asked, rig.Shown)).IsEqualTo((2, 300f));
    }

    [Test]
    public async Task One_Request_At_A_Time_And_The_Last_Wish_Wins()
    {
        var rig = new Rig();
        rig.Hold();
        rig.On();
        // Still wanted after a small pan.
        rig.Move(0.1);
        await Assert.That((rig.Asked, rig.Api.Cancelled)).IsEqualTo((1, 0));

        rig.Move(3);
        await Assert.That((rig.Asked, rig.Api.Cancelled)).IsEqualTo((2, 1));
        rig.Choose(1);
        await Assert.That((rig.Asked, rig.Api.Cancelled)).IsEqualTo((3, 2));

        await rig.Answer();
        await Assert.That((rig.Shown, rig.State, rig.Asked)).IsEqualTo((60f, ForecastState.Ready, 3));
        await Assert.That(rig.Layer.Shown.Single().Lon).IsEqualTo(13.1).Within(1e-9);
    }

    [Test]
    public async Task An_Old_Frame_Is_Asked_For_Again_And_Stays_Meanwhile()
    {
        // Due between two ticks of the clock.
        var rig = new Rig(minute: 5).On();
        rig.Choose(5);
        int asked = rig.Asked;
        rig.Wait(CurrentOverlayController.RefreshAfter - ForecastTime.Tick);
        await Assert.That(rig.Asked).IsEqualTo(asked);

        rig.Fail(null);
        rig.Wait(ForecastTime.Tick + TimeSpan.FromSeconds(1));
        await Assert.That(rig.Asked).IsGreaterThan(asked);
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((300f, ForecastState.Stale));
    }

    [Test]
    public async Task A_Hidden_Page_Asks_Nothing_And_Shows_The_Right_Time_When_It_Is_Seen()
    {
        var rig = new Rig().On();
        rig.Page.OnHidden!(true);
        rig.Wait(TimeSpan.FromHours(2));
        // Nor for a chart that is moved meanwhile.
        rig.Move(5);
        await Assert.That(rig.Asked).IsEqualTo(1);
        rig.Move(0);

        rig.Hold();
        rig.Page.OnHidden(false);
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((null, ForecastState.Loading));
        rig.Clock.Advance(Settle);
        await rig.Answer();
        await Assert.That((rig.Shown, rig.State)).IsEqualTo((120f, ForecastState.Ready));
    }

    [Test]
    public async Task Off_Or_Gone_It_Gives_Its_Request_Up()
    {
        var rig = new Rig();
        rig.Hold();
        rig.On();
        rig.Overlays.SetCurrent(false);
        rig.Overlays.SetCurrent(true);
        rig.Overlays.Dispose();
        await Assert.That((rig.Asked, rig.Api.Cancelled)).IsEqualTo((2, 2));

        rig.Api.Pending = null;
        rig.Overlays.SetConnected(false);
        rig.Overlays.SetConnected(true);
        rig.Wait(TimeSpan.FromHours(1));
        await Assert.That((rig.Asked, rig.Shown)).IsEqualTo((2, null));
    }

    // --- Failures -----------------------------------------------------------------------------------

    [Test]
    [Arguments(404, ForecastState.NoProvider)]
    [Arguments(503, ForecastState.NoData)]
    public async Task A_Plugin_That_Has_Nothing_Is_Asked_Again_Ever_More_Rarely_Until_It_Has(int status, ForecastState state)
    {
        var rig = new Rig();
        rig.Fail(status);
        rig.On();
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((state, 1));

        // Another time or place does not change that.
        rig.Choose(3);
        rig.Move(5);
        await Assert.That(rig.Asked).IsEqualTo(1);

        rig.Wait(TimeSpan.FromHours(3));
        int asked = rig.Asked;
        await Assert.That(asked).IsBetween(20, 26);
        rig.Wait(CurrentOverlayController.BackoffMax);
        await Assert.That(rig.Asked).IsEqualTo(asked + 1);
        await Assert.That(rig.States).IsEquivalentTo([state]);

        rig.Api.Grid = (_, _) => FakeCurrentsApi.Ok(new TidalCurrent(54.3, 15.1, 1, 1));
        rig.Wait(CurrentOverlayController.BackoffMax + Settle);
        await Assert.That((rig.State, rig.Layer.Shown.Length)).IsEqualTo((ForecastState.Ready, 1));
    }

    [Test]
    [Arguments(404)]
    [Arguments(503)]
    public async Task A_Helm_Who_Comes_Back_To_The_Page_Need_Not_Wait(int status)
    {
        var rig = new Rig();
        rig.Fail(status);
        rig.On();
        rig.Wait(TimeSpan.FromMinutes(31));
        int asked = rig.Asked;
        rig.States.Clear();

        rig.Page.OnHidden!(true);
        rig.Api.Grid = (_, _) => FakeCurrentsApi.Ok(new TidalCurrent(54.3, 10.1, 3, 1));
        rig.Page.OnHidden(false);
        rig.Wait(Settle);

        await Assert.That((rig.Shown, rig.Asked)).IsEqualTo((3f, asked + 1));
        await Assert.That(rig.States).IsEquivalentTo([ForecastState.Ready]);
    }

    [Test]
    public async Task A_Plugin_That_Goes_Takes_Its_Currents_With_It_And_The_Switch_Asks_At_Once()
    {
        var rig = new Rig().On();
        rig.Fail(404);
        rig.Choose(1);
        rig.Choose(0);
        await Assert.That((rig.State, rig.Shown)).IsEqualTo((ForecastState.NoProvider, null));

        int asked = rig.Asked;
        rig.Api.Grid = (_, _) => FakeCurrentsApi.Ok(new TidalCurrent(54.3, 10.1, 7, 1));
        rig.Overlays.SetCurrent(false);
        rig.Overlays.SetCurrent(true);
        rig.Choose(1);
        await Assert.That((rig.State, rig.Shown, rig.Asked)).IsEqualTo((ForecastState.Ready, 7f, asked + 1));
    }

    [Test]
    public async Task A_Failure_Is_Said_Until_A_Success_And_Another_Place_Is_Asked_For_At_Once()
    {
        var rig = new Rig().On();
        rig.States.Clear();
        rig.Fail(null);

        rig.Choose(1);
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.NotLoaded, 2));
        rig.Wait(CurrentOverlayController.BackoffMin);
        rig.Wait(CurrentOverlayController.BackoffMin * 2);
        await Assert.That(rig.Asked).IsEqualTo(4);

        rig.Move(3);
        await Assert.That(rig.Asked).IsEqualTo(5);
        // Its waits start anew.
        rig.Wait(CurrentOverlayController.BackoffMin);
        await Assert.That(rig.Asked).IsEqualTo(6);
        await Assert.That(rig.States).IsEquivalentTo([ForecastState.Loading, ForecastState.NotLoaded]);

        // What is held needs no server.
        rig.Move(0);
        rig.Choose(0);
        await Assert.That((rig.State, rig.Shown)).IsEqualTo((ForecastState.Ready, 0f));
    }

    [Test]
    public async Task A_Pan_That_Fails_Leaves_The_Old_Arrows_And_Says_So()
    {
        var rig = new Rig().On();
        rig.Fail(500);
        rig.Move(0.5);
        await Assert.That((rig.State, rig.Shown)).IsEqualTo((ForecastState.Incomplete, 0f));
        rig.Move(5);
        await Assert.That(rig.State).IsEqualTo(ForecastState.NotLoaded);
    }

    [Test]
    public async Task A_Reconnect_Drops_The_Old_Request_And_Every_Failure()
    {
        var rig = new Rig().On();
        rig.Fail(401);
        rig.Choose(1);
        await Assert.That(rig.State).IsEqualTo(ForecastState.LoginNeeded);
        rig.Wait(TimeSpan.FromMinutes(30) + Settle);
        await Assert.That(rig.Asked).IsEqualTo(2);

        rig.Hold();
        rig.Overlays.SetConnected(true);
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.Loading, 3));
        rig.Overlays.SetConnected(false);
        rig.Overlays.SetConnected(true);
        await Assert.That((rig.Asked, rig.Api.Cancelled)).IsEqualTo((4, 1));
    }

    [Test]
    public async Task A_Request_That_Ends_In_A_Fault_Is_A_Failed_One()
    {
        var rig = new Rig();
        rig.Api.Grid = (_, _) => throw new InvalidOperationException("simulated");

        rig.On();

        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.NotLoaded, 1));
        rig.Wait(CurrentOverlayController.BackoffMin - TimeSpan.FromSeconds(1));
        await Assert.That(rig.Asked).IsEqualTo(1);
        rig.Wait(TimeSpan.FromSeconds(1));
        await Assert.That(rig.Asked).IsEqualTo(2);
    }

    // The answer may be read already when the request is given up.
    [Test]
    public async Task A_Late_Answer_To_A_Request_That_Was_Given_Up_Changes_Nothing()
    {
        var rig = new Rig();
        rig.Api.Grid = (_, _) =>
        {
            rig.Api.Grid = (_, _) => FakeCurrentsApi.Ok();
            rig.Hold();
            rig.Move(3);
            return FakeCurrentsApi.Fail(500);
        };

        rig.On();

        await Assert.That((rig.State, rig.Asked, rig.Api.Cancelled)).IsEqualTo((ForecastState.Loading, 2, 0));
    }

    [Test]
    public async Task A_Chart_That_Fails_Stops_Neither_The_Clock_Nor_The_Wind()
    {
        var rig = new Rig().On();
        rig.Layer.Failure = new InvalidOperationException("no chart");
        rig.Wait(ForecastTime.Tick + Settle);

        rig.Layer.Failure = null;
        rig.Wait(ForecastTime.Tick + Settle);
        await Assert.That(rig.Shown).IsEqualTo(20f);
    }
}

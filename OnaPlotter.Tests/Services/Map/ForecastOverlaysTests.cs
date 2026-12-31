using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Weather;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// The wind on the chart (<see cref="WindOverlayController"/>) as the page
/// drives it, through <see cref="ForecastOverlays"/>: what it draws for a
/// view and a time, what it asks the server for and when it stops, and what
/// it tells the helm.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class ForecastOverlaysTests
{
    private const double Zoom = 9;
    // Less than whole steps of the lattice wide and high, so it takes the finer step.
    private static readonly GeoBounds View = new(54, 9.5, 54.59, 10.69);
    private static readonly GeoBounds Harbour = new(54.31, 10.09, 54.32, 10.11);
    private static readonly TimeSpan Refresh = WindOverlayController.RefreshAfter;

    /// <summary>The wind layer: what it shows now.</summary>
    private sealed class WindLayer : IFlowLayer
    {
        public FlowSymbol[] Shown { get; private set; } = [];
        public int Sets { get; private set; }
        public Exception? Failure { get; set; }
        /// <summary>What happens while it draws.</summary>
        public Action? OnSet { get; set; }

        public void Set(IReadOnlyList<FlowSymbol> symbols)
        {
            if (Failure is not null) throw Failure;
            OnSet?.Invoke();
            Sets++;
            Shown = [.. symbols];
        }

        public void Clear() => Shown = [];
    }

    private sealed class Rig
    {
        public FakeTimeProvider Clock { get; } = new(TestClock.FixedUtcNow);
        public FakeWeatherApi Api { get; } = new();
        public WeatherForecastStore Weather { get; } = new();
        public WindLayer Layer { get; } = new();
        public FakePageVisibility Page { get; } = new();
        public PointForecastSource Source { get; }
        public ForecastOverlays Overlays { get; }
        public List<ForecastStatus> Statuses { get; } = [];

        public Rig(bool provider = true)
        {
            Source = new PointForecastSource(Api, new PointForecastCache(Clock), Clock);
            if (provider) Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
            // The wind of hour n after the start is n m/s from n / 10 rad.
            Api.Forecast = (_, _, count) => Hours(count);
            Overlays = new ForecastOverlays(new FakeMapLayers(MapLayers.Silent with { Wind = Layer }), Source, Weather, new TidalCurrentSource(new FakeCurrentsApi(), new FakeBaseUrl(), Clock), Page,
                Clock, NullLogger<ForecastOverlays>.Instance);
            Overlays.Wind.StatusChanged += () => Statuses.Add(Overlays.Wind.Status);
        }

        public ApiResult<IReadOnlyList<WeatherPoint>> Hours(int count)
        {
            int from = (int)(Clock.GetUtcNow() - TestClock.FixedUtcNow).TotalHours;
            return ApiResult<IReadOnlyList<WeatherPoint>>.Ok([.. Enumerable.Range(from, count).Select(h =>
                new WeatherPoint(TestClock.FixedUtcNow.AddHours(h), WindSpeedMs: h, WindDirectionRad: h / 10.0))]);
        }

        public Rig On(GeoBounds? view = null)
        {
            Overlays.SetView(view ?? View, Zoom);
            Overlays.SetWind(true);
            return this;
        }

        public void Fail(int? status = 504, string? error = null) =>
            Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(status, error);

        public ForecastState State => Overlays.Wind.Status.State;
        public int Asked => Api.ForecastCalls.Count;
    }

    // --- What is drawn ------------------------------------------------------------------------

    [Test]
    public async Task The_Chart_Shows_The_Wind_Of_The_Time_Chosen_And_A_New_Time_Asks_Nothing()
    {
        var rig = new Rig().On();
        int asked = rig.Asked;
        await Assert.That(asked).IsBetween(8, ForecastLattice.MaxPoints);
        await Assert.That(rig.Api.ForecastCalls.Distinct().Count()).IsEqualTo(asked);
        await Assert.That(rig.Layer.Shown.All(s => s.SpeedMs == 0)).IsTrue();

        foreach (int step in (int[])[5, 48])
        {
            rig.Overlays.Time.Choose(step);
            await Assert.That(rig.Layer.Shown).Count().IsEqualTo(asked);
            await Assert.That(rig.Layer.Shown.All(s => s.SpeedMs == step && s.DirectionRad == (float)(step / 10.0))).IsTrue();
        }
        await Assert.That(rig.Asked).IsEqualTo(asked);
        await Assert.That(rig.Overlays.Wind.Status).IsEqualTo(new ForecastStatus(ForecastState.Ready, TestClock.FixedUtcNow));
    }

    [Test]
    public async Task The_Furthest_Hour_Is_There_Until_The_Refresh()
    {
        var rig = new Rig().On();
        // Offline from here: nothing newer comes.
        rig.Fail();
        rig.Clock.Advance(Refresh + TimeSpan.FromMinutes(50));

        rig.Overlays.Time.Choose(ForecastTime.MaxSteps);

        await Assert.That(rig.Layer.Shown.All(s => s.SpeedMs == ForecastTime.MaxSteps + 3)).IsTrue();
        await Assert.That(rig.Layer.Shown).IsNotEmpty();
    }

    [Test]
    public async Task A_Record_Without_A_Direction_Goes_To_The_Chart_And_One_Without_A_Speed_Does_Not()
    {
        var rig = new Rig();
        rig.Api.Forecast = (lat, _, _) => ApiResult<IReadOnlyList<WeatherPoint>>.Ok(
            [lat > 54.3 ? new WeatherPoint(TestClock.FixedUtcNow, WindSpeedMs: 1) : new WeatherPoint(TestClock.FixedUtcNow)]);

        rig.On();

        await Assert.That(rig.Layer.Shown).IsNotEmpty();
        await Assert.That(rig.Layer.Shown.All(s => s.Lat > 54.3 && float.IsNaN(s.DirectionRad))).IsTrue();
    }

    // What answers north of 54.3 and what south of it, and the state for it.
    [Test]
    [Arguments(5.0, 1.0, 5.0, 1.0, ForecastState.Ready)]
    [Arguments(5.0, 1.0, 1.0, double.NaN, ForecastState.Ready)] // a calm needs no direction
    [Arguments(5.0, 1.0, double.NaN, 1.0, ForecastState.Incomplete)] // no speed
    [Arguments(5.0, 1.0, 5.0, double.NaN, ForecastState.Incomplete)] // a wind without a direction
    [Arguments(5.0, double.NaN, 5.0, double.NaN, ForecastState.NoForecast)]
    public async Task A_Place_Without_Wind_To_Draw_Is_Not_All_Of_The_View(
        double northSpeed, double northDirection, double southSpeed, double southDirection, ForecastState state)
    {
        var rig = new Rig();
        rig.Api.Forecast = (lat, _, _) =>
        {
            var (speed, direction) = lat > 54.3 ? (northSpeed, northDirection) : (southSpeed, southDirection);
            return ApiResult<IReadOnlyList<WeatherPoint>>.Ok([new WeatherPoint(TestClock.FixedUtcNow,
                double.IsNaN(speed) ? null : speed, double.IsNaN(direction) ? null : direction)]);
        };

        rig.On();

        await Assert.That(rig.State).IsEqualTo(state);
    }

    [Test]
    public async Task A_Place_Whose_Provider_Says_Nothing_Is_Missing_From_The_View()
    {
        var rig = new Rig();
        rig.Api.Forecast = (lat, _, count) => lat > 54.3 ? rig.Hours(count) : ApiResult<IReadOnlyList<WeatherPoint>>.Ok([]);

        rig.On();

        await Assert.That(rig.State).IsEqualTo(ForecastState.Incomplete);
    }

    [Test]
    public async Task A_Harbour_Shows_The_Wind_Of_Its_Cells()
    {
        var rig = new Rig().On(Harbour);

        await Assert.That(rig.Asked).IsBetween(1, 4);
        await Assert.That(rig.Layer.Shown.Length).IsGreaterThan(rig.Asked);
    }

    [Test]
    public async Task Off_Takes_The_Wind_Off_The_Chart_And_On_Again_Shows_What_Is_Held_For_Now()
    {
        var rig = new Rig().On();
        int asked = rig.Asked, shown = rig.Layer.Shown.Length;
        rig.Overlays.Time.Choose(4);

        rig.Overlays.SetWind(false);
        await Assert.That(rig.Layer.Shown).IsEmpty();
        await Assert.That((rig.State, rig.Overlays.AnyEnabled)).IsEqualTo((ForecastState.Off, false));
        int sets = rig.Layer.Sets;
        rig.Overlays.SetView(Harbour, Zoom);
        rig.Clock.Advance(TimeSpan.FromMinutes(20));
        await Assert.That(rig.Layer.Sets).IsEqualTo(sets);

        rig.Overlays.SetView(View, Zoom);
        rig.Overlays.SetWind(true);
        await Assert.That(rig.Layer.Shown.Length).IsEqualTo(shown);
        await Assert.That((rig.Overlays.Time.Step, rig.Asked)).IsEqualTo((0, asked));
    }

    [Test]
    public async Task After_A_Pan_Each_Place_Has_The_Wind_Of_Its_Own_Cell_And_The_Age_Is_The_Oldest()
    {
        var rig = new Rig();
        // Each cell's wind tells where it was asked for.
        rig.Api.Forecast = (lat, lon, _) => ApiResult<IReadOnlyList<WeatherPoint>>.Ok(
            [new WeatherPoint(rig.Clock.GetUtcNow().UtcDateTime, WindSpeedMs: lat, WindDirectionRad: lon / 100)]);
        rig.On(View);
        rig.Clock.Advance(TimeSpan.FromHours(1));

        rig.Overlays.SetView(new GeoBounds(54.3, 10.1, 54.89, 11.29), Zoom);

        double half = ForecastLattice.CellDegrees / 2 + 1e-4;
        bool EachItsOwn() => rig.Layer.Shown.All(s => Math.Abs(s.SpeedMs - s.Lat) <= half && Math.Abs(s.DirectionRad * 100 - s.Lon) <= half);
        await Assert.That(EachItsOwn()).IsTrue();
        await Assert.That(rig.Overlays.Wind.Status.FetchedUtc).IsEqualTo(TestClock.FixedUtcNow);

        // Zoomed in, many places share a cell.
        rig.Overlays.SetView(Harbour, Zoom);

        await Assert.That(rig.Layer.Shown).IsNotEmpty();
        await Assert.That(EachItsOwn()).IsTrue();
    }

    // --- What is asked for ----------------------------------------------------------------------

    [Test]
    public async Task A_Forecast_That_Is_Off_Asks_Nothing_Also_When_The_Link_Comes_Back()
    {
        var rig = new Rig();
        rig.Overlays.SetView(View, Zoom);

        rig.Overlays.SetConnected(false);
        rig.Overlays.SetConnected(true);
        rig.Clock.Advance(TimeSpan.FromMinutes(20));

        await Assert.That((rig.Asked, rig.Layer.Sets)).IsEqualTo((0, 0));
    }

    [Test]
    public async Task A_Pan_Asks_For_The_New_Places_Only()
    {
        var rig = new Rig().On();
        int asked = rig.Asked;

        rig.Overlays.SetView(View with { West = View.West + 0.2, East = View.East + 0.2 }, Zoom);

        await Assert.That(rig.Asked).IsBetween(asked + 1, asked + asked / 2);
        await Assert.That(rig.Api.ForecastCalls.Skip(asked).All(c => c.Lon > View.East)).IsTrue();
    }

    [Test]
    public async Task A_Few_At_A_Time_The_Middle_First_And_Another_View_Goes_First()
    {
        var rig = new Rig();
        var answer = rig.Api.Pending = new HeldAnswers();
        rig.On();
        await Assert.That(rig.Asked).IsEqualTo(WindOverlayController.MaxInFlight);
        await Assert.That(rig.Api.ForecastCalls.All(c => Math.Abs(c.Lat - 54.3) < 0.15 && Math.Abs(c.Lon - 10.1) < 0.25)).IsTrue();
        await Assert.That(rig.State).IsEqualTo(ForecastState.Loading);

        // Far away: what is on its way lands in the cache, the rest is not asked for.
        var away = new GeoBounds(40, 3, 40.6, 4);
        rig.Overlays.SetView(away, Zoom);
        await Assert.That(rig.Asked).IsEqualTo(WindOverlayController.MaxInFlight);
        rig.Api.Pending = null;
        answer.SetResult();
        await Eventually.Is(() => rig.State == ForecastState.Ready);

        await Assert.That(rig.Api.ForecastCalls.Skip(WindOverlayController.MaxInFlight).All(c => c.Lat < 41)).IsTrue();
        await Assert.That(rig.Source.TryGetHeld(rig.Api.ForecastCalls[0].Lat, rig.Api.ForecastCalls[0].Lon, Refresh, out _)).IsTrue();
        await Assert.That(rig.Layer.Shown.All(s => s.Lat < 41)).IsTrue();
    }

    [Test]
    public async Task An_Old_Forecast_Is_Asked_For_Again_And_Stays_Meanwhile()
    {
        var rig = new Rig().On();
        int asked = rig.Asked, shown = rig.Layer.Shown.Length;
        var answer = rig.Api.Pending = new HeldAnswers();

        rig.Clock.Advance(Refresh);

        await Assert.That(rig.Asked).IsEqualTo(asked + WindOverlayController.MaxInFlight);
        await Assert.That((rig.State, rig.Layer.Shown.Length)).IsEqualTo((ForecastState.Ready, shown));
        rig.Api.Pending = null;
        answer.SetResult();
        await Eventually.Is(() => rig.Asked == 2 * asked && rig.Overlays.Wind.Status.FetchedUtc == TestClock.FixedUtcNow + Refresh);
    }

    [Test]
    public async Task A_Hidden_Page_Asks_Nothing_And_Catches_Up_When_It_Is_Seen()
    {
        var rig = new Rig().On();
        int asked = rig.Asked;
        rig.Overlays.Time.Choose(1);

        rig.Page.OnHidden!(true);
        rig.Clock.Advance(Refresh + TimeSpan.FromMinutes(1));
        await Assert.That(rig.Asked).IsEqualTo(asked);

        rig.Page.OnHidden(false);
        await Assert.That(rig.Asked).IsEqualTo(2 * asked);
        // The hour that was chosen has begun.
        await Assert.That(rig.Overlays.Time.ChosenUtc).IsNull();
    }

    [Test]
    public async Task Answers_That_Come_While_The_Page_Is_Hidden_Ask_For_Nothing_More()
    {
        var rig = new Rig();
        var answer = rig.Api.Pending = new HeldAnswers();
        rig.On();

        rig.Page.OnHidden!(true);
        rig.Api.Pending = null;
        answer.SetResult();

        await Assert.That(rig.Asked).IsEqualTo(WindOverlayController.MaxInFlight);
    }

    [Test]
    public async Task The_Hour_Chosen_Stays_For_A_Second_Forecast_And_Goes_With_The_Last()
    {
        var rig = new Rig().On();
        rig.Overlays.Time.Choose(3);

        rig.Overlays.SetCurrent(true);
        await Assert.That(rig.Overlays.Time.Step).IsEqualTo(3);

        rig.Overlays.SetCurrent(false);
        rig.Overlays.SetWind(false);
        rig.Overlays.SetWind(true);
        await Assert.That(rig.Overlays.Time.Step).IsEqualTo(0);
    }

    [Test]
    public async Task The_Clock_Moves_The_Time_Only_While_A_Forecast_Is_On_And_Seen()
    {
        var rig = new Rig();
        int changes = 0;
        rig.Overlays.Time.Changed += () => changes++;
        void PassTicks() => rig.Clock.Advance(2 * ForecastTime.Tick);
        PassTicks();
        rig.Page.OnHidden!(true);
        rig.Page.OnHidden(false);
        await Assert.That(changes).IsEqualTo(0);

        rig.On();
        rig.Page.OnHidden(true);
        PassTicks();
        await Assert.That(changes).IsEqualTo(0);

        rig.Page.OnHidden(false);
        await Assert.That(changes).IsEqualTo(1);
    }

    [Test]
    public async Task Nothing_Is_Asked_After_The_Page_Has_Left()
    {
        var rig = new Rig();
        var answer = rig.Api.Pending = new HeldAnswers();
        rig.On();
        int sets = rig.Layer.Sets;

        rig.Overlays.Dispose();
        rig.Api.Pending = null;
        answer.SetResult();
        rig.Clock.Advance(Refresh);
        rig.Weather.ApplyAvailability(WeatherAvailability.NoProvider, null);

        await Assert.That((rig.Asked, rig.Layer.Sets)).IsEqualTo((WindOverlayController.MaxInFlight, sets));
        await Assert.That(rig.Page.Stopped).IsTrue();
    }

    [Test]
    public async Task Switched_On_Before_The_Chart_Has_Reported_A_View_It_Waits_For_One()
    {
        var rig = new Rig();
        rig.Overlays.SetWind(true);
        await Assert.That((rig.State, rig.Asked)).IsEqualTo((ForecastState.Loading, 0));

        rig.Overlays.SetView(View, Zoom);

        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);
        await Assert.That(rig.Layer.Shown).IsNotEmpty();
    }

    // A continuation of the page can come after it has left.
    [Test]
    public async Task After_The_Page_Has_Left_Every_Call_Is_Without_Effect()
    {
        var rig = new Rig().On();
        int asked = rig.Asked;
        rig.Overlays.Dispose();

        rig.Overlays.Dispose();
        rig.Overlays.SetWind(false);
        rig.Overlays.SetConnected(false);
        rig.Overlays.SetConnected(true);
        rig.Clock.Advance(Refresh);

        await Assert.That(rig.Asked).IsEqualTo(asked);
    }

    [Test]
    public async Task Wind_And_Current_Are_On_The_Chart_Together_Each_With_Its_Own_State()
    {
        var rig = new Rig().On();

        rig.Overlays.SetCurrent(true);

        await Assert.That((rig.State, rig.Overlays.Current.Status.State)).IsEqualTo((ForecastState.Ready, ForecastState.Ready));
    }

    // --- Failures ------------------------------------------------------------------------------

    [Test]
    public async Task A_Request_That_Ends_In_A_Fault_Is_A_Failed_One()
    {
        var rig = new Rig();
        rig.Api.Forecast = (_, _, _) => throw new InvalidOperationException("simulated");

        rig.On(Harbour);

        await Assert.That(rig.State).IsEqualTo(ForecastState.NotLoaded);
        int asked = rig.Asked;
        rig.Clock.Advance(WindOverlayController.BackoffMin);
        await Assert.That(rig.Asked).IsEqualTo(2 * asked);
    }

    [Test]
    public async Task Requests_That_Were_On_Their_Way_When_The_Queue_Paused_Do_Not_Lengthen_The_Pause()
    {
        const int few = WindOverlayController.MaxInFlight;
        var rig = new Rig();
        rig.Fail();
        var first = rig.Api.Pending = new HeldAnswers();
        rig.On();
        rig.Api.Pending = null;
        var second = new HeldAnswers();
        first.SetResult();
        await Eventually.Is(() => rig.State == ForecastState.NotLoaded);
        rig.Api.Pending = second;
        // The first failure and two more asked at once make the pause; the two
        // that were on their way fail into it.
        int paused = rig.Asked;
        await Assert.That(paused).IsEqualTo(few + 2);
        rig.Clock.Advance(WindOverlayController.BackoffMin);
        await Assert.That(rig.Asked).IsEqualTo(paused + few);

        rig.Api.Pending = null;
        second.SetResult();
        await Task.Yield();
        rig.Clock.Advance(2 * WindOverlayController.BackoffMin);

        await Assert.That(rig.Asked).IsGreaterThan(paused + few);
    }

    [Test]
    public async Task Failures_In_A_Row_Pause_The_Queue_Which_Goes_On_After_A_Growing_Wait()
    {
        const int few = WindOverlayController.FailuresToPause;
        var rig = new Rig();
        rig.Fail();
        rig.On();
        await Assert.That((rig.Asked, rig.State)).IsEqualTo((few, ForecastState.NotLoaded));

        rig.Clock.Advance(WindOverlayController.BackoffMin - TimeSpan.FromSeconds(1));
        await Assert.That(rig.Asked).IsEqualTo(few);
        // The next one that fails pauses it again, for longer.
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(rig.Asked).IsEqualTo(few + 1);
        // A pan does not ask sooner.
        rig.Overlays.SetView(View with { East = View.East + 0.1 }, Zoom);
        rig.Clock.Advance(WindOverlayController.BackoffMin);
        await Assert.That((rig.Asked, rig.State)).IsEqualTo((few + 1, ForecastState.NotLoaded));

        rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        rig.Clock.Advance(WindOverlayController.BackoffMin);
        // The cell that failed twice has its own wait.
        rig.Clock.Advance(WindOverlayController.BackoffMin);
        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);
    }

    [Test]
    public async Task A_Success_Makes_The_Next_Pause_Short_Again()
    {
        var rig = new Rig();
        rig.Fail();
        rig.On();
        // 1, 2 and 4 minutes: the next pause would be 8.
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        rig.Clock.Advance(TimeSpan.FromMinutes(4));
        await Assert.That(rig.Layer.Shown).IsNotEmpty();

        rig.Fail();
        rig.Overlays.SetView(new GeoBounds(40, 3, 40.6, 4), Zoom);
        int asked = rig.Asked;
        rig.Clock.Advance(WindOverlayController.BackoffMin);
        await Assert.That(rig.Asked).IsGreaterThan(asked);
    }

    [Test]
    public async Task Once_The_View_Has_All_It_Needs_The_Next_Failure_Is_A_New_One()
    {
        var rig = new Rig().On();
        rig.Fail();
        rig.Overlays.SetView(new GeoBounds(40, 3, 40.6, 4), Zoom);
        rig.Overlays.SetView(View, Zoom);
        rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        int asked = rig.Asked;

        // Still within the pause of the failures, and elsewhere.
        rig.Overlays.SetView(new GeoBounds(30, 3, 30.6, 4), Zoom);

        await Assert.That(rig.Asked).IsGreaterThan(asked);
    }

    [Test]
    public async Task An_Old_Wind_Is_Called_Old_Also_While_The_Server_Is_Asked_Again()
    {
        var rig = new Rig().On();
        rig.Fail();
        rig.Clock.Advance(Refresh);
        await Assert.That(rig.State).IsEqualTo(ForecastState.Stale);

        var answer = rig.Api.Pending = new HeldAnswers();
        rig.Statuses.Clear();
        int asked = rig.Asked;
        rig.Clock.Advance(WindOverlayController.BackoffMin);
        await Assert.That(rig.Asked).IsGreaterThan(asked);
        await Assert.That((rig.State, rig.Statuses.Count)).IsEqualTo((ForecastState.Stale, 0));

        rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        rig.Api.Pending = null;
        answer.SetResult();
        await Eventually.Is(() => rig.State == ForecastState.Ready);
    }

    [Test]
    public async Task A_Place_The_Provider_Cannot_Answer_Waits_Alone_And_Leaves_The_Others_Fresh()
    {
        var rig = new Rig();
        (double, double)? bad = null;
        rig.Api.Forecast = (lat, lon, count) => (lat, lon) == (bad ??= (lat, lon))
            ? FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "no data")
            : rig.Hours(count);
        int OfBad() => rig.Api.ForecastCalls.Count(c => (c.Lat, c.Lon) == bad);
        rig.On();
        await Assert.That(rig.Layer.Shown.Length).IsGreaterThan(8);
        await Assert.That((OfBad(), rig.State)).IsEqualTo((1, ForecastState.Incomplete));

        // Again after 1, 2, 4 and 8 minutes, and nobody else meanwhile.
        int others = rig.Asked - 1;
        foreach (int minutes in (int[])[1, 2, 4, 8]) rig.Clock.Advance(TimeSpan.FromMinutes(minutes));
        await Assert.That((OfBad(), rig.Asked - OfBad(), rig.State)).IsEqualTo((5, others, ForecastState.Incomplete));
        await Assert.That(rig.Overlays.Wind.Status.FetchedUtc).IsEqualTo(TestClock.FixedUtcNow);

        rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        rig.Clock.Advance(TimeSpan.FromMinutes(16));
        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);
    }

    [Test]
    public async Task More_Such_Places_In_The_Middle_Cost_One_Pause()
    {
        var rig = new Rig();
        rig.Api.Forecast = (_, _, count) => rig.Asked <= WindOverlayController.FailuresToPause
            ? FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "no data")
            : rig.Hours(count);
        rig.On();
        await Assert.That(rig.Layer.Shown).IsEmpty();
        var bad = rig.Api.ForecastCalls.ToArray();
        rig.Api.Forecast = (lat, lon, count) => bad.Contains((lat, lon, count))
            ? FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "no data")
            : rig.Hours(count);

        rig.Clock.Advance(WindOverlayController.BackoffMin);

        await Assert.That(rig.Layer.Shown.Length).IsGreaterThan(8);
        await Assert.That(rig.State).IsEqualTo(ForecastState.Incomplete);
    }

    [Test]
    public async Task At_The_Edge_Of_What_The_Provider_Covers_The_Places_It_Knows_Come_Soon()
    {
        const int uncovered = WindOverlayController.FailuresToPause + 3;
        var rig = new Rig();
        var refused = new HashSet<(double, double)>();
        rig.Api.Forecast = (lat, lon, count) => refused.Contains((lat, lon)) || (refused.Count < uncovered && refused.Add((lat, lon)))
            ? FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "no data")
            : rig.Hours(count);
        rig.On();

        // A pause of 1 minute, and then of 2 for each of the others.
        foreach (int minutes in (int[])[1, 2, 2])
        {
            await Assert.That(rig.Layer.Shown).IsEmpty();
            rig.Clock.Advance(TimeSpan.FromMinutes(minutes));
        }
        await Assert.That(rig.Layer.Shown).IsEmpty();
        rig.Clock.Advance(TimeSpan.FromMinutes(2));

        await Assert.That(rig.Layer.Shown.Length).IsGreaterThan(8);
        await Assert.That(rig.State).IsEqualTo(ForecastState.Incomplete);
    }

    [Test]
    public async Task A_Retry_That_Falls_Due_While_The_Chart_Draws_Comes_At_Once()
    {
        var rig = new Rig();
        rig.Fail();
        // The first drawing after the failure takes longer than its wait.
        rig.Layer.OnSet = () =>
        {
            if (rig.Asked == 0) return;
            rig.Layer.OnSet = null;
            rig.Clock.Advance(WindOverlayController.BackoffMin * 1.5);
            rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        };

        rig.On(new GeoBounds(54.299, 10.099, 54.301, 10.101));
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));

        await Assert.That((rig.Asked, rig.State)).IsEqualTo((2, ForecastState.Ready));
    }

    [Test]
    public async Task A_Place_That_Cannot_Be_Refreshed_Does_Not_Make_The_Others_Old()
    {
        var rig = new Rig().On();
        var bad = rig.Api.ForecastCalls[0];
        rig.Api.Forecast = (lat, lon, count) => (lat, lon) == (bad.Lat, bad.Lon)
            ? FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "no data")
            : rig.Hours(count);

        rig.Clock.Advance(Refresh);
        await Assert.That(rig.Overlays.Wind.Status).IsEqualTo(new ForecastStatus(ForecastState.Ready, TestClock.FixedUtcNow + Refresh));

        rig.Clock.Advance(WindOverlayController.StaleAfter - Refresh + TimeSpan.FromMinutes(11));
        await Assert.That(rig.Overlays.Wind.Status).IsEqualTo(new ForecastStatus(ForecastState.Incomplete, TestClock.FixedUtcNow + Refresh));
    }

    [Test]
    public async Task A_Place_That_Cannot_Be_Refreshed_Counts_As_Old_After_Four_Hours_Not_At_Them()
    {
        var rig = new Rig().On();
        var bad = rig.Api.ForecastCalls[0];
        rig.Api.Forecast = (lat, lon, count) => (lat, lon) == (bad.Lat, bad.Lon)
            ? FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "no data")
            : rig.Hours(count);
        rig.Clock.Advance(Refresh);
        rig.Clock.Advance(WindOverlayController.StaleAfter - Refresh);

        rig.Overlays.SetView(View, Zoom);
        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);

        rig.Clock.Advance(TimeSpan.FromTicks(1));
        rig.Overlays.SetView(View, Zoom);
        await Assert.That(rig.State).IsEqualTo(ForecastState.Incomplete);
    }

    [Test]
    public async Task A_Reconnect_Leaves_The_Requests_Of_The_Old_Link_Behind()
    {
        var rig = new Rig();
        rig.Fail();
        var old = rig.Api.Pending = new HeldAnswers();
        rig.On();
        rig.Overlays.SetConnected(false);

        var fresh = rig.Api.Pending = new HeldAnswers();
        rig.Overlays.SetConnected(true);
        await Assert.That(rig.Asked).IsEqualTo(2 * WindOverlayController.MaxInFlight);
        // They fail now, which says nothing of the new link.
        old.SetResult();
        await Assert.That((rig.Asked, rig.State)).IsEqualTo((2 * WindOverlayController.MaxInFlight, ForecastState.Loading));

        rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        rig.Api.Pending = null;
        fresh.SetResult();
        await Eventually.Is(() => rig.State == ForecastState.Ready);
    }

    [Test]
    public async Task A_Link_Reported_Up_Again_Asks_Anew_Only_After_A_Failure()
    {
        var rig = new Rig();
        rig.Api.Pending = new HeldAnswers();
        rig.On();
        rig.Overlays.SetConnected(true);
        await Assert.That(rig.Asked).IsEqualTo(WindOverlayController.MaxInFlight);

        var failing = new Rig();
        failing.Fail();
        failing.On(Harbour);
        int asked = failing.Asked;
        failing.Overlays.SetConnected(true);
        await Assert.That(failing.Asked).IsEqualTo(2 * asked);
    }

    [Test]
    public async Task Offline_The_Held_Wind_Stays_With_Its_Age_And_A_Reconnect_Asks_At_Once()
    {
        var rig = new Rig().On();
        int asked = rig.Asked;
        rig.Overlays.SetConnected(false);
        await Assert.That(rig.Overlays.Wind.Status).IsEqualTo(new ForecastStatus(ForecastState.Stale, TestClock.FixedUtcNow));

        rig.Clock.Advance(Refresh * 2);
        await Assert.That(rig.Asked).IsEqualTo(asked);
        await Assert.That(rig.Layer.Shown.All(s => s.SpeedMs == 2 * Refresh.TotalHours)).IsTrue();

        rig.Overlays.SetConnected(true);
        await Assert.That((rig.Asked, rig.State)).IsEqualTo((2 * asked, ForecastState.Ready));
    }

    [Test]
    public async Task A_Wind_That_Cannot_Be_Refreshed_Is_Called_Old_And_Goes_After_A_Day()
    {
        var rig = new Rig().On();
        // The link is up, but nobody answers.
        rig.Api.Pending = new HeldAnswers();

        rig.Clock.Advance(WindOverlayController.StaleAfter);
        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);
        rig.Clock.Advance(TimeSpan.FromHours(0.3));
        await Assert.That(rig.State).IsEqualTo(ForecastState.Stale);

        rig.Clock.Advance(WindOverlayController.KeepFor);
        await Assert.That(rig.Layer.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Server_That_Wants_A_Login_Is_Asked_Again_On_A_Reconnect_Only()
    {
        var rig = new Rig();
        rig.Fail(401);
        rig.On();
        rig.Clock.Advance(WindOverlayController.BackoffMax);
        await Assert.That((rig.Asked, rig.State)).IsEqualTo((1, ForecastState.LoginNeeded));

        rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        rig.Overlays.SetConnected(false);
        rig.Overlays.SetConnected(true);
        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);
    }

    // --- The provider ----------------------------------------------------------------------------

    [Test]
    [Arguments(WeatherAvailability.NoProvider)]
    [Arguments(WeatherAvailability.NoWeatherApi)]
    public async Task Without_A_Provider_Nothing_Is_Asked_Until_There_Is_One(WeatherAvailability none)
    {
        var rig = new Rig(provider: false).On();
        await Assert.That((rig.Asked, rig.State)).IsEqualTo((0, ForecastState.Loading));

        rig.Weather.ApplyAvailability(none, null);
        await Assert.That((rig.Asked, rig.State)).IsEqualTo((0, ForecastState.NoProvider));

        rig.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);

        rig.Weather.ApplyAvailability(none, null);
        await Assert.That((rig.Layer.Shown.Length, rig.State)).IsEqualTo((0, ForecastState.NoProvider));
    }

    [Test]
    [Arguments(WeatherFailure.Auth, ForecastState.LoginNeeded)]
    [Arguments(WeatherFailure.Transient, ForecastState.NotLoaded)]
    public async Task A_Provider_That_Could_Not_Be_Asked_About_Says_Why(WeatherFailure failure, ForecastState state)
    {
        var rig = new Rig(provider: false).On();
        rig.Weather.ApplyFailure(failure, null);
        await Assert.That((rig.Asked, rig.State)).IsEqualTo((0, state));
    }

    [Test]
    public async Task Another_Provider_Is_Asked_At_Once_And_The_Answers_Of_The_Old_One_Are_Not_Shown()
    {
        var rig = new Rig();
        var late = rig.Api.Pending = new HeldAnswers();
        rig.On();

        // As the poller does it.
        rig.Api.Pending = null;
        rig.Source.ClearCache();
        rig.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenWeather");
        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);
        int asked = rig.Asked, sets = rig.Layer.Sets;

        rig.Api.Forecast = (_, _, _) => ApiResult<IReadOnlyList<WeatherPoint>>.Ok([]);
        late.SetResult();
        await Assert.That((rig.Asked, rig.Layer.Sets)).IsEqualTo((asked, sets));
        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);
    }

    [Test]
    public async Task Another_Provider_Is_Asked_At_Once_Whatever_Failed_With_The_Old_One()
    {
        var rig = new Rig();
        rig.Fail();
        rig.On();

        rig.Api.Forecast = (_, _, count) => rig.Hours(count);
        rig.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenWeather");

        await Assert.That(rig.State).IsEqualTo(ForecastState.Ready);
    }

    [Test]
    public async Task A_Forecast_That_Ends_Before_The_Time_Shown_Says_So()
    {
        var rig = new Rig();
        rig.Api.Forecast = (_, _, _) => rig.Hours(24);
        rig.On();

        rig.Overlays.Time.Choose(30);

        await Assert.That((rig.Layer.Shown.Length, rig.State)).IsEqualTo((0, ForecastState.NoForecast));
    }

    [Test]
    public async Task A_Series_Held_For_Another_Reader_Is_Missing_For_The_Hours_After_It()
    {
        var rig = new Rig();
        var middle = new GeoBounds(54.29, 10.09, 54.31, 10.11);
        rig.On(middle);
        var cells = rig.Api.ForecastCalls.ToArray();
        rig.Source.ClearCache();
        // As the weather card asks.
        foreach (var (lat, lon, _) in cells) await rig.Source.GetAsync(lat, lon, 36, Refresh);
        rig.Api.Pending = new HeldAnswers();

        int asked = rig.Asked;
        rig.Overlays.Time.Choose(2);
        await Assert.That((rig.Layer.Shown.Length > 0, rig.State)).IsEqualTo((true, ForecastState.Ready));
        // Young as they are, the short series are asked for in full.
        await Assert.That(rig.Asked).IsGreaterThan(asked);
        rig.Overlays.Time.Choose(40);
        await Assert.That((rig.Layer.Shown.Length, rig.State)).IsEqualTo((0, ForecastState.Loading));

        rig.Overlays.SetConnected(false);
        await Assert.That(rig.State).IsEqualTo(ForecastState.NotLoaded);
    }

    // --- The status ------------------------------------------------------------------------------

    [Test]
    public async Task Each_Status_Is_Told_Once()
    {
        var rig = new Rig().On();
        rig.Overlays.Time.Choose(3);
        rig.Overlays.SetView(View, Zoom);
        await Assert.That(rig.Statuses.Zip(rig.Statuses.Skip(1)).All(s => s.First != s.Second)).IsTrue();
        await Assert.That(rig.Statuses[^1].State).IsEqualTo(ForecastState.Ready);

        rig.Statuses.Clear();
        rig.Overlays.SetWind(false);
        await Assert.That(rig.Statuses).IsEquivalentTo([new ForecastStatus(ForecastState.Off)]);
    }

    [Test]
    public async Task A_Chart_That_Fails_On_An_Answer_Is_Drawn_Again_On_The_Next()
    {
        var rig = new Rig();
        var answer = rig.Api.Pending = new HeldAnswers();
        rig.On();
        rig.Layer.Failure = new InvalidOperationException("no chart");
        rig.Api.Pending = null;
        answer.SetResult();

        rig.Layer.Failure = null;
        rig.Overlays.Time.Choose(1);

        await Eventually.Is(() => rig.State == ForecastState.Ready);
        await Assert.That(rig.Layer.Shown).IsNotEmpty();
    }
}

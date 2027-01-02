using OnaPlotter.Tests.Services.Routes;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="StopNavigationFlow"/>, the app's one owner of a Stop
/// Navigation from the tap to its end: the request guard, the course it
/// clears (route or Navigate here), the settle window, the watchdog and
/// its warnings, reconnects, cancel and Undo. It follows the live
/// connection itself, so every test drives a <see cref="FakeSignalkClient"/>:
/// a course change is a data change on the client, a reconnect its edge.
/// </summary>
public class StopNavigationFlowTests
{
    private const string R1 = "/resources/routes/r1";
    private const string R2 = "/resources/routes/r2";

    private sealed class Rig : IDisposable
    {
        public FakeCourseApi Api { get; }
        /// <summary>What a clear is answered with, or fails with.</summary>
        public ApiResult ClearResult { get; set; } = ApiResult.Ok;
        public Exception? ClearThrows { get; set; }
        /// <summary>Runs while a clear is out, such as the server's delta
        /// that lands before its answer.</summary>
        public Action? DuringClear { get; set; }
        /// <summary>Holds a clear open.</summary>
        public TaskCompletionSource? Gate { get; set; }
        public int ClearCalls => Api.Calls.Count(call => call == "clear");
        public FakeSignalkClient Client { get; } = new();
        public List<string> Warnings { get; } = [];
        public FakeRouteApi Routes { get; } = new();
        public int ChangedCount { get; private set; }
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        public StopNavigationFlow Flow { get; }
        private NavigationData Data => Client.Data;

        public Rig()
        {
            var accepts = FakeCourseApi.Accepting("activeRoute", "destinationPosition");
            Api = new()
            {
                Course = FakeCourseApi.Answering(),
                Command = call => call == "clear" ? ClearAsync() : accepts(call),
            };
            Client.Connect();
            Flow = Plotter.StopOf(Api, Client, Warnings.Add, Time, Routes);
            Flow.Changed += () => ChangedCount++;
        }

        private async Task<ApiResult> ClearAsync()
        {
            if (Gate is { } gate) await gate.Task;
            DuringClear?.Invoke();
            return ClearThrows is null ? ClearResult : throw ClearThrows;
        }

        public void Advance(double seconds) => Time.Advance(TimeSpan.FromSeconds(seconds));

        /// <summary>The server reports a route course; raises the data change.</summary>
        public void Route(string href, double lat, double lon, int? pointIndex, bool? reverse = null)
        {
            SetRoute(Data, href, lat, lon, pointIndex, reverse);
            // Six waypoints; the next one is where the course says.
            double[][] points = [.. Enumerable.Range(0, 6).Select(i => i == pointIndex ? new[] { lon, lat } : [8.0, 40.0 + i])];
            Routes.Routes.Clear();
            Routes.Routes.Add(new SignalkRoute
            {
                Id = SignalKUrls.ExtractRouteId(href),
                Feature = new() { Geometry = new()
                {
                    Type = "LineString",
                    Coordinates = System.Text.Json.JsonSerializer.SerializeToElement(RouteProgress.InTravelOrder(points, reverse == true)),
                } },
            });
            Client.RaiseDataChanged();
        }

        /// <summary>The server reports a Navigate here course.</summary>
        public void Point(double lat, double lon)
        {
            Data.ClearCourse();
            Data.ApplyCourseNextPointPosition(lat, lon);
            Client.RaiseDataChanged();
        }

        /// <summary>The server reports no course.</summary>
        public void None()
        {
            Data.ClearCourse();
            Client.RaiseDataChanged();
        }

        /// <summary>The server confirms: the course is absent on two
        /// frames a settle window apart.</summary>
        public void Confirm()
        {
            None();
            Time.Advance(StopNavigationFlow.ClearSettle);
            None();
        }

        public void Dispose() => Flow.Dispose();
    }

    private static void SetRoute(NavigationData data, string href, double lat, double lon, int? pointIndex, bool? reverse)
    {
        data.ClearCourse();
        data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, href);
        data.ApplyCourseNextPointPosition(lat, lon);
        if (pointIndex is int p) data.Apply(SkPaths.Navigation.Course.ActiveRoutePointIndex, p);
        if (reverse is bool r) data.ApplyBool(SkPaths.Navigation.Course.ActiveRouteReverse, r);
    }

    private static async Task<Rig> StoppedRouteAsync()
    {
        var rig = new Rig();
        rig.Route(R1, 54.6, 11.3, 1);
        await Assert.That((await rig.Flow.RequestStopAsync()).Outcome).IsEqualTo(StopNavigationOutcome.Stopped);
        return rig;
    }

    private static async Task<Rig> StoppedPointAsync()
    {
        var rig = new Rig();
        rig.Point(54.6, 11.3);
        await Assert.That((await rig.Flow.RequestStopAsync()).Outcome).IsEqualTo(StopNavigationOutcome.Stopped);
        return rig;
    }

    // --- Request and guard ------------------------------------------------

    [Test]
    public async Task Stop_Clears_The_Course_And_Is_Pending()
    {
        using var rig = await StoppedRouteAsync();

        await Assert.That(rig.ClearCalls).IsEqualTo(1);
        await Assert.That(rig.Flow.StopInProgress).IsTrue();
        // Request out, then pending: the button and the dim follow.
        await Assert.That(rig.ChangedCount).IsEqualTo(2);
    }

    [Test]
    public async Task Stop_While_Pending_Is_A_No_Op()
    {
        using var rig = await StoppedPointAsync();

        var second = await rig.Flow.RequestStopAsync();

        await Assert.That(second.Outcome).IsEqualTo(StopNavigationOutcome.AlreadyPending);
        await Assert.That(rig.ClearCalls).IsEqualTo(1);
    }

    [Test]
    public async Task Stop_While_The_First_Request_Is_Out_Is_Refused_At_Once()
    {
        // Slow link: a second Stop (chart, Resources page, anchor drop)
        // before the first clear answered. One request, one toast.
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.Gate = new TaskCompletionSource();

        var first = rig.Flow.RequestStopAsync();
        bool inProgress = rig.Flow.StopInProgress;
        var second = rig.Flow.RequestStopAsync();
        bool refusedAtOnce = second.IsCompleted;
        // Told while the request is out, for the course to be dimmed.
        await Assert.That(rig.ChangedCount).IsEqualTo(1);
        rig.Gate.SetResult();

        await Assert.That(inProgress).IsTrue();
        await Assert.That(refusedAtOnce).IsTrue();
        await Assert.That((await second).Outcome).IsEqualTo(StopNavigationOutcome.AlreadyPending);
        await Assert.That((await first).Outcome).IsEqualTo(StopNavigationOutcome.Stopped);
        await Assert.That(rig.ClearCalls).IsEqualTo(1);
    }

    [Test]
    public async Task Stop_Refused_By_The_Server_Fails_Then_Retries()
    {
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.ClearResult = ApiResult.Fail("server offline");

        var failed = await rig.Flow.RequestStopAsync();
        await Assert.That(failed.Outcome).IsEqualTo(StopNavigationOutcome.Failed);
        await Assert.That(failed.ErrorMessage).IsEqualTo("server offline");
        await Assert.That(failed.CanUndo).IsFalse();
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        // Request out, then over: the dim goes with it.
        await Assert.That(rig.ChangedCount).IsEqualTo(2);

        rig.ClearResult = ApiResult.Ok;
        await Assert.That((await rig.Flow.RequestStopAsync()).Outcome).IsEqualTo(StopNavigationOutcome.Stopped);
    }

    [Test]
    public async Task Stop_Whose_Request_Throws_Fails_Then_Retries()
    {
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.ClearThrows = new HttpRequestException("connection refused");

        var failed = await rig.Flow.RequestStopAsync();
        await Assert.That(failed.Outcome).IsEqualTo(StopNavigationOutcome.Failed);
        await Assert.That(failed.ErrorMessage).IsEqualTo("connection refused");

        rig.ClearThrows = null;
        await Assert.That((await rig.Flow.RequestStopAsync()).Outcome).IsEqualTo(StopNavigationOutcome.Stopped);
    }

    [Test]
    public async Task Stop_Cleared_Before_The_Request_Answered_Still_Settles()
    {
        // The server sends the clear before its answer: by then the
        // course is gone. The settle window starts at the answer, so the
        // stop is confirmed one window later, by the timer on a quiet
        // stream, with no warning.
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.DuringClear = rig.None;

        var result = await rig.Flow.RequestStopAsync();
        await Assert.That(result.Outcome).IsEqualTo(StopNavigationOutcome.Stopped);
        await Assert.That(result.CanUndo).IsTrue();
        await Assert.That(rig.Flow.StopInProgress).IsTrue();

        rig.Time.Advance(StopNavigationFlow.ClearSettle);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task Stop_Cleared_Before_The_Answer_Then_Replaced_Warns()
    {
        // The clear and a new course both land before the answer is
        // followed: the new course arrives inside the settle window, so
        // it is a replacement, not an unannounced course.
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.DuringClear = rig.None;

        await rig.Flow.RequestStopAsync();
        rig.Advance(0.4);
        rig.Point(55.0, 12.0);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopReplacedWarning]);
    }

    [Test]
    public async Task Stop_On_A_Quiet_Stream_Is_Confirmed_By_The_Timer()
    {
        // The clear arrives and then nothing more: the timer at the end
        // of the settle window confirms without another frame.
        using var rig = await StoppedPointAsync();

        rig.None();
        rig.Time.Advance(StopNavigationFlow.ClearSettle);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task Stop_On_A_Quiet_Stream_Warns_By_The_Timer()
    {
        // No frame after the tap: the watchdog still warns on time.
        using var rig = await StoppedPointAsync();

        rig.Time.Advance(StopNavigationFlow.StopTimeout);
        await Assert.That(rig.Warnings).IsEmpty();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopNotConfirmedWarning]);
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
    }

    [Test]
    public async Task Stop_After_The_App_Slept_Gets_A_Fresh_Grace()
    {
        // iPad asleep 30 s with no timers or frames: on resume the first
        // frame must not count the sleep toward the watchdog.
        var time = new ClockWithoutTimers();
        var client = new FakeSignalkClient();
        client.Connect();
        var warnings = new List<string>();
        var api = new FakeCourseApi { Course = FakeCourseApi.Answering(), Command = FakeCourseApi.Accepting("clear") };
        using var flow = Plotter.StopOf(api, client, warnings.Add, time);
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        await flow.RequestStopAsync();

        time.Now += TimeSpan.FromSeconds(30);
        client.RaiseDataChanged();
        await Assert.That(warnings).IsEmpty();
        await Assert.That(flow.StopInProgress).IsTrue();

        time.Now += TimeSpan.FromSeconds(6);
        client.RaiseDataChanged();
        await Assert.That(warnings).IsEquivalentTo([StopNavigationFlow.StopNotConfirmedWarning]);
    }

    /// <summary>A clock whose timers never fire: the app is asleep.</summary>
    private sealed class ClockWithoutTimers : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new IdleTimer();

        private sealed class IdleTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task Stop_Course_Replaced_While_The_Request_Was_Out_Counts_As_Replaced()
    {
        // Another plotter set a new point between the tap and the answer:
        // the course stopped is the one tapped.
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.DuringClear = () => rig.Point(55.0, 12.0);

        await rig.Flow.RequestStopAsync();
        rig.Point(55.0, 12.0);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopReplacedWarning]);
    }

    [Test]
    public async Task Stop_Superseded_While_The_Request_Is_Out_Does_Not_Arm()
    {
        // The helm sets a course of their own before the clear answered:
        // the answer must not start a stop that calls their course a
        // replacement.
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.Gate = new TaskCompletionSource();

        var request = rig.Flow.RequestStopAsync();
        await rig.Flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Ok));
        rig.Gate.SetResult();
        await request;
        rig.Point(55.0, 12.0);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEmpty();
    }

    // --- Confirmation and the settle window ------------------------------

    [Test]
    public async Task Stop_Navigate_Here_Stays_Pending_Until_The_Server_Clears_The_Course()
    {
        using var rig = await StoppedPointAsync();

        rig.Advance(1);
        rig.Point(54.6, 11.3);
        await Assert.That(rig.Flow.StopInProgress).IsTrue();

        rig.Confirm();

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task Stop_Route_Confirmed_Ends_Pending_Quietly()
    {
        using var rig = await StoppedRouteAsync();

        rig.Confirm();
        rig.Advance(20);
        rig.None();

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEmpty();
        // Request out, pending, ended.
        await Assert.That(rig.ChangedCount).IsEqualTo(3);
    }

    [Test]
    public async Task Stop_Counts_The_Settle_Window_From_When_The_Course_Went()
    {
        using var rig = await StoppedPointAsync();
        double settle = StopNavigationFlow.ClearSettle.TotalSeconds;

        rig.Advance(settle * 0.8);
        rig.None();
        rig.Advance(settle * 0.3);
        rig.None();

        await Assert.That(rig.Flow.StopInProgress).IsTrue();
    }

    [Test]
    public async Task Stop_Confirms_Only_Once_The_Course_Stayed_Absent_For_The_Settle_Window()
    {
        // Boundary: just under the window the stop still waits, at the
        // window it is confirmed.
        using var rig = await StoppedPointAsync();

        rig.None();
        rig.Time.Advance(StopNavigationFlow.ClearSettle - TimeSpan.FromMilliseconds(1));
        rig.None();
        await Assert.That(rig.Flow.StopInProgress).IsTrue();

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        rig.None();
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
    }

    [Test]
    public async Task Stop_Replaced_In_Split_Frames_Shows_The_Warning()
    {
        // The server sends the old route's clear and the new course as
        // two frames and a tick lands between them: inside the settle
        // window, so the new course is a replacement, not a confirmed
        // stop followed by an unannounced course.
        using var rig = await StoppedRouteAsync();

        rig.None();
        rig.Advance(0.3);
        rig.Point(55.0, 12.0);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopReplacedWarning]);
    }

    [Test]
    public async Task Stop_Course_Reported_Again_Inside_The_Settle_Window_Keeps_Waiting()
    {
        // The stopped course went and came back: the stop waits on, the
        // watchdog still covers it, and its warning says the course was
        // set again rather than never cleared.
        using var rig = await StoppedPointAsync();

        rig.None();
        rig.Advance(0.5);
        rig.Point(54.6, 11.3);
        rig.Advance(0.6);
        rig.Point(54.6, 11.3);
        await Assert.That(rig.Flow.StopInProgress).IsTrue();
        // Gone again, it has to stay away for a window of its own.
        rig.None();
        await Assert.That(rig.Flow.StopInProgress).IsTrue();
        rig.Point(54.6, 11.3);

        rig.Advance(5);
        rig.Point(54.6, 11.3);
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopReappearedWarning]);
    }

    [Test]
    public async Task Stop_Never_Warns_Not_Confirmed_While_The_Course_Is_Absent()
    {
        using var rig = await StoppedPointAsync();

        rig.Advance(4.8);
        rig.None();
        rig.Advance(0.5);
        rig.None();
        rig.Advance(0.5);
        rig.None();

        await Assert.That(rig.Warnings).IsEmpty();
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
    }

    // --- Watchdog ----------------------------------------------------------

    [Test]
    public async Task Stop_Navigate_Here_Watchdog_Waits_The_Full_Timeout()
    {
        using var rig = await StoppedPointAsync();

        rig.Time.Advance(StopNavigationFlow.StopTimeout);
        rig.Point(54.6, 11.3);
        await Assert.That(rig.Flow.StopInProgress).IsTrue();

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        rig.Point(54.6, 11.3);

        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopNotConfirmedWarning]);
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
    }

    [Test]
    public async Task Stop_Watchdog_Expiry_Undims_The_Course_Line_In_The_Same_Tick()
    {
        // The flow settles on the client's data change, before the page's
        // throttled tick builds the frame: the frame of the tick the
        // watchdog gives up is not dimmed.
        using var rig = await StoppedPointAsync();
        rig.Client.Data.ApplyPosition(54.5, 11.2);
        var frames = new MapFrameBuilder(TestClock.New());
        FrameSources Sources() => default(FrameSources) with { CourseStopping = rig.Flow.StopInProgress };
        await Assert.That(frames.Build(rig.Client.Data, Sources()).Course!.Value.Stopping).IsTrue();

        rig.Advance(6);
        rig.Client.RaiseDataChanged();

        await Assert.That(frames.Build(rig.Client.Data, Sources()).Course!.Value.Stopping).IsFalse();
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopNotConfirmedWarning]);
    }

    [Test]
    public async Task Stop_Watchdog_Fires_Once()
    {
        using var rig = await StoppedPointAsync();

        rig.Advance(6);
        rig.Point(54.6, 11.3);
        rig.Advance(6);
        rig.Point(54.6, 11.3);

        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopNotConfirmedWarning]);
    }

    [Test]
    public async Task Stop_Route_Leg_Advance_Is_Still_The_Stopped_Course()
    {
        // Auto-advance on the server while the stop is pending: same
        // route, so the stop waits on and the watchdog fires for it.
        using var rig = await StoppedRouteAsync();

        rig.Advance(2);
        rig.Route(R1, 54.7, 11.4, 2);
        await Assert.That(rig.Flow.StopInProgress).IsTrue();
        await Assert.That(rig.Warnings).IsEmpty();

        rig.Advance(4);
        rig.Route(R1, 54.7, 11.4, 2);
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopNotConfirmedWarning]);
    }

    [Test]
    public async Task Stop_Watchdog_Rearms_While_Disconnected()
    {
        using var rig = await StoppedRouteAsync();
        rig.Client.Disconnect();

        rig.Advance(20);
        rig.Route(R1, 54.6, 11.3, 1);

        await Assert.That(rig.Warnings).IsEmpty();
        await Assert.That(rig.Flow.StopInProgress).IsTrue();
    }

    [Test]
    public async Task Stop_Course_Back_As_The_Link_Drops_Ends_The_Absence()
    {
        using var rig = await StoppedPointAsync();
        rig.None();
        rig.Client.Disconnect();
        rig.Point(54.6, 11.3);
        rig.Advance(StopNavigationFlow.ClearSettle.TotalSeconds);

        rig.None();

        await Assert.That(rig.Flow.StopInProgress).IsTrue();
    }

    [Test]
    public async Task Stop_Watchdog_Gets_A_Fresh_Grace_After_Reconnect()
    {
        // Nothing ticks while the socket is down; the first frame after
        // the reconnect must not count the outage.
        using var rig = await StoppedPointAsync();

        rig.Client.Disconnect();
        rig.Advance(20);
        rig.Client.Connect();

        rig.Point(54.6, 11.3);
        rig.Advance(4);
        rig.Point(54.6, 11.3);
        await Assert.That(rig.Warnings).IsEmpty();

        rig.Advance(2);
        rig.Point(54.6, 11.3);
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopNotConfirmedWarning]);
    }

    [Test]
    public async Task Stop_Replay_After_Reconnect_Confirms_Quietly()
    {
        using var rig = await StoppedPointAsync();

        rig.Client.Disconnect();
        rig.Advance(30);
        rig.Client.Connect();
        rig.Point(54.6, 11.3);
        rig.Confirm();

        await Assert.That(rig.Warnings).IsEmpty();
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
    }

    [Test]
    public async Task Stop_Connection_Edge_Without_A_Pending_Stop_Changes_Nothing()
    {
        using var rig = new Rig();

        rig.Client.Disconnect();
        rig.Client.Connect();
        rig.Point(54.6, 11.3);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.ChangedCount).IsEqualTo(0);
    }

    [Test]
    public async Task Stop_Is_No_Longer_Followed_After_Dispose()
    {
        var rig = await StoppedPointAsync();
        rig.Dispose();

        rig.Advance(10);
        rig.Point(54.6, 11.3);

        await Assert.That(rig.Warnings).IsEmpty();
    }

    // --- Replacement -------------------------------------------------------

    [Test]
    public async Task Stop_Navigate_Here_Replaced_By_Another_Point_Counts_As_Stopped()
    {
        using var rig = await StoppedPointAsync();

        rig.Advance(1);
        rig.Point(55.0, 12.0);
        rig.Advance(10);
        rig.Point(55.0, 12.0);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopReplacedWarning]);
    }

    [Test]
    public async Task Stop_Navigate_Here_Replaced_By_A_Route_Counts_As_Stopped()
    {
        using var rig = await StoppedPointAsync();

        rig.Route(R1, 54.6, 11.3, 1);

        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopReplacedWarning]);
    }

    [Test]
    public async Task Stop_Route_Replaced_By_Another_Route_Counts_As_Stopped()
    {
        using var rig = await StoppedRouteAsync();

        rig.Route(R2, 55.1, 12.1, 1);

        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopReplacedWarning]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Stop_Route_Whose_Next_Point_Goes_After_It_Ends_Quietly_Only_Once_Both_Are_Gone(bool pointGoes)
    {
        // The server sends the end of the route and of its next point as two
        // changes: in between it looks like a go-to the same point.
        using var rig = await StoppedRouteAsync();

        rig.Point(54.6, 11.3);
        await Assert.That(rig.Flow.StopInProgress).IsTrue();
        await Assert.That(rig.Warnings).IsEmpty();
        if (pointGoes) rig.Confirm();
        else rig.Advance(6);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings)
            .IsEquivalentTo(pointGoes ? [] : new[] { StopNavigationFlow.StopNotConfirmedWarning });
        // Undo brings the route back, not the point.
        await rig.Flow.UndoAsync();
        await Assert.That(rig.Api.Calls).IsEquivalentTo(["clear", "activeRoute=r1 1 False"]);
    }

    // --- Cancel and Undo -----------------------------------------------------

    [Test]
    public async Task Stop_Cancelled_Ends_Pending_Without_A_Warning()
    {
        using var rig = await StoppedPointAsync();

        await rig.Flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Ok));
        rig.Advance(10);
        rig.Point(55.0, 12.0);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task Stop_Cancel_Without_A_Pending_Stop_Is_A_No_Op()
    {
        using var rig = new Rig();

        await rig.Flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Ok));

        await Assert.That(rig.ChangedCount).IsEqualTo(0);
    }

    [Test]
    public async Task Stop_Superseded_By_A_Refused_Command_Is_Put_Back()
    {
        // The helm's Navigate here is refused by the server: nothing
        // replaced the stopped course, so the stop waits on, dimmed, and
        // the watchdog still covers it.
        using var rig = await StoppedPointAsync();

        var r = await rig.Flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Fail("refused")));

        await Assert.That(r.Success).IsFalse();
        await Assert.That(rig.Flow.StopInProgress).IsTrue();
        rig.Advance(6);
        rig.Point(54.6, 11.3);
        await Assert.That(rig.Warnings).IsEquivalentTo([StopNavigationFlow.StopNotConfirmedWarning]);
    }

    [Test]
    public async Task Stop_Superseded_By_A_Throwing_Command_Is_Put_Back()
    {
        using var rig = await StoppedPointAsync();

        await Assert.That(async () => await rig.Flow.SupersedeWithAsync(
            () => throw new HttpRequestException("offline"))).Throws<HttpRequestException>();

        await Assert.That(rig.Flow.StopInProgress).IsTrue();
    }

    [Test]
    public async Task Stop_Superseded_While_Out_By_A_Refused_Command_Still_Arms()
    {
        // The command failed, so the clear still out arms its stop.
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.Gate = new TaskCompletionSource();

        var request = rig.Flow.RequestStopAsync();
        await rig.Flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Fail("refused")));
        rig.Gate.SetResult();
        await request;

        await Assert.That(rig.Flow.StopInProgress).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Stop_Answered_While_A_Newer_Command_Is_Out_Arms_Only_When_That_Fails(bool succeeds)
    {
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        rig.Gate = new TaskCompletionSource();
        var command = new TaskCompletionSource<ApiResult>();

        var stopping = rig.Flow.RequestStopAsync();
        var going = rig.Flow.SupersedeWithAsync(() => command.Task);
        rig.Gate.SetResult();
        await stopping;
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        command.SetResult(succeeds ? ApiResult.Ok : ApiResult.Fail("refused"));
        await going;

        await Assert.That(rig.Flow.StopInProgress).IsEqualTo(!succeeds);
        rig.Advance(6);
        await Assert.That(rig.Warnings).IsEquivalentTo(succeeds ? [] : new[] { StopNavigationFlow.StopNotConfirmedWarning });
    }

    [Test]
    [Arguments(false, false, true)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    public async Task Stop_Superseded_By_Two_Commands_Is_Put_Back_Once_Both_Have_Failed(bool first, bool second, bool isBack)
    {
        // They are answered in the order the helm asked for them.
        using var rig = await StoppedPointAsync();
        var answers = new[] { new TaskCompletionSource<ApiResult>(), new TaskCompletionSource<ApiResult>() };
        var older = rig.Flow.SupersedeWithAsync(() => answers[0].Task);
        var newer = rig.Flow.SupersedeWithAsync(() => answers[1].Task);

        answers[0].SetResult(first ? ApiResult.Ok : ApiResult.Fail("refused"));
        await older;
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        int told = rig.ChangedCount;
        answers[1].SetResult(second ? ApiResult.Ok : ApiResult.Fail("refused"));
        await newer;

        await Assert.That(rig.Flow.StopInProgress).IsEqualTo(isBack);
        // A stop that is back is told to those who show it.
        await Assert.That(rig.ChangedCount > told).IsEqualTo(isBack);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Stop_Asked_For_After_A_Command_Is_Not_Touched_By_Its_Answer(bool succeeds)
    {
        using var rig = await StoppedPointAsync();
        var command = new TaskCompletionSource<ApiResult>();
        var going = rig.Flow.SupersedeWithAsync(() => command.Task);
        await rig.Flow.RequestStopAsync();
        int stops = rig.Flow.StopSerial;

        command.SetResult(succeeds ? ApiResult.Ok : ApiResult.Fail("refused"));
        await going;

        await Assert.That((rig.Flow.StopInProgress, rig.Flow.StopSerial)).IsEqualTo((true, stops));
    }

    [Test]
    public async Task Undo_Restores_The_Leg_The_Route_Was_On_When_The_Clear_Landed()
    {
        // The server advanced a leg between the tap and the clear: Undo
        // brings the route back on that leg, not the one tapped on.
        using var rig = await StoppedRouteAsync();
        rig.Route(R1, 54.7, 11.4, 2);
        rig.Confirm();

        await rig.Flow.UndoAsync();

        await Assert.That(rig.Api.Calls).IsEquivalentTo(["clear", "activeRoute=r1 2 False"]);
    }

    [Test]
    public async Task Undo_Without_A_Stop_Fails()
    {
        using var rig = new Rig();

        var r = await rig.Flow.UndoAsync();

        await Assert.That((r.Course.Error, r.Course.IsOutcomeUnknown)).IsEqualTo(("nothing to restore", false));
        await Assert.That(rig.Api.Calls).IsEmpty();
    }

    [Test]
    [Arguments(2, false, false)]
    // pointIndex counts in the travel direction: both are restored.
    [Arguments(3, true, true)]
    // A direction that was never reported is forward.
    [Arguments(1, null, false)]
    public async Task Undo_Restores_A_Route_On_Its_Leg_In_Its_Direction(int leg, bool? reverse, bool restoredReverse)
    {
        using var rig = new Rig();
        rig.Route(R1, 54.6, 11.3, leg, reverse);
        await Assert.That((await rig.Flow.RequestStopAsync()).CanUndo).IsTrue();

        var r = await rig.Flow.UndoAsync();

        await Assert.That(r.Course.Success).IsTrue();
        await Assert.That(rig.Api.Calls).IsEquivalentTo(["clear", $"activeRoute=r1 {leg} {restoredReverse}"]);
    }

    [Test]
    public async Task Undo_Of_A_Route_On_An_Unknown_Leg_Is_Not_Offered()
    {
        using var rig = new Rig();
        rig.Route(R1, 54.6, 11.3, null);

        var stopped = await rig.Flow.RequestStopAsync();

        await Assert.That(stopped).IsEqualTo(new StopNavigationResult(StopNavigationOutcome.Stopped, CanUndo: false));
        var undone = await rig.Flow.UndoAsync();
        await Assert.That((undone.Course.Error, undone.Course.IsOutcomeUnknown)).IsEqualTo(("the leg of the route is not known", false));
        await Assert.That(rig.Api.Calls).IsEquivalentTo(["clear"]);
    }

    [Test]
    public async Task Undo_Restores_A_Navigate_Here_Course_To_Its_Point()
    {
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        await Assert.That((await rig.Flow.RequestStopAsync()).CanUndo).IsTrue();

        await rig.Flow.UndoAsync();

        await Assert.That(rig.Api.Calls).IsEquivalentTo(["clear", "destinationPosition=54.6 11.3"]);
    }

    [Test]
    public async Task Undo_While_Pending_Ends_The_Stop_Without_A_Warning()
    {
        // The stop has not landed yet and the helm takes it back: the
        // course they restore is neither dimmed nor warned about.
        using var rig = new Rig();
        rig.Point(54.6, 11.3);
        await Assert.That((await rig.Flow.RequestStopAsync()).CanUndo).IsTrue();

        await rig.Flow.UndoAsync();
        rig.Advance(10);
        rig.Point(54.6, 11.3);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task Stop_Without_A_Course_Leaves_Nothing_To_Bring_Back()
    {
        using var rig = new Rig();

        var stopped = await rig.Flow.RequestStopAsync();

        await Assert.That(stopped).IsEqualTo(new StopNavigationResult(StopNavigationOutcome.Stopped, CanUndo: false));
        await Assert.That(rig.Flow.StopInProgress).IsFalse();
    }

    [Test]
    public async Task Stop_Is_Put_Back_With_Nobody_Listening()
    {
        var client = new FakeSignalkClient();
        client.Connect();
        var api = new FakeCourseApi { Command = FakeCourseApi.Accepting("clear") };
        using var flow = Plotter.StopOf(api, client, _ => { }, new FakeTimeProvider());
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        await flow.RequestStopAsync();

        await flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Fail("no")));

        await Assert.That(flow.StopInProgress).IsTrue();
    }

    /// <summary>The settle window ran out while the app slept, and the link
    /// tells before the timer does.</summary>
    [Test]
    public async Task Stop_Whose_Settle_Window_Passed_Unseen_Ends_At_Once()
    {
        using var rig = await StoppedPointAsync();
        rig.None();
        rig.Time.AdjustTime(rig.Time.GetUtcNow() + StopNavigationFlow.ClearSettle * 3);

        rig.Client.Disconnect();
        rig.Time.Advance(TimeSpan.Zero);
        rig.Client.Data.ClearCourse();
        rig.Client.Connect();
        rig.Time.Advance(TimeSpan.Zero);

        await Assert.That(rig.Flow.StopInProgress).IsFalse();
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task Stopped_Course_Is_Null_Without_A_Course()
    {
        await Assert.That(StoppedCourse.Of(new NavigationData(TestClock.New()))).IsNull();
    }
}

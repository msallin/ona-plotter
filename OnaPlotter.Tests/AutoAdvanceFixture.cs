using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>A route under way and the services that follow it, on a clock the
/// test moves: what the tests of <see cref="AutoAdvanceService"/> and its parts
/// share.</summary>
internal static class AutoAdvanceFixture
{
    /// <summary>The course as these tests script it on a
    /// <see cref="FakeCourseApi"/>.</summary>
    internal sealed class ScriptedCourse
    {
        private readonly NavigationData _data;

        public ScriptedCourse(NavigationData data)
        {
            _data = data;
            Api = new()
            {
                Course = AnswerAsync,
                Command = call =>
                {
                    if (call == "clear") return Task.FromResult(ApiResult.Ok);
                    if (!call.StartsWith("pointIndex=")) return null;
                    OnSetIndex?.Invoke();
                    return Task.FromResult(Result);
                },
            };
        }

        public FakeCourseApi Api { get; }
        public List<string> Calls => Api.Calls;
        public int Asked => Api.Asked;
        public ApiResult Result { get; set; } = ApiResult.Ok;
        public Action? OnSetIndex { get; set; }
        /// <summary>Null: the server is where the data says.</summary>
        public ApiResult<ActiveRoutePoint?>? Server { get; set; }
        /// <summary>What the server tells of moving routes on by
        /// itself.</summary>
        public ServerAutoAdvance AutoAdvance { get; set; } = ServerAutoAdvance.Absent;
        /// <summary>Set to hold the answers back.</summary>
        public TaskCompletionSource? Gate { get; set; }

        private async Task<ApiResult<ServerCourse>> AnswerAsync()
        {
            var answer = Server ?? ApiResult<ActiveRoutePoint?>.Ok(
                new(_data.ActiveRouteHref ?? "", _data.ActiveRoutePointIndex ?? 0, _data.ActiveRouteReverse ?? false));
            // Waypoint n is where ActiveLeg has it, that of another route
            // elsewhere.
            (double, double)? next = answer.Value is { PointIndex: int index } at
                ? (47.0 + index, at.Href == "/resources/routes/b" ? 9.0 : 8.0) : null;
            if (Gate is { } gate) await gate.Task;
            return answer.Success
                ? ApiResult<ServerCourse>.Ok(new(answer.Value, AutoAdvance, next))
                : ApiResult<ServerCourse>.Fail(answer.Error, answer.StatusCode);
        }
    }

    internal sealed class ApproachRule : SingleAlarmRule
    {
        public override AlarmRuleId Id => AlarmRuleId.Approach;
        public string Title => "APPROACH";
        public override int Priority => 250;
        public override bool AutoClear => false;
        public bool Fire { get; set; } = true;
        public string? Key { get; set; }
        public override AlarmInfo? Check(AlarmEvaluationContext ctx) =>
            Fire ? new AlarmInfo(Id, Title, "100 m to WP", AlarmSeverity.Warn, TargetKey: Key
                ?? WaypointApproachAlarmRule.TargetKeyOf(ctx.Data.CourseNextPointLatitude ?? 0, ctx.Data.CourseNextPointLongitude ?? 0)) : null;
    }

    internal sealed class UnclearableAlarms(AlarmManager inner) : ForwardingAlarmManager(inner)
    {
        public override void Clear(AlarmInfo alarm) => throw new InvalidOperationException("boom");
    }

    internal sealed record Fixture(
        AutoAdvanceService Service, NextWaypointOffers Offers, SignalkClient Signalk, ScriptedCourse Course,
        ApproachRule Rule, AlarmManager Alarms, ToastService Toasts, FakeTimeProvider Time, FakeSettings Settings,
        ServerNotificationStore Notifications, CourseQueue Queue)
    {
        public NavigationData Data => Signalk.Data;
    }

    /// <param name="alarmRule">In place of <see cref="ApproachRule"/>.</param>
    /// <param name="alarmsOf">What the banners get in place of the manager.</param>
    internal static Fixture NewFixture(Func<ServerNotificationStore, IAlarmRule>? alarmRule = null,
        Func<AlarmManager, IAlarmManager>? alarmsOf = null)
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var settings = new FakeSettings { AutoAdvanceWaypoints = true };
        var notifications = new ServerNotificationStore(time);
        var signalk = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(time),
            track: new TrackBuffer(TimeProvider.System),
            ais: TestAis.Store(time),
            http: new HttpClient(),
            settings: settings,
            serverNotifs: notifications,
            atons: TestAis.Atons(time),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(time, new FakeBaseUrl()),
            time: time,
            tokens: new FakeTokens());
        var course = new ScriptedCourse(signalk.Data);
        var rule = new ApproachRule();
        var alarms = AlarmManagerFactory.Create([alarmRule?.Invoke(notifications) ?? rule], time, settings);
        var toasts = new ToastService(TestClock.New());
        var queue = new CourseQueue(course.Api, signalk);
        var routes = OnaPlotter.Tests.Services.Resources.ResourceStoreTests.NewStore();
        // One route of its own, and one that was ended early.
        routes.HandleResourceDelta("routes", "b", Route());
        routes.HandleResourceDelta("routes", "early-end", Route(copyOf: "a"));
        var banners = new PassedWaypointBanners(signalk, alarmsOf?.Invoke(alarms) ?? alarms, time);
        var offers = new NextWaypointOffers(signalk, queue, banners, notifications, toasts, time);
        var svc = new AutoAdvanceService(signalk, settings, queue, offers, banners, notifications, toasts, routes, time);
        signalk.MarkConnectionOpened();
        signalk.RaiseConnectionChanged();
        _ = svc.OnDataChanged();
        time.Advance(AutoAdvanceService.LiveSettle);
        return new Fixture(svc, offers, signalk, course, rule, alarms, toasts, time, settings, notifications, queue);
    }

    internal static System.Text.Json.JsonElement Route(string? copyOf = null)
    {
        var route = System.Text.Json.Nodes.JsonNode.Parse("""
            {"name":"Day sail","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8,47],[8,48],[8,49],[8,50],[8,51],[8,52],[8,53]]}}}
            """)!.AsObject();
        if (copyOf is not null) TemporaryRoute.Set(route, "Day sail", copyOf);
        return System.Text.Json.JsonSerializer.SerializeToElement(route);
    }

    internal static void ActiveLeg(NavigationData d, int index = 1, int total = 5)
    {
        d.ApplyCourseNextPointPosition(47.0 + index, 8.0);
        d.Apply("navigation.course.activeRoute.pointIndex", index);
        d.Apply("navigation.course.activeRoute.pointTotal", total);
    }

    internal static readonly TimeSpan Step = TimeSpan.FromMilliseconds(400);

    /// <summary>Runs the detector and moves the clock on a little.</summary>
    internal static async Task Tick(Fixture f)
    {
        var t = f.Service.OnDataChanged();
        f.Time.Advance(Step);
        await t;
    }

    /// <summary>Time passes and the server sends nothing.</summary>
    internal static void Quiet(Fixture f, TimeSpan span)
    {
        for (var t = TimeSpan.Zero; t < span; t += TimeSpan.FromSeconds(1)) f.Time.Advance(TimeSpan.FromSeconds(1));
    }

    internal const string Arrival = "navigation.course.calcValues.arrivalCircleEntered";
    internal const string Perpendicular = "navigation.course.calcValues.perpendicularPassed";
    internal const string RouteA = "/resources/routes/a";
    internal const string EarlyEnd = "/resources/routes/early-end";
    internal const string ServerArrival = "notifications.navigation.arrivalCircleEntered";

    /// <summary>On leg 3 of route a, as is the server.</summary>
    internal static async Task<Fixture> OnLeg3(Func<ServerNotificationStore, IAlarmRule>? rule = null,
        Func<AlarmManager, IAlarmManager>? alarmsOf = null)
    {
        var f = NewFixture(rule, alarmsOf);
        f.Data.ApplyString("navigation.course.activeRoute.href", RouteA);
        ActiveLeg(f.Data, index: 3, total: 9);
        await Tick(f);
        return f;
    }

    internal static async Task Flag(Fixture f, string path, bool value)
    {
        f.Data.ApplyBool(path, value);
        await Tick(f);
    }

    /// <summary>The route is replaced by one that ends earlier, on the way to
    /// the same waypoint; the stream tells the route first.</summary>
    internal static async Task EndEarly(Fixture f, int index, int total)
    {
        f.Data.ApplyString("navigation.course.activeRoute.href", EarlyEnd);
        await Tick(f);
        ActiveLeg(f.Data, index, total);
        await Tick(f);
    }

    /// <summary>The alarms as the app has them, evaluated once a second; the
    /// server moves the course as soon as it is asked to.</summary>
    internal static async Task<Fixture> OnLeg3WithTheRealRule(bool autoAdvance = true)
    {
        var f = await OnLeg3(notifications => new WaypointApproachAlarmRule(notifications));
        f.Settings.AutoAdvanceWaypoints = autoAdvance;
        f.Course.OnSetIndex = () =>
        {
            ActiveLeg(f.Data, index: 4, total: 9);
            f.Data.ApplyBool(Arrival, false);
        };
        f.Alarms.Evaluate(f.Data, []);
        return f;
    }

    internal static void Evaluate(Fixture f, int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            f.Time.Advance(TimeSpan.FromMilliseconds(AlarmManager.EvaluationIntervalMs));
            f.Alarms.Evaluate(f.Data, []);
        }
    }

    /// <summary>The banner of the server's arrival notification.</summary>
    internal static AlarmInfo ServerBanner(Fixture f)
    {
        f.Rule.Key = ServerArrival;
        f.Notifications.Apply(ServerArrival, "alert", "arrived");
        f.Alarms.Evaluate(f.Data, []);
        return f.Alarms.ActiveAlarm!;
    }

    internal static bool Warned(Fixture f) =>
        f.Toasts.Active.Any(t => t.Message.StartsWith("Waypoint reached, but it is not certain which one"));
}

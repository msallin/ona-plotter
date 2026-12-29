using OnaPlotter.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Tests;

public class WaypointCourseApiTests
{
    /// <summary>Stub INavPreferences for CourseApi tests. Returns a
    /// fixed arrival-circle so a regression in body emission shows
    /// up here (the live tests below don't assert the value
    /// individually; the dedicated arrivalCircle test does).</summary>
    private static INavPreferences NewNavPrefs(double arrivalCircleM = 50.0) =>
        new StubNavPrefs(arrivalCircleM);

    private sealed class StubNavPrefs : INavPreferences
    {
        public StubNavPrefs(double arrivalCircleM) { ArrivalCircleMeters = arrivalCircleM; }
        public bool PreferMagneticHeading => false;
        public bool PreferMagneticCourse => false;
        public bool AutoAdvanceWaypoints => true;
        public string SailingMode => "cruise";
        public Colregs.VesselType OwnVesselType => Colregs.VesselType.Power;
        public double ArrivalCircleMeters { get; }
        public string CogReadoutSource => "trueSmoothed";
        public string OwnCogVectorSource => "trueSmoothed";
        public Task SetPreferMagneticHeadingAsync(bool value) => Task.CompletedTask;
        public Task SetAutoAdvanceWaypointsAsync(bool value) => Task.CompletedTask;
        public Task SetSailingModeAsync(string value) => Task.CompletedTask;
        public Task SetOwnVesselTypeAsync(Colregs.VesselType value) => Task.CompletedTask;
        public Task SetArrivalCircleMetersAsync(double value) => Task.CompletedTask;
        public Task SetCogReadoutSourceAsync(string value) => Task.CompletedTask;
        public Task SetOwnCogVectorSourceAsync(string value) => Task.CompletedTask;
    }

    [Test]
    public async Task WaypointApi_GetAll_ParsesLatLon()
    {
        var body = """
        {
            "wp1": { "name": "Marker", "feature": { "type":"Feature",
                "geometry": { "type":"Point", "coordinates": [8.5, 47.4] } } }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<WaypointApi>.Instance);

        var waypoints = await api.GetAllAsync();

        await Assert.That(waypoints.Count).IsEqualTo(1);
        await Assert.That(waypoints[0].Id).IsEqualTo("wp1");
        await Assert.That(waypoints[0].Latitude).IsEqualTo(47.4);
        await Assert.That(waypoints[0].Longitude).IsEqualTo(8.5);
    }

    [Test]
    public async Task WaypointApi_Get_FetchesOneWaypointById()
    {
        // MobService reads the pin's current server state before a
        // corrective deactivate; pin the URL and the parsed MOB fields.
        string? requested = null;
        var body = """
        { "name": "MOB: 14:00:00", "description": "edited",
          "feature": { "type":"Feature",
            "geometry": { "type":"Point", "coordinates": [8.5, 47.4] },
            "properties": { "name": "MOB: 14:00:00", "isMob": true, "isActive": true, "mobAlarmId": "srv-1" } } }
        """;
        var http = ApiTestHelpers.JsonClient(req => { requested = req.RequestUri!.AbsoluteUri; return body; });
        var api = new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<WaypointApi>.Instance);

        var result = await api.GetAsync("wp 1");

        await Assert.That(result.Success).IsTrue();
        await Assert.That(requested).IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v2/api/resources/waypoints/wp%201");
        var wp = result.Value!;
        await Assert.That(wp.Id).IsEqualTo("wp 1");
        await Assert.That(wp.Latitude).IsEqualTo(47.4);
        await Assert.That(wp.IsMob).IsTrue();
        await Assert.That(wp.IsMobActive).IsTrue();
        await Assert.That(wp.MobAlarmId).IsEqualTo("srv-1");
    }

    [Test]
    public async Task WaypointApi_Get_Missing_FailsWith404()
    {
        var http = ApiTestHelpers.JsonClient(_ => "{}", HttpStatusCode.NotFound);
        var api = new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<WaypointApi>.Instance);

        var result = await api.GetAsync("gone");

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.StatusCode).IsEqualTo(404);
    }

    [Test]
    public async Task WaypointApi_Create_EmitsFeatureProperties()
    {
        // Pins the SignalK resource-API compatibility contract: every
        // new waypoint must carry Feature.properties (name +
        // description) in addition to the top-level name and geometry.
        // Peer SignalK clients do not show a waypoint without a
        // properties block.
        string? capturedBody = null;
        string? sentTo = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            sentTo = $"{req.Method} {req.RequestUri!.AbsolutePath}";
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"wpt-new-42\"")
            };
        });
        var api = new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<WaypointApi>.Instance);

        var r = await api.CreateAsync(new("wpt-new-42", "Marker", 47.4, 8.5));

        await Assert.That(r.Success).IsTrue();
        await Assert.That((r.Value!.Id, r.Value.Name, r.Value.Latitude)).IsEqualTo(("wpt-new-42", "Marker", 47.4));
        await Assert.That(sentTo).IsEqualTo("PUT /signalk/v2/api/resources/waypoints/wpt-new-42");
        await Assert.That(capturedBody).IsNotNull();
        // Top-level name preserved for SignalK.
        await Assert.That(capturedBody).Contains("\"name\":\"Marker\"");
        // Feature type + Point geometry with [lon, lat] order.
        await Assert.That(capturedBody).Contains("\"type\":\"Feature\"");
        await Assert.That(capturedBody).Contains("\"type\":\"Point\"");
        await Assert.That(capturedBody).Contains("[8.5,47.4]");
        // Properties block with name + description (SignalK compat).
        await Assert.That(capturedBody).Contains("\"properties\"");
        await Assert.That(capturedBody).Contains("\"description\":\"\"");
    }

    [Test]
    public async Task WaypointApi_PutWithId_WritesTheGivenCreatedAt_NotTheClock()
    {
        // The MOB pin's createdAt is its raise time; a retry PUT landing
        // later must carry that, not the moment it was sent. Null (a pin
        // whose time is unknown) is left out rather than invented.
        var bodies = new List<string>();
        var requests = new List<(HttpMethod Method, string Url)>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            requests.Add((req.Method, req.RequestUri!.AbsoluteUri));
            bodies.Add(req.Content!.ReadAsStringAsync().Result);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2026, 5, 3, 12, 40, 0, TimeSpan.Zero));
        var api = new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), clock, NullLogger<WaypointApi>.Instance);

        await api.PutWithIdAsync("wp-1", "MOB: 14:30:00", 47.4, 8.5, null, true, true, "srv-1",
            createdAt: new DateTime(2026, 5, 3, 12, 30, 0, DateTimeKind.Utc));
        await api.PutWithIdAsync("wp-1", "MOB: 14:30:00", 47.4, 8.5, null, true, false, "srv-1",
            createdAt: null);

        // An instant without a kind is UTC, as Signal K text without an
        // offset is: never written as local wall-clock time.
        await api.PutWithIdAsync("wp-1", "MOB: 14:30:00", 47.4, 8.5, null, true, true, "srv-1",
            createdAt: new DateTime(2026, 5, 3, 12, 30, 0, DateTimeKind.Unspecified));

        await Assert.That(bodies[0]).Contains("\"createdAt\":\"2026-05-03T12:30:00.0000000Z\"");
        await Assert.That(bodies[1]).DoesNotContain("createdAt");
        await Assert.That(bodies[2]).Contains("\"createdAt\":\"2026-05-03T12:30:00.0000000Z\"");
        // Idempotent create-or-update at the client-chosen id.
        foreach (var (method, url) in requests)
        {
            await Assert.That(method).IsEqualTo(HttpMethod.Put);
            await Assert.That(url).IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v2/api/resources/waypoints/wp-1");
        }
        await Assert.That(requests.Count).IsEqualTo(3);
        // The rest of the MOB body still rides along.
        await Assert.That(bodies[0]).Contains("\"isMob\":true");
        await Assert.That(bodies[0]).Contains("\"mobAlarmId\":\"srv-1\"");
        await Assert.That(bodies[0]).Contains("[8.5,47.4]");
    }

    [Test]
    public async Task WaypointApi_Delete_UrlEncodesId()
    {
        string? capturedUrl = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var api = new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<WaypointApi>.Instance);

        await api.DeleteAsync("id with space");

        await Assert.That(capturedUrl).EndsWith("/waypoints/id%20with%20space");
    }

    [Test]
    public async Task CourseApi_SetDestination_PutsHref()
    {
        string? capturedBody = null;
        HttpMethod? capturedMethod = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedMethod = req.Method;
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        var r = await api.SetDestinationAsync("wpt-42");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Put);
        await Assert.That(capturedBody).Contains("/resources/waypoints/wpt-42");
    }

    [Test]
    public async Task CourseApi_SetActiveRoute_PutsExpectedShape()
    {
        // SignalK v2 compat: href uses the v1 relative resource path,
        // not the v2 full API path. pointIndex and reverse must be
        // serialised even at their defaults so the server sees the
        // expected shape. Without this, OnaPlotter can save a route
        // but has no way to start it.
        string? capturedUrl = null;
        string? capturedBody = null;
        HttpMethod? capturedMethod = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            capturedMethod = req.Method;
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        var r = await api.SetActiveRouteAsync("rte-123", pointIndex: 2, reverse: true);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Put);
        await Assert.That(capturedUrl).EndsWith("/signalk/v2/api/vessels/self/navigation/course/activeRoute");
        await Assert.That(capturedBody).Contains("\"href\":\"/resources/routes/rte-123\"");
        await Assert.That(capturedBody).Contains("\"pointIndex\":2");
        await Assert.That(capturedBody).Contains("\"reverse\":true");
    }

    [Test]
    public async Task CourseApi_SetActiveRoute_EncodesIdWithSpecials()
    {
        string? capturedBody = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        await api.SetActiveRouteAsync("my route/01");

        // The slash would otherwise split the href into two segments; URL
        // encoding keeps the id intact for server lookup.
        await Assert.That(capturedBody).Contains("/resources/routes/my%20route%2F01");
    }

    /// <summary>The server answers with a link to its login page, which a toast
    /// would show as it is written.</summary>
    [Test]
    [Arguments("activeRoute")]
    [Arguments("replace")]
    [Arguments("pointIndex")]
    [Arguments("restart")]
    [Arguments("waypoint")]
    [Arguments("position")]
    [Arguments("clear")]
    public async Task CourseApi_ALoginWithoutWriteAccess_IsToldInWords(string command)
    {
        var http = ApiTestHelpers.JsonClient(_ =>
            "You do not have permission to view this resource, <a href='/admin/#/login'>Please Login</a>", HttpStatusCode.Unauthorized);
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        var r = await (command switch
        {
            "activeRoute" => api.SetActiveRouteAsync("r1"),
            "replace" => api.ReplaceActiveRouteAsync("r1", 1),
            "pointIndex" => api.SetPointIndexAsync(1),
            "restart" => api.RestartAsync(),
            "waypoint" => api.SetDestinationAsync("w1"),
            "position" => api.SetDestinationPositionAsync(47, 8),
            _ => api.ClearAsync(),
        });

        await Assert.That((r.Error, r.StatusCode)).IsEqualTo((CourseApi.WriteAccessError, 401));
    }

    /// <summary>The arrival circle can be another plotter's: a body without
    /// one leaves it.</summary>
    [Test]
    public async Task CourseApi_ReplaceActiveRoute_NamesTheRouteAndTheWaypointOnly()
    {
        (string? Path, HttpMethod? Method, string? Body) sent = default;
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent = (req.RequestUri?.AbsolutePath, req.Method, req.Content?.ReadAsStringAsync().Result);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        await api.ReplaceActiveRouteAsync("a/b", 3);

        await Assert.That(sent).IsEqualTo(("/signalk/v2/api/vessels/self/navigation/course/activeRoute", HttpMethod.Put,
            """{"href":"/resources/routes/a%2Fb","pointIndex":3,"reverse":false}"""));
    }

    [Test]
    public async Task CourseApi_GetCourse_ReadsWhereTheLegRuns()
    {
        var http = ApiTestHelpers.JsonClient(_ => """
            {"activeRoute":null,"nextPoint":{"type":"Location","position":{"latitude":54.6,"longitude":11.3}},"previousPoint":null}
            """);
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        var course = (await api.GetCourseAsync()).Value!;

        await Assert.That((course.NextPoint, course.PreviousPoint)).IsEqualTo(((54.6, 11.3), null));
    }

    [Test]
    public async Task CourseApi_Restart_PutsToTheCourse()
    {
        (string? Path, HttpMethod? Method) sent = default;
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent = (req.RequestUri?.AbsolutePath, req.Method);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        await Assert.That((await api.RestartAsync()).Success).IsTrue();
        await Assert.That(sent).IsEqualTo(("/signalk/v2/api/vessels/self/navigation/course/restart", HttpMethod.Put));
    }

    [Test]
    [Arguments("""{"activeRoute":{"href":"/resources/routes/a","pointIndex":3,"reverse":true},"autoAdvance":"off"}""", true, 3, true, "off")]
    [Arguments("""{"activeRoute":{"href":"/resources/routes/a","pointIndex":0}}""", true, 0, false, null)]
    [Arguments("""{"activeRoute":null,"autoAdvance":"either"}""", false, null, false, "either")]
    [Arguments("""{"activeRoute":{"href":"/resources/routes/a"}}""", true, null, false, null)]
    public async Task CourseApi_GetCourse_ReadsTheServersLegAndItsRouteAdvance(string body, bool active, int? index, bool reverse,
        string? autoAdvance)
    {
        var http = ApiTestHelpers.MockClient(req =>
            req.RequestUri!.AbsolutePath == "/signalk/v2/api/vessels/self/navigation/course"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        var r = await api.GetCourseAsync();

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value!.AutoAdvance!.Raw).IsEqualTo(autoAdvance);
        await Assert.That(r.Value.Route).IsEqualTo(active ? new ActiveRoutePoint("/resources/routes/a", index, reverse) : null);
    }

    [Test]
    [Arguments(HttpStatusCode.OK, "{}", null)]
    [Arguments(HttpStatusCode.Unauthorized, "{}", CourseApi.WriteAccessError)]
    [Arguments(HttpStatusCode.Forbidden, """{"state":"FAILED","message":"Unauthorised"}""", CourseApi.WriteAccessError)]
    [Arguments(HttpStatusCode.InternalServerError, """{"state":"FAILED","message":"Unable to save the setting."}""", "Unable to save the setting.")]
    public async Task CourseApi_SetAutoAdvance_PutsTheMode_AndTellsWhyNot(HttpStatusCode status, string answer, string? error)
    {
        (string? Path, HttpMethod? Method, string? Body) sent = default;
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent = (req.RequestUri?.AbsolutePath, req.Method, req.Content?.ReadAsStringAsync().Result);
            return new HttpResponseMessage(status) { Content = new StringContent(answer) };
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        var r = await api.SetAutoAdvanceAsync(RouteAdvanceMode.Perpendicular);

        await Assert.That(sent).IsEqualTo(
            ("/signalk/v2/api/vessels/self/navigation/course/autoAdvance", HttpMethod.Put, """{"value":"perpendicular"}"""));
        await Assert.That((r.Success, r.Error)).IsEqualTo((error is null, error));
    }

    [Test]
    public async Task CourseApi_SetPointIndex_PutsAbsoluteIndex()
    {
        // SignalK v2 Course API: PUT /activeRoute/pointIndex with body
        // {"value": N} jumps to leg N. Used by the "tap a WP on the
        // route polyline to skip to it" gesture. Must hit the
        // dedicated endpoint, not /nextPoint (which expects a relative
        // delta) and not /activeRoute (which would re-resolve the href
        // and is heavier).
        string? capturedUrl = null;
        string? capturedBody = null;
        HttpMethod? capturedMethod = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            capturedMethod = req.Method;
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        var r = await api.SetPointIndexAsync(3);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Put);
        await Assert.That(capturedUrl).EndsWith("/signalk/v2/api/vessels/self/navigation/course/activeRoute/pointIndex");
        await Assert.That(capturedBody).Contains("\"value\":3");
    }

    [Test]
    public async Task CourseApi_SetPointIndex_AcceptsZero()
    {
        // 0 is a legitimate target (jump back to the first leg) and
        // must not be coerced or treated as "no value sent". Pin it.
        string? capturedBody = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        await api.SetPointIndexAsync(0);

        await Assert.That(capturedBody).Contains("\"value\":0");
    }

    [Test]
    public async Task CourseApi_SetPointIndex_SurfacesServerFailure()
    {
        var http = ApiTestHelpers.MockClient(_ =>
            new HttpResponseMessage(HttpStatusCode.BadRequest));
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);
        await Assert.That((await api.SetPointIndexAsync(2)).Success).IsFalse();
    }

    [Test]
    public async Task CourseApi_Clear_DeletesCourse()
    {
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            capturedMethod = req.Method;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), NewNavPrefs(), NullLogger<CourseApi>.Instance);

        var r = await api.ClearAsync();

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Delete);
        await Assert.That(capturedUrl).EndsWith("/signalk/v2/api/vessels/self/navigation/course");
    }

    [Test]
    public async Task CourseApi_SetDestination_IncludesHelmConfiguredArrivalCircle()
    {
        // SignalK v2 Course API accepts an arrivalCircle field on the
        // destination / activeRoute PUT bodies. The server adopts it
        // as the effective navigation.course.arrivalCircle. This test
        // pins that the value flows from INavPreferences through to
        // the wire body for all three Set-* operations.
        string? capturedDest = null;
        string? capturedDestPos = null;
        string? capturedActiveRoute = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            var url = req.RequestUri?.AbsoluteUri ?? string.Empty;
            var body = req.Content?.ReadAsStringAsync().Result;
            if (url.EndsWith("/destination"))
            {
                if (capturedDest is null) capturedDest = body;
                else capturedDestPos = body;
            }
            else if (url.EndsWith("/activeRoute"))
            {
                capturedActiveRoute = body;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new CourseApi(http, ApiTestHelpers.FixedBaseUrl(),
            NewNavPrefs(arrivalCircleM: 75.0), NullLogger<CourseApi>.Instance);

        await api.SetDestinationAsync("wpt-1");
        await api.SetDestinationPositionAsync(47.4, 8.5);
        await api.SetActiveRouteAsync("rte-1");

        await Assert.That(capturedDest).Contains("\"arrivalCircle\":75");
        await Assert.That(capturedDestPos).Contains("\"arrivalCircle\":75");
        await Assert.That(capturedActiveRoute).Contains("\"arrivalCircle\":75");
    }

    [Test]
    public async Task AutopilotApi_AdjustHeading_Puts_The_Angle_In_Radians()
    {
        var (api, sent) = Autopilot(HttpStatusCode.OK);

        var result = await api.AdjustHeadingAsync(10);

        await Assert.That(result.Success).IsTrue();
        var (method, path, body) = sent.Single();
        await Assert.That((method, path)).IsEqualTo((HttpMethod.Put, "/signalk/v2/api/vessels/self/autopilots/_default/target/adjust"));
        await Assert.That(body!["value"]!.GetValue<double>()).IsEqualTo(0.17453).Within(0.00001);
        await Assert.That(body["units"]!.GetValue<string>()).IsEqualTo("rad");
    }

    [Test]
    public async Task AutopilotApi_SetState_Puts_The_State()
    {
        var (api, sent) = Autopilot(HttpStatusCode.OK);

        var result = await api.SetStateAsync("auto");

        await Assert.That(result.Success).IsTrue();
        var (method, path, body) = sent.Single();
        await Assert.That((method, path)).IsEqualTo((HttpMethod.Put, "/signalk/v2/api/vessels/self/autopilots/_default/state"));
        await Assert.That(body!.ToJsonString()).IsEqualTo("""{"value":"auto"}""");
    }

    // A server without the Autopilot API.
    [Test]
    public async Task AutopilotApi_The_Commands_Fail_When_The_Server_Does_Not_Know_Them()
    {
        var (api, _) = Autopilot(HttpStatusCode.NotFound);

        await Assert.That((await api.SetStateAsync("auto")).StatusCode).IsEqualTo(404);
        await Assert.That((await api.AdjustHeadingAsync(10)).Success).IsFalse();
    }

    private static (AutopilotApi Api, List<(HttpMethod Method, string Path, JsonNode? Body)> Sent) Autopilot(HttpStatusCode answer)
    {
        var sent = new List<(HttpMethod, string, JsonNode?)>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent.Add((req.Method, req.RequestUri!.AbsolutePath, JsonNode.Parse(req.Content!.ReadAsStringAsync().Result)));
            return new HttpResponseMessage(answer);
        });
        return (new AutopilotApi(http, ApiTestHelpers.FixedBaseUrl()), sent);
    }

    [Test]
    public async Task PathApi_FlattensNavPaths()
    {
        var body = """
        {
            "navigation": {
                "speedOverGround": { "value": 5.0 },
                "position": { "value": {} }
            }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new PathApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<PathApi>.Instance);

        var paths = await api.GetAvailablePathsAsync();

        await Assert.That(paths).Contains("navigation.position");
        await Assert.That(paths).Contains("navigation.speedOverGround");
    }
}

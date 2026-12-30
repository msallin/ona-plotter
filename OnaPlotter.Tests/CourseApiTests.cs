using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class CourseApiTests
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
    // A route without a readable name is none; the rest of the course reads.
    [Arguments("""{"activeRoute":{"href":"\ud800"},"autoAdvance":"off"}""", false, null, false, "off")]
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
}

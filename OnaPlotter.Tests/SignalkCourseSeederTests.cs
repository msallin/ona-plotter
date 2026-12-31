using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the SignalK v2 Course REST seeder's parsing in isolation.
/// SignalkClientCourseTests still drives the integration path (via
/// SignalkClient.SeedSelfCourseFromRestAsync, the test shim that
/// delegates here), so these tests focus on the seeder contract:
/// every recognised leaf lands on NavigationData, OnDataChanged
/// fires once when something seeded, 404 stays silent.
/// </summary>
public class SignalkCourseSeederTests
{
    [Test]
    public async Task SeedAsync_FullCourseBody_PopulatesEveryLeafAndFiresOnce()
    {
        // The single fully-loaded body the production server emits
        // when a route is active. Pin the contract: every leaf lands
        // and OnDataChanged fires exactly once.
        const string body = """
        {
          "activeRoute": {
            "href":"/resources/routes/abc-123",
            "name":"Skye Passage",
            "pointIndex":2,
            "pointTotal":7
          },
          "nextPoint": {
            "type":"RoutePoint",
            "position":{"latitude":58.41,"longitude":-6.27}
          },
          "previousPoint": {
            "type":"VesselPosition",
            "position":{"latitude":57.99,"longitude":-5.83}
          }
        }
        """;
        var data = new NavigationData(TestClock.New());
        int calls = 0;
        Uri? asked = null;
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.JsonClient(req => { asked = req.RequestUri; return body; }), new FakeBaseUrl(), data,
            NullLogger<SignalkCourseSeeder>.Instance,
            onDataChanged: () => calls++);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.ActiveRouteHref).IsEqualTo("/resources/routes/abc-123");
        await Assert.That(data.ActiveRouteName).IsEqualTo("Skye Passage");
        await Assert.That(data.ActiveRoutePointIndex).IsEqualTo(2);
        await Assert.That(data.ActiveRoutePointTotal).IsEqualTo(7);
        await Assert.That(data.CourseNextPointLatitude).IsEqualTo(58.41);
        await Assert.That(data.CourseNextPointLongitude).IsEqualTo(-6.27);
        await Assert.That(data.CoursePreviousPointLatitude).IsEqualTo(57.99);
        await Assert.That(data.CoursePreviousPointLongitude).IsEqualTo(-5.83);
        await Assert.That(data.HasActiveCourse).IsTrue();
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(asked!.AbsolutePath)
            .IsEqualTo("/signalk/v2/api/vessels/self/navigation/course");
    }

    [Test]
    [Arguments("185.2", 185.2)]
    [Arguments("\"185.2\"", null)]
    [Arguments("null", null)]
    public async Task SeedAsync_ArrivalCircle_IsKnownFromTheStart(string circle, double? metres)
    {
        string body = $$$"""{"arrivalCircle":{{{circle}}},"nextPoint":{"position":{"latitude":58.41,"longitude":-6.27} } }""";
        var data = new NavigationData(TestClock.New());
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.JsonClient(_ => body), new FakeBaseUrl(), data,
            NullLogger<SignalkCourseSeeder>.Instance, onDataChanged: () => { });

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.CourseArrivalCircleMeters).IsEqualTo(metres);
        await Assert.That(data.CourseNextPointLatitude).IsEqualTo(58.41);
    }

    [Test]
    public async Task SeedAsync_ReversedRoute_SeedsTheDirection()
    {
        // Undo of a stopped route restores its direction: the seed must
        // carry it, a route followed backwards included.
        const string body = """
        {
          "activeRoute": { "href":"/resources/routes/abc-123", "reverse":true, "pointIndex":1, "pointTotal":4 },
          "nextPoint": { "position":{"latitude":58.41,"longitude":-6.27} }
        }
        """;
        var data = new NavigationData(TestClock.New());
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.JsonClient(_ => body), new FakeBaseUrl(), data,
            NullLogger<SignalkCourseSeeder>.Instance, onDataChanged: () => { });

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.ActiveRouteReverse).IsTrue();
    }

    [Test]
    public async Task SeedAsync_Route_Without_Reverse_Is_Forward_Even_After_A_Reversed_One()
    {
        // A server that omits reverse means forward: a value left from an
        // earlier reversed route must not make Undo reverse this one.
        const string body = """
        {
          "activeRoute": { "href":"/resources/routes/def-456", "pointIndex":0, "pointTotal":3 },
          "nextPoint": { "position":{"latitude":58.41,"longitude":-6.27} }
        }
        """;
        var data = new NavigationData(TestClock.New());
        data.ApplyBool(OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteReverse, true);
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.JsonClient(_ => body), new FakeBaseUrl(), data,
            NullLogger<SignalkCourseSeeder>.Instance, onDataChanged: () => { });

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.ActiveRouteReverse).IsFalse();
    }

    /// <summary>A server without the setting, as on the connection before,
    /// so that only the course can be news.</summary>
    private static NavigationData WithoutRouteAdvance()
    {
        var data = new NavigationData(TestClock.New());
        data.SeedServerAutoAdvance(ServerAutoAdvance.Absent, data.ServerAutoAdvanceRevision);
        return data;
    }

    // Older / partial server responses carry a part of a course, which the
    // map still wants.
    [Test]
    [Arguments("""{"nextPoint":{"position":{"latitude":12.0,"longitude":-34.0}}}""")]
    [Arguments("""{"arrivalCircle":185.2}""")]
    public async Task SeedAsync_APartOfACourse_IsNews(string body)
    {
        await Assert.That(await Seed(WithoutRouteAdvance(), body)).IsEqualTo(1);
    }

    [Test]
    [Arguments("nextPoint")]
    [Arguments("previousPoint")]
    [Arguments("href")]
    [Arguments("pointIndex")]
    public async Task SeedAsync_WhateverIsLeftOfACourse_GoesWithIt(string held)
    {
        var data = WithoutRouteAdvance();
        if (held == "nextPoint") data.ApplyCourseNextPointPosition(10.0, 20.0);
        if (held == "previousPoint") data.ApplyCoursePreviousPointPosition(9.0, 19.0);
        if (held == "href") data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/old");
        if (held == "pointIndex") data.Apply("navigation.course.activeRoute.pointIndex", 3);

        int calls = await Seed(data, "{}");

        await Assert.That((data.HasActiveCourse, data.HasPreviousPoint, data.ActiveRouteHref, data.ActiveRoutePointIndex))
            .IsEqualTo((false, false, null, null));
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task SeedAsync_ASnapshotOvertakenByTheStream_IsNoNews()
    {
        var data = WithoutRouteAdvance();
        int calls = 0;
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.JsonClient(_ =>
            {
                data.ApplyCourseNextPointPosition(1.0, 2.0);
                return """{"nextPoint":{"position":{"latitude":12.0,"longitude":-34.0}}}""";
            }),
            new FakeBaseUrl(), data, NullLogger<SignalkCourseSeeder>.Instance, onDataChanged: () => calls++);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.CourseNextPointLatitude).IsEqualTo(1.0);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("{}", HttpStatusCode.OK, false)] // no active route: nothing to redraw
    [Arguments("[]", HttpStatusCode.OK, null)] // a misbehaving server
    [Arguments("", HttpStatusCode.NotFound, null)] // no v2 Course API or course provider
    // A next point without a position must not put NaN on the chart.
    [Arguments("{\"nextPoint\":{\"type\":\"RoutePoint\",\"position\":{\"latitude\":\"bad\"}}}", HttpStatusCode.OK, false)]
    public async Task SeedAsync_NothingNew_DoesNotFireOnDataChanged(string body, HttpStatusCode status, bool? advances)
    {
        var data = new NavigationData(TestClock.New());
        // As on the connection before.
        data.SeedServerAutoAdvance(advances is null ? null : ServerAutoAdvance.Absent, data.ServerAutoAdvanceRevision);
        int calls = 0;
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.JsonClient(_ => body, status),
            new FakeBaseUrl(), data,
            NullLogger<SignalkCourseSeeder>.Instance,
            onDataChanged: () => calls++);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.HasActiveCourse).IsFalse();
        await Assert.That(data.CourseNextPointLatitude).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task SeedAsync_OfAConnectionThatEnded_HasNoAnswer()
    {
        var seeder = new SignalkCourseSeeder(ApiTestHelpers.JsonClient(_ => "{}"), new FakeBaseUrl(),
            new NavigationData(TestClock.New()), NullLogger<SignalkCourseSeeder>.Instance, onDataChanged: () => { });

        await Assert.That(await seeder.SeedAsync(new CancellationToken(canceled: true))).IsFalse();
    }

    [Test]
    public async Task SeedAsync_TransportException_LogsButDoesNotThrow()
    {
        // Network failure must not crash the receive loop. ResourceHttp
        // logs it at Warning against the course URL and the seed returns.
        var data = new NavigationData(TestClock.New());
        int calls = 0;
        var logger = new RecordingLogger<SignalkCourseSeeder>();
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.MockClient(_ => throw new HttpRequestException("boom")),
            new FakeBaseUrl(), data,
            logger,
            onDataChanged: () => calls++);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.HasActiveCourse).IsFalse();
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(logger.Entries.Any(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("navigation/course"))).IsTrue();
    }

    [Test]
    [Arguments("""{"autoAdvance":"perpendicular"}""", HttpStatusCode.OK, false, "perpendicular")]
    // The server has become one without the setting.
    [Arguments("{}", HttpStatusCode.OK, false, null)]
    // It has no Course API: only what an earlier connection told no longer
    // counts.
    [Arguments("", HttpStatusCode.NotFound, false, null)]
    [Arguments("", HttpStatusCode.NotFound, true, "either")]
    public async Task SeedAsync_TellsWhetherTheServerMovesRoutesOn_AlsoWithoutACourse(string body, HttpStatusCode status,
        bool toldOnThisConnection, string? raw)
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.autoAdvance", "either");
        if (!toldOnThisConnection) data.EndConnection();
        int calls = 0;
        var seeder = new SignalkCourseSeeder(ApiTestHelpers.JsonClient(_ => body, status), new FakeBaseUrl(), data,
            NullLogger<SignalkCourseSeeder>.Instance, onDataChanged: () => calls++);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.ServerAutoAdvance?.Raw).IsEqualTo(raw);
        await Assert.That(data.ServerAutoAdvance is null).IsEqualTo(status != HttpStatusCode.OK && !toldOnThisConnection);
        await Assert.That(calls).IsEqualTo(toldOnThisConnection ? 0 : 1);
    }

    [Test]
    public async Task SeedAsync_ACourseThatMovedMeanwhile_KeepsTheStreamsCourse_AndTakesTheRouteAdvance()
    {
        var data = WithActiveRoute();
        int calls = 0;
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.JsonClient(_ =>
            {
                data.Apply("navigation.course.activeRoute.pointIndex", 4);
                return """{"activeRoute":null,"nextPoint":null,"autoAdvance":"either"}""";
            }),
            new FakeBaseUrl(), data, NullLogger<SignalkCourseSeeder>.Instance, onDataChanged: () => calls++);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.ActiveRoutePointIndex).IsEqualTo(4);
        await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
        await Assert.That(calls).IsEqualTo(1);
    }

    private static NavigationData WithActiveRoute()
    {
        var d = new NavigationData(TestClock.New());
        d.ApplyString("navigation.course.activeRoute.href", "/resources/routes/old");
        d.ApplyString("navigation.course.activeRoute.name", "Old Route");
        d.Apply("navigation.course.activeRoute.pointIndex", 3);
        d.Apply("navigation.course.activeRoute.pointTotal", 5);
        d.ApplyCourseNextPointPosition(10.0, 20.0);
        d.ApplyCoursePreviousPointPosition(9.0, 19.0);
        return d;
    }

    private static async Task<int> Seed(NavigationData data, string body)
    {
        int calls = 0;
        var seeder = new SignalkCourseSeeder(
            ApiTestHelpers.JsonClient(_ => body),
            new FakeBaseUrl(), data,
            NullLogger<SignalkCourseSeeder>.Instance,
            onDataChanged: () => calls++);
        await seeder.SeedAsync(CancellationToken.None);
        return calls;
    }

    [Test]
    [Arguments("""{"activeRoute":null,"nextPoint":null,"previousPoint":null}""")]
    [Arguments("{}")]
    public async Task SeedAsync_CourseClearedOnServerWhileOffline_ClearsLocalCourse(string body)
    {
        // The course was cleared on the server (another plotter, the
        // autopilot head) while this plotter was offline. The seed is
        // the only signal: the delta stream doesn't replay a clear that
        // happened before we subscribed. Keeping the stale course would
        // steer the helm, the autopilot route mode and auto-advance at
        // a waypoint nobody is navigating to.
        var data = WithActiveRoute();

        int calls = await Seed(data, body);

        await Assert.That(data.HasActiveCourse).IsFalse();
        await Assert.That(data.ActiveRouteHref).IsNull();
        await Assert.That(data.ActiveRoutePointIndex).IsNull();
        await Assert.That(data.HasPreviousPoint).IsFalse();
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task SeedAsync_RouteReplacedByGoTo_ClearsRouteKeepsNextPoint()
    {
        // Server now has a single-waypoint go-to (no activeRoute): the
        // old route identity and leg index must go.
        var data = WithActiveRoute();

        int calls = await Seed(data, """
        {"activeRoute":null,"nextPoint":{"position":{"latitude":11.0,"longitude":21.0}}}
        """);

        await Assert.That(data.ActiveRouteHref).IsNull();
        await Assert.That(data.ActiveRouteName).IsNull();
        await Assert.That(data.ActiveRoutePointIndex).IsNull();
        await Assert.That(data.ActiveRoutePointTotal).IsNull();
        await Assert.That(data.CourseNextPointLatitude).IsEqualTo(11.0);
        await Assert.That(data.HasPreviousPoint).IsFalse();
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task SeedAsync_RouteWithoutALeg_DropsTheOneHeld()
    {
        var data = WithActiveRoute();

        await Seed(data, """{"activeRoute":{"href":"/resources/routes/old"},"nextPoint":{"position":{"latitude":10.0,"longitude":20.0}}}""");

        await Assert.That(data.ActiveRouteHref).IsEqualTo("/resources/routes/old");
        await Assert.That(data.ActiveRoutePointIndex).IsNull();
        await Assert.That(data.ActiveRoutePointTotal).IsNull();
    }

    [Test]
    public async Task SeedAsync_CourseStillActive_KeepsLiveLegFlags()
    {
        // A reconnect seed for a course that is still active must not
        // reset the leg flags: dropping perpendicularPassed to null and
        // back to true on the next delta would look like a fresh edge
        // to auto-advance and skip a waypoint.
        var data = WithActiveRoute();
        data.ApplyBool("navigation.course.calcValues.perpendicularPassed", true);

        await Seed(data, """
        {"activeRoute":{"href":"/resources/routes/old","pointIndex":3,"pointTotal":5},
         "nextPoint":{"position":{"latitude":10.0,"longitude":20.0}},
         "previousPoint":{"position":{"latitude":9.0,"longitude":19.0}}}
        """);

        await Assert.That(data.PerpendicularPassed).IsTrue();
        await Assert.That(data.HasActiveCourse).IsTrue();
    }
}

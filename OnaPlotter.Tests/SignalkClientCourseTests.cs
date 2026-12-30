using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the REST seed of the course (<c>SignalkCourseSeeder</c>): what a route
/// activated before this client connected brings, and that the stream wins over
/// an answer it overtook. Deltas are routed in
/// <see cref="SignalkSelfDeltaRoutingTests"/>.
/// </summary>
public class SignalkClientCourseTests
{
    private static string Delta(string path, string valueJson) => $@"{{
      ""context"":""vessels.urn:mrn:imo:mmsi:261006533"",
      ""updates"":[{{
        ""timestamp"":""2026-04-24T02:00:00.000Z"",
        ""values"":[{{ ""path"":""{path}"", ""value"":{valueJson} }}]
      }}]
    }}";

    private static SignalkClient NewClientWithHttp(HttpClient http)
    {
        var c = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(TestClock.New()),
            track: new TrackBuffer(TestClock.New()),
            ais: TestAis.Store(),
            http: http,
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(TestClock.New()),
            atons: TestAis.Atons(),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(TestClock.New(), new FakeBaseUrl()),
            time: TestClock.New(),
            tokens: new FakeTokens());
        c.SetSelfContext("vessels.urn:mrn:imo:mmsi:261006533");
        return c;
    }

    [Test]
    public async Task SeedFromRest_PopulatesActiveRouteAndFiresOnDataChanged()
    {
        // The seed exists specifically for the page-reload path: a
        // route that was already active on the SignalK server before
        // this client connected won't appear on the delta stream
        // (subscriptions only fire on change), so /v2/api/.../course
        // is the only way to learn about it. Pin the contract: a
        // success response with an activeRoute object lands every
        // expected leaf in NavigationData and notifies subscribers.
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
        Uri? requested = null;
        var c = NewClientWithHttp(ApiTestHelpers.JsonClient(req =>
        {
            requested = req.RequestUri;
            return body;
        }));
        bool fired = false;
        c.OnDataChanged += () => fired = true;

        await c.SeedSelfCourseFromRestAsync(CancellationToken.None);

        await Assert.That(c.Data.ActiveRouteHref).IsEqualTo("/resources/routes/abc-123");
        await Assert.That(c.Data.ActiveRouteName).IsEqualTo("Skye Passage");
        await Assert.That(c.Data.ActiveRoutePointIndex).IsEqualTo(2);
        await Assert.That(c.Data.ActiveRoutePointTotal).IsEqualTo(7);
        await Assert.That(c.Data.CourseNextPointLatitude).IsEqualTo(58.41);
        await Assert.That(c.Data.CourseNextPointLongitude).IsEqualTo(-6.27);
        await Assert.That(c.Data.CoursePreviousPointLatitude).IsEqualTo(57.99);
        await Assert.That(c.Data.CoursePreviousPointLongitude).IsEqualTo(-5.83);
        await Assert.That(c.Data.HasActiveCourse).IsTrue();
        await Assert.That(fired).IsTrue();
        await Assert.That(requested!.AbsolutePath)
            .IsEqualTo("/signalk/v2/api/vessels/self/navigation/course");
    }

    [Test]
    public async Task SeedFromRest_SubscriberAddedAfterSeed_StillSeesActiveCourse()
    {
        // The Map page subscribes to OnDataChanged late (after a slow
        // sequence of REST seeds and chart setup). If the SignalK seed
        // races ahead and fires before the page subscribes, the
        // subscriber misses the event - but it still must be able to
        // observe the seeded state on Data when its own kick runs.
        // This is the contract Map.razor relies on for the catch-up
        // HandleDataChanged() call after subscribing.
        const string body = """
        {"activeRoute":{"href":"/resources/routes/x","name":"X","pointIndex":0,"pointTotal":2},
         "nextPoint":{"position":{"latitude":1.0,"longitude":2.0}}}
        """;
        var c = NewClientWithHttp(ApiTestHelpers.JsonClient(_ => body));

        await c.SeedSelfCourseFromRestAsync(CancellationToken.None);

        // Late subscriber: did NOT see the OnDataChanged from the seed,
        // but still finds the state on Data.
        bool lateFired = false;
        c.OnDataChanged += () => lateFired = true;
        await Assert.That(c.Data.HasActiveCourse).IsTrue();
        await Assert.That(c.Data.ActiveRouteHref).IsEqualTo("/resources/routes/x");
        await Assert.That(lateFired).IsFalse();
    }

    [Test]
    public async Task SeedFromRest_NotFound_DoesNotFireOnDataChanged()
    {
        // Some plotters / older SignalK servers return 404 on the v2
        // course endpoint when no route is active. The seed must
        // tolerate this silently - no exception, no spurious
        // OnDataChanged that would trigger redraw work.
        var c = NewClientWithHttp(ApiTestHelpers.JsonClient(_ => "", HttpStatusCode.NotFound));
        bool fired = false;
        c.OnDataChanged += () => fired = true;

        await c.SeedSelfCourseFromRestAsync(CancellationToken.None);

        await Assert.That(c.Data.ActiveRouteHref).IsNull();
        await Assert.That(c.Data.HasActiveCourse).IsFalse();
        await Assert.That(fired).IsFalse();
    }

    /// <summary>Runs <see cref="OnSend"/> while the request is in flight,
    /// standing in for a delta that lands before the response.</summary>
    private sealed class InFlightHandler(string body) : HttpMessageHandler
    {
        public Action? OnSend { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            OnSend?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Test]
    public async Task SeedFromRest_CourseClearedDuringFetch_DoesNotResurrectIt()
    {
        // Another plotter clears the route while our GET is in flight;
        // the snapshot still shows it active and must be dropped.
        const string body = """
        {
          "activeRoute": {"href":"/resources/routes/abc-123","name":"R","pointIndex":0,"pointTotal":3},
          "nextPoint": {"type":"RoutePoint","position":{"latitude":50.0,"longitude":-1.0}}
        }
        """;
        var handler = new InFlightHandler(body);
        var c = NewClientWithHttp(new HttpClient(handler));
        handler.OnSend = () => c.ProcessMessage(Delta("navigation.course.activeRoute", "null"));

        await c.SeedSelfCourseFromRestAsync(CancellationToken.None);

        await Assert.That(c.Data.ActiveRouteHref).IsNull();
        await Assert.That(c.Data.HasActiveCourse).IsFalse();
    }

    [Test]
    public async Task SeedFromRest_RouteActivatedDuringFetch_IsNotCleared()
    {
        // A route goes live on the stream while the GET that predates it
        // is in flight; the empty snapshot must not clear it.
        var handler = new InFlightHandler("{}");
        var c = NewClientWithHttp(new HttpClient(handler));
        handler.OnSend = () =>
        {
            c.ProcessMessage(Delta("navigation.course.activeRoute",
                """{"href":"/resources/routes/abc-123","name":"R","pointIndex":0,"pointTotal":3}"""));
            c.ProcessMessage(Delta("navigation.course.nextPoint",
                """{"type":"RoutePoint","position":{"latitude":50.0,"longitude":-1.0}}"""));
        };

        await c.SeedSelfCourseFromRestAsync(CancellationToken.None);

        await Assert.That(c.Data.ActiveRouteHref).IsEqualTo("/resources/routes/abc-123");
        await Assert.That(c.Data.HasActiveCourse).IsTrue();
    }
}

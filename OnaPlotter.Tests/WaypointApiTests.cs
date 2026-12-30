using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class WaypointApiTests
{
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
}

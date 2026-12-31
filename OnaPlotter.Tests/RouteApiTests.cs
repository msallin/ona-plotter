using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;
using OnaPlotter.Utilities;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class RouteApiTests
{
    // A client that answers every request with a success, and counts them.
    private static (RouteApi Api, Func<int> Requests) Counting(string answer = "{}")
    {
        int requests = 0;
        var http = ApiTestHelpers.JsonClient(_ => { requests++; return answer; });
        return (new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance), () => requests);
    }

    private static SignalkRoute Stored(string json) =>
        ResourceNormalizer.Route("r1", ResourceNormalizer.ReadRoute(JsonElement.Parse(json))!)!;

    [Test]
    public async Task ARouteTheServerAnswersWithNull_IsUnreadable()
    {
        var (api, _) = Counting("null");

        await Assert.That((await api.GetAsync("r1")).IsUnreadable).IsTrue();
        await Assert.That((await api.GetGeometryAsync("/resources/routes/r1")).IsUnreadable).IsTrue();
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{ "feature": {} }""")]
    public async Task ARouteWithoutALine_HasNoGeometry(string body)
    {
        var (api, _) = Counting(body);

        var geometry = await api.GetGeometryAsync("/resources/routes/r1");
        await Assert.That((geometry.IsUnreadable, geometry.Error)).IsEqualTo((true, "route without readable points"));
    }

    [Test]
    public async Task ARouteOfOnePoint_IsNeitherCreatedNorSaved()
    {
        var (api, requests) = Counting();
        var stored = Stored("""{ "feature": { "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } }""");

        var created = await api.CreateAsync("r2", "One", [[47, 8]]);
        var saved = await api.UpdateAsync(stored, new([[47, 8]], null, [[[47, 8], [48, 9]]]));

        await Assert.That((created.Outcome, saved.Outcome, requests()))
            .IsEqualTo((WriteOutcome.Refused, WriteOutcome.Refused, 0));
        await Assert.That(saved.Error).IsEqualTo("a route needs at least 2 waypoints");
    }

    [Test]
    public async Task AWaypointOffTheChart_IsNotSaved()
    {
        var (api, requests) = Counting();
        var stored = Stored("""{ "feature": { "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } }""");

        var saved = await api.UpdateAsync(stored, new([[47, 8], [91, 9]], null, [[[47, 8], [48, 9]]]));

        await Assert.That((saved.Error, requests())).IsEqualTo(("a waypoint of it is not on the chart", 0));
    }

    [Test]
    public async Task ARouteWithoutAnId_IsNotWritten()
    {
        var (api, requests) = Counting();
        // Read from a body, which carries no id of its own.
        var stored = ResourceNormalizer.ReadRoute(JsonElement.Parse(
            """{ "feature": { "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } }"""))!;

        var saved = await api.UpdateAsync(stored, new(null, null, [], Name: "New"));

        await Assert.That((saved.Error, requests())).IsEqualTo(("route id required", 0));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ARouteThatLostItsLine_IsNotWrittenOver(bool hasFeature)
    {
        var (api, requests) = Counting();
        var stored = new SignalkRoute { Id = "r1", Feature = hasFeature ? new() : null };

        var saved = await api.UpdateAsync(stored, new([[47, 8], [48, 9]], null, [[[47, 8], [48, 9]]]));

        await Assert.That((saved.Outcome, requests())).IsEqualTo((WriteOutcome.Changed, 0));
    }

    [Test]
    public async Task ARouteWhoseNameWasTakenAway_IsNotRenamed()
    {
        var (api, requests) = Counting();
        var stored = Stored("""{ "feature": { "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } }""");

        var saved = await api.UpdateAsync(stored, new(null, null, [], Name: "New", KnownNames: ["Old"]));

        await Assert.That((saved.Outcome, saved.Error, requests()))
            .IsEqualTo((WriteOutcome.Changed, "another client renamed it", 0));
    }

    // The name it had when the edit began: none.
    [Test]
    public async Task ARouteStillWithoutAName_TakesOne()
    {
        var (api, requests) = Counting();
        var stored = Stored("""{ "feature": { "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } }""");

        var saved = await api.UpdateAsync(stored, new(null, null, [], Name: "New", KnownNames: [""]));

        await Assert.That((saved.Success, requests())).IsEqualTo((true, 1));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ACopyOfARouteWithoutALine_IsMadeOfTheNewPoints(bool hasFeature)
    {
        var (api, _) = Counting();
        var original = new SignalkRoute { Id = "r1", Feature = hasFeature ? new() : null };

        var copy = await api.CreateAsync("r2", "Copy", [[47, 8], [48, 9]], copyOf: original);

        await Assert.That(copy.Value!.Feature!.Geometry!.Coordinates.ToLineString()!.Length).IsEqualTo(2);
    }

    [Test]
    public async Task GetAll_EmptyDictReturnsEmptyList()
    {
        var http = ApiTestHelpers.JsonClient(_ => "{}");
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var routes = await api.GetAllAsync();
        await Assert.That(routes.Count).IsEqualTo(0);
    }

    [Test]
    public async Task GetAll_FiltersNonLineStringGeometry()
    {
        var body = """
        {
            "r1": {
                "name": "Route 1",
                "feature": { "type": "Feature", "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } }
            },
            "r2": {
                "name": "Point",
                "feature": { "type": "Feature", "geometry": { "type": "Point", "coordinates": [8,47] } }
            }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var routes = await api.GetAllAsync();
        await Assert.That(routes.Count).IsEqualTo(1);
        await Assert.That(routes[0].Id).IsEqualTo("r1");
        await Assert.That(routes[0].Name).IsEqualTo("Route 1");
    }

    [Test]
    public async Task GetAll_OneUnreadableRoute_TheOthersStillLoad()
    {
        // Another client's route that is no feature: dropped alone.
        var body = """
        {
            "bad": { "name": "Bad", "feature": { "type": 5, "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } },
            "ok": { "name": "Good", "feature": { "type": "Feature", "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var routes = await api.GetAllAsync();

        await Assert.That(routes.Select(r => r.Id).ToArray()).IsEquivalentTo(new[] { "ok" });
        await Assert.That(routes[0].Stored).IsNotNull();
    }

    [Test]
    [Arguments("5")]
    [Arguments("\"\\ud800\"")]
    public async Task GetAll_ATextThatIsNone_CostsTheRouteOnlyThatText(string broken)
    {
        var http = ApiTestHelpers.JsonClient(_ => $$"""
            { "r1": { "name": {{broken}}, "description": {{broken}}, "feature": { "type": "Feature",
                "properties": { "name": {{broken}}, "description": {{broken}} },
                "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } } }
            """);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var route = (await api.GetAllAsync()).Single();

        await Assert.That((route.Id, route.Name, route.EffectiveDescription)).IsEqualTo(("r1", (string?)null, (string?)null));
    }

    [Test]
    public async Task GetAll_FailureThrows_SoItIsNotTakenForAnEmptyServer()
    {
        var http = ApiTestHelpers.JsonClient(_ => "", HttpStatusCode.ServiceUnavailable);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        await Assert.That(async () => await api.GetAllAsync()).Throws<HttpRequestException>();
    }

    // Followed by its href, a route may write a number as text; the list
    // leaves such a route out.
    [Test]
    public async Task ADistanceThatIsText_IsReadForTheGeometry_NotForTheRoute()
    {
        const string Route = """
            { "name": "R", "distance": "12.0",
              "feature": { "type": "Feature", "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } }
            """;
        var api = new RouteApi(ApiTestHelpers.JsonClient(_ => Route), ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        await Assert.That((await api.GetGeometryAsync("/resources/routes/r1")).Value!.Coords.Length).IsEqualTo(2);
        await Assert.That((await api.GetAsync("r1")).Success).IsFalse();
    }

    [Test]
    public async Task GetGeometry_ReturnsPointMetaLinedUpWithTheCoords()
    {
        var body = """
        { "name": "Route", "feature": { "type": "Feature",
          "geometry": { "type": "LineString", "coordinates": [[8.5,47.4],[9.0,48.0]] },
          "properties": { "coordinatesMeta": [
            {"name":"WP1","description":"a"}, {"name":"Buoy C","description":"c"} ] } } }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var geometry = (await api.GetGeometryAsync("/resources/routes/abc")).Value;

        await Assert.That(geometry!.Coords.Length).IsEqualTo(2);
        await Assert.That(geometry.Coords[0]).IsEquivalentTo(new[] { 47.4, 8.5 });
        await Assert.That(geometry.PointMeta!.Length).IsEqualTo(2);
        await Assert.That(geometry.PointMeta[0]!.Description).IsEqualTo("a");
        await Assert.That(geometry.PointMeta[1]!.Name).IsEqualTo("Buoy C");
    }

    [Test]
    [Arguments("[[8.5,47.4],[null,1],[9.0,48.0]]")]
    [Arguments("[]")]
    [Arguments("null")]
    public async Task GetGeometry_APointThatCannotBeRead_FailsTheRoute_AsAnAnswerOfTheServer(string coordinates)
    {
        // Left out, it would shift the number of every later waypoint.
        var body = $$"""
        { "name": "Route", "feature": { "type": "Feature",
          "geometry": { "type": "LineString", "coordinates": {{coordinates}} } } }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var r = await api.GetGeometryAsync("/resources/routes/abc");

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsEqualTo(200);
    }

    [Test]
    public async Task GetGeometry_RouteWithoutMeta_HasNullPointMeta()
    {
        var body = """
        { "name": "Route", "feature": { "type": "Feature",
          "geometry": { "type": "LineString", "coordinates": [[8.5,47.4],[9.0,48.0]] } } }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var geometry = (await api.GetGeometryAsync("/resources/routes/abc")).Value;

        await Assert.That(geometry!.Coords.Length).IsEqualTo(2);
        await Assert.That(geometry.PointMeta).IsNull();
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound)]
    [Arguments(HttpStatusCode.ServiceUnavailable)]
    public async Task GetGeometry_TellsAMissingRouteFromAnOutage(HttpStatusCode status)
    {
        var http = ApiTestHelpers.JsonClient(_ => "", status);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var r = await api.GetGeometryAsync("/resources/routes/abc");

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsEqualTo((int)status);
    }

    [Test]
    public async Task GetGeometry_TransportTimeoutOrMalformed_Fails()
    {
        foreach (var http in ApiTestHelpers.FailingClients())
        {
            var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
            await Assert.That((await api.GetGeometryAsync("/resources/routes/abc")).Success).IsFalse();
        }
    }

    [Test]
    public async Task GetGeometry_UsesCorrectUrl()
    {
        string? capturedUrl = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"feature":{"geometry":{"coordinates":[]}}}""",
                    System.Text.Encoding.UTF8, "application/json")
            };
        });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        await api.GetGeometryAsync("abc/xyz");

        // ID is URL-encoded and nested under the v2 path.
        await Assert.That(capturedUrl).IsEqualTo($"{ApiTestHelpers.TestBase}/signalk/v2/api/resources/routes/abc%2Fxyz");
    }

    [Test]
    public async Task Create_PutsAtTheGivenId_AndReturnsTheRoute()
    {
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            capturedMethod = req.Method;
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(
                    """{"state":"COMPLETED","statusCode":201,"id":"abc-123"}""",
                    System.Text.Encoding.UTF8, "application/json"),
            };
        });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var r = await api.CreateAsync("abc-123", "My Route", [[47.0, 8.0], [48.0, 9.0]]);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value!.Id).IsEqualTo("abc-123");
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Put);
        await Assert.That(capturedUrl).IsEqualTo($"{ApiTestHelpers.TestBase}/signalk/v2/api/resources/routes/abc-123");
    }

    [Test]
    public async Task Create_EmitsCompleteGeoJsonFeature()
    {
        // GeoJSON requires `properties` on every Feature, and freeboard-sk
        // expects coordinatesMeta one-per-waypoint. Guard the payload shape.
        string body = string.Empty;
        var http = ApiTestHelpers.MockClient(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        await api.CreateAsync("abc-123", "Test Route", [[47.0, 8.0], [48.0, 9.0], [49.0, 10.0]]);

        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var root = doc.RootElement;

        // Top-level SignalK route name.
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("Test Route");

        // feature.properties must always be present (GeoJSON spec).
        var feature = root.GetProperty("feature");
        await Assert.That(feature.GetProperty("type").GetString()).IsEqualTo("Feature");

        var props = feature.GetProperty("properties");
        await Assert.That(props.ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Object);
        await Assert.That(props.GetProperty("name").GetString()).IsEqualTo("Test Route");
        await Assert.That(props.GetProperty("description").GetString()).IsEqualTo("");

        // One coordinatesMeta entry per waypoint.
        var meta = props.GetProperty("coordinatesMeta");
        await Assert.That(meta.GetArrayLength()).IsEqualTo(3);
        await Assert.That(meta[0].GetProperty("name").GetString()).IsEqualTo("WP1");
        await Assert.That(meta[2].GetProperty("name").GetString()).IsEqualTo("WP3");

        // Coordinates flipped to GeoJSON [lon, lat] order.
        var coords = feature.GetProperty("geometry").GetProperty("coordinates");
        await Assert.That(coords[0][0].GetDouble()).IsEqualTo(8.0);
        await Assert.That(coords[0][1].GetDouble()).IsEqualTo(47.0);
    }

    [Test]
    public async Task Create_WithPointMetaAndDescription_EmitsThem()
    {
        string body = string.Empty;
        var http = ApiTestHelpers.MockClient(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        await api.CreateAsync("abc-123", "R", [[47.0, 8.0], [48.0, 9.0]],
            [new RoutePointMeta(null, "16:00 TWS 13.9"), null], "ECMWF");

        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var root = doc.RootElement;
        await Assert.That(root.GetProperty("description").GetString()).IsEqualTo("ECMWF");
        var meta = root.GetProperty("feature").GetProperty("properties").GetProperty("coordinatesMeta");
        await Assert.That(meta[0].GetProperty("name").GetString()).IsEqualTo("WP1");
        await Assert.That(meta[0].GetProperty("description").GetString()).IsEqualTo("16:00 TWS 13.9");
        await Assert.That(meta[1].TryGetProperty("description", out _)).IsFalse();
    }

    [Test]
    public async Task Create_ACopy_KeepsWhatTheEditDoesNotWrite_ButNotTheIdentity()
    {
        var stored = ResourceNormalizer.ReadRoute(System.Text.Json.JsonElement.Parse("""
            { "id": "r1", "createdAt": "2026-01-01T00:00:00Z", "timestamp": "2026-01-02T00:00:00Z", "name": "Home", "color": "red",
              "feature": { "id": "r1", "type": "Feature",
                "geometry": { "type": "LineString", "coordinates": [[8,47,12],[9,48,13]] },
                "properties": { "skIcon": "flag",
                  "coordinatesMeta": [ { "href": "/resources/waypoints/a" }, { "href": "/resources/waypoints/b" } ] } } }
            """))!;
        stored.Id = "r1";
        string body = string.Empty;
        var http = ApiTestHelpers.MockClient(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        // The second point moved.
        await api.CreateAsync("abc-123", "Home (copy)", [[47.0, 8.0], [48.5, 9.0]], copyOf: stored);

        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var root = doc.RootElement;
        var feature = root.GetProperty("feature");
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("Home (copy)");
        await Assert.That(root.GetProperty("color").GetString()).IsEqualTo("red");
        await Assert.That(feature.GetProperty("properties").GetProperty("skIcon").GetString()).IsEqualTo("flag");
        await Assert.That(feature.GetProperty("geometry").GetProperty("coordinates").GetRawText()).IsEqualTo("[[8,47,12],[9,48.5]]");
        var meta = feature.GetProperty("properties").GetProperty("coordinatesMeta");
        await Assert.That(meta[0].GetProperty("href").GetString()).IsEqualTo("/resources/waypoints/a");
        await Assert.That(meta[1].TryGetProperty("href", out _)).IsFalse();
        foreach (var key in new[] { "id", "createdAt", "timestamp" })
            await Assert.That(root.TryGetProperty(key, out _)).IsFalse();
        await Assert.That(feature.TryGetProperty("id", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ARouteWithTextThatCannotBeWritten_IsRefused_AndNotSent(bool isCopy)
    {
        // Half a surrogate pair, which another client may have left there.
        var stored = ResourceNormalizer.Route("r1", ResourceNormalizer.ReadRoute(System.Text.Json.JsonElement.Parse("""
            { "name": "Home", "plannedBy": "\ud800",
              "feature": { "type": "Feature", "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } }
            """))!)!;
        int requests = 0;
        var http = ApiTestHelpers.MockClient(_ => { requests++; return new HttpResponseMessage(HttpStatusCode.OK); });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var r = isCopy
            ? await api.CreateAsync("abc-123", "Home (copy)", [[47.0, 8.0], [48.0, 9.0]], copyOf: stored)
            : await api.UpdateAsync(stored, new RouteChanges(null, null, [], "Away"));

        await Assert.That((r.Outcome, requests)).IsEqualTo((WriteOutcome.Refused, 0));
        await Assert.That(r.Error!).Contains("could not be made");
    }

    [Test]
    public async Task GetAll_MalformedCoordinatesMeta_RouteStillListed()
    {
        // A peer client's odd coordinatesMeta must not drop the route list.
        var body = """
        {
            "r1": { "name": "Odd", "feature": { "type": "Feature",
                "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] },
                "properties": { "coordinatesMeta": [ 5, { "name": 7 } ] } } },
            "r2": { "name": "Fine", "feature": { "type": "Feature",
                "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] },
                "properties": { "coordinatesMeta": [ { "name": "WP1", "description": "d" }, { "name": "WP2" } ] } } }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var routes = await api.GetAllAsync();
        await Assert.That(routes.Count).IsEqualTo(2);
        var fine = routes.Single(r => r.Id == "r2");
        await Assert.That(fine.Feature!.Properties!.PointMeta![0]).IsEqualTo(new RoutePointMeta("WP1", "d"));
    }
}

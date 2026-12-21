using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class RouteApiTests
{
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
        // Another client's route with a non-string name: dropped alone.
        var body = """
        {
            "bad": { "name": 5, "feature": { "type": "Feature", "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] } } },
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
    public async Task GetAll_FailureReturnsEmpty()
    {
        var http = ApiTestHelpers.JsonClient(_ => "", HttpStatusCode.ServiceUnavailable);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var routes = await api.GetAllAsync();
        await Assert.That(routes.Count).IsEqualTo(0);
    }

    [Test]
    public async Task GetCoordinates_ReturnsLatLonPairs()
    {
        var body = """
        { "name": "Route", "feature": { "type": "Feature",
          "geometry": { "type": "LineString", "coordinates": [[8.5,47.4],[9.0,48.0]] } } }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var coords = await api.GetCoordinatesAsync("/resources/routes/abc");

        await Assert.That(coords).IsNotNull();
        await Assert.That(coords!.Length).IsEqualTo(2);
        await Assert.That(coords[0][0]).IsEqualTo(47.4);
        await Assert.That(coords[0][1]).IsEqualTo(8.5);
    }

    [Test]
    public async Task GetGeometry_ReturnsPointMetaLinedUpWithTheCoords()
    {
        // The middle position is unreadable: both arrays skip it.
        var body = """
        { "name": "Route", "feature": { "type": "Feature",
          "geometry": { "type": "LineString", "coordinates": [[8.5,47.4],[null,1],[9.0,48.0]] },
          "properties": { "coordinatesMeta": [
            {"name":"WP1","description":"a"}, {"name":"WP2"}, {"name":"Buoy C","description":"c"} ] } } }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var geometry = await api.GetGeometryAsync("/resources/routes/abc");

        await Assert.That(geometry!.Coords.Length).IsEqualTo(2);
        await Assert.That(geometry.PointMeta!.Length).IsEqualTo(2);
        await Assert.That(geometry.PointMeta[0]!.Description).IsEqualTo("a");
        await Assert.That(geometry.PointMeta[1]!.Name).IsEqualTo("Buoy C");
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

        var geometry = await api.GetGeometryAsync("/resources/routes/abc");

        await Assert.That(geometry!.Coords.Length).IsEqualTo(2);
        await Assert.That(geometry.PointMeta).IsNull();
    }

    [Test]
    public async Task GetGeometry_FailureReturnsNull()
    {
        var http = ApiTestHelpers.JsonClient(_ => "", HttpStatusCode.ServiceUnavailable);
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        await Assert.That(await api.GetGeometryAsync("/resources/routes/abc")).IsNull();
    }

    [Test]
    public async Task GetCoordinates_UsesCorrectUrl()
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

        await api.GetCoordinatesAsync("abc/xyz");

        // ID is URL-encoded and nested under the v2 path.
        await Assert.That(capturedUrl).IsEqualTo($"{ApiTestHelpers.TestBase}/signalk/v2/api/resources/routes/abc%2Fxyz");
    }

    [Test]
    public async Task SaveAsync_PostsToRoutesEndpoint_AndReturnsId_StructuredResponse()
    {
        // signalk-server 2.x returns the new-id inside a structured
        // envelope. Pin that we parse it correctly AND expose the
        // id on ApiResult<string>.Value so the caller can activate
        // the route without refetching the resource list.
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

        var r = await api.SaveAsync("My Route", [[47.0, 8.0], [48.0, 9.0]]);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value).IsEqualTo("abc-123");
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Post);
        await Assert.That(capturedUrl).IsEqualTo($"{ApiTestHelpers.TestBase}/signalk/v2/api/resources/routes");
    }

    [Test]
    public async Task SaveAsync_AcceptsBareStringResponse_LegacyServers()
    {
        // Older signalk-server builds return just the UUID as a
        // bare JSON string. PostCreateAsync -> ParseCreatedId still
        // unwraps that shape.
        var http = ApiTestHelpers.MockClient(_ =>
            new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("\"legacy-uuid\"",
                    System.Text.Encoding.UTF8, "application/json"),
            });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var r = await api.SaveAsync("My Route", [[47.0, 8.0], [48.0, 9.0]]);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value).IsEqualTo("legacy-uuid");
    }

    [Test]
    public async Task SaveAsync_Fails_WhenServerReturnsNoId()
    {
        // 2xx with an empty body means the server accepted the
        // create but didn't surface an id - the caller has nothing
        // to activate, so treat this as a failure.
        var http = ApiTestHelpers.MockClient(_ =>
            new HttpResponseMessage(HttpStatusCode.Created));
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        var r = await api.SaveAsync("My Route", [[47.0, 8.0], [48.0, 9.0]]);
        await Assert.That(r.Success).IsFalse();
    }

    [Test]
    public async Task SaveAsync_EmitsCompleteGeoJsonFeature()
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

        await api.SaveAsync("Test Route", [[47.0, 8.0], [48.0, 9.0], [49.0, 10.0]]);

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
    public async Task SaveAsync_WithPointMetaAndDescription_EmitsThem()
    {
        string body = string.Empty;
        var http = ApiTestHelpers.MockClient(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        await api.SaveAsync("R", [[47.0, 8.0], [48.0, 9.0]],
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
    public async Task UpdateAsync_WithPointMeta_PutsSameShape()
    {
        string body = string.Empty;
        HttpMethod? method = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            method = req.Method;
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

        await api.UpdateAsync(new SignalkRoute { Id = "id1" }, "R", [[47.0, 8.0], [48.0, 9.0]],
            [new RoutePointMeta("Buoy", "red"), null], "desc");

        await Assert.That(method).IsEqualTo(HttpMethod.Put);
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var meta = doc.RootElement.GetProperty("feature").GetProperty("properties").GetProperty("coordinatesMeta");
        await Assert.That(meta[0].GetProperty("name").GetString()).IsEqualTo("Buoy");
        await Assert.That(meta[0].GetProperty("description").GetString()).IsEqualTo("red");
        await Assert.That(meta[1].GetProperty("name").GetString()).IsEqualTo("WP2");
        await Assert.That(doc.RootElement.GetProperty("description").GetString()).IsEqualTo("desc");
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

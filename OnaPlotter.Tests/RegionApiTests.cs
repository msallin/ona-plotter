using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class RegionApiTests
{
    private static RegionApi Api(HttpClient http) =>
        new(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<RegionApi>.Instance);

    private static SignalkRegion Triangle() =>
        new() { Id = "rgn-1", OuterRings = [[[47.40, 8.50], [47.41, 8.51], [47.42, 8.50], [47.40, 8.50]]] };

    [Test]
    public async Task ARegionWithoutAnId_IsNotWritten()
    {
        int requests = 0;
        var api = Api(ApiTestHelpers.JsonClient(_ => { requests++; return "{}"; }));
        var region = Triangle();
        region.Id = "";

        var saved = await api.UpdatePolygonAsync(region, new(null, [], Name: "New"));

        await Assert.That((saved.Outcome, saved.Error, requests))
            .IsEqualTo((WriteOutcome.Refused, "region id required", 0));
    }

    public static IEnumerable<Func<(double[][] Vertices, string Why)>> NoOutlines() =>
    [
        () => ([[47, 8], [48, 8]], "polygon needs at least 3 vertices"),
        () => ([[47, 8], [48, 8], [49, 8]], "the vertices are all on one line or not on the chart"),
        () => ([[47, 8], [48, 8], null!], "polygon vertex missing lat / lon"),
        () => ([[47, 8], [48, 8], [48]], "polygon vertex missing lat / lon"),
    ];

    [Test]
    [MethodDataSource(nameof(NoOutlines))]
    public async Task AnOutlineThatCannotBeOne_IsNotWritten_AndTheHelmIsToldWhy(double[][] vertices, string why)
    {
        int requests = 0;
        var api = Api(ApiTestHelpers.JsonClient(_ => { requests++; return "{}"; }));

        var saved = await api.UpdatePolygonAsync(Triangle(), new(vertices, Triangle().OuterRings));

        await Assert.That((saved.Outcome, saved.Error, requests)).IsEqualTo((WriteOutcome.Refused, why, 0));
    }

    [Test]
    public async Task ARegionThatWasNotReadWhole_IsNotWritten_AndTheHelmIsToldWhy()
    {
        var api = Api(ApiTestHelpers.JsonClient(_ => "{}"));
        var region = ResourceNormalizer.Region("g1", ResourceNormalizer.ReadRegion(JsonElement.Parse("""
            { "feature": { "type": "Feature", "geometry": { "type": "Polygon", "coordinates": [[[8,47],[null,47],[9,48],[8,47]]] } } }
            """)));

        var saved = await api.UpdatePolygonAsync(region, new(null, [], Name: "New"));

        await Assert.That(saved.Error).IsEqualTo("part of it on the server could not be read");
    }

    [Test]
    public async Task CreateCircle_EmitsPolygonGeometryWithProperties()
    {
        // As other SignalK clients read it: the name and description in
        // the properties too.
        string? capturedBody = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"rgn-new-1\""),
            };
        });
        var api = Api(http);

        var r = await api.CreateCircleAsync(new NewRegion("rgn-new-1", "Anchorage", "Holds well"), 47.4, 8.5, 300);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value!.Id).IsEqualTo("rgn-new-1");
        await Assert.That(capturedBody).IsNotNull();
        await Assert.That(capturedBody).Contains("\"name\":\"Anchorage\"");
        await Assert.That(capturedBody).Contains("\"description\":\"Holds well\"");
        await Assert.That(capturedBody).Contains("\"type\":\"Feature\"");
        await Assert.That(capturedBody).Contains("\"type\":\"Polygon\"");
        await Assert.That(capturedBody).Contains("\"properties\"");
    }

    [Test]
    public async Task GetAll_ParsesPolygonCoordinates()
    {
        // Polygon coordinates nested three deep: [ring[ [lon, lat], ...] ]
        var body = """
        {
            "rgn-1": {
                "name": "Kelp",
                "description": "watch the prop",
                "feature": {
                    "type": "Feature",
                    "geometry": {
                        "type": "Polygon",
                        "coordinates": [[[8.5, 47.4], [8.6, 47.4], [8.6, 47.5], [8.5, 47.5], [8.5, 47.4]]]
                    }
                }
            }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = Api(http);

        var regions = await api.GetAllAsync();

        await Assert.That(regions.Count).IsEqualTo(1);
        var r = regions[0];
        await Assert.That(r.Id).IsEqualTo("rgn-1");
        await Assert.That(r.Name).IsEqualTo("Kelp");
        await Assert.That(r.OuterRings.Count).IsEqualTo(1);

        // Coordinates should have been swapped from [lon, lat] to [lat, lon].
        var ring = r.OuterRings[0];
        await Assert.That(ring.Length).IsEqualTo(5);
        await Assert.That(ring[0][0]).IsEqualTo(47.4); // lat first
        await Assert.That(ring[0][1]).IsEqualTo(8.5);
    }

    [Test]
    public async Task GetAll_ParsesMultiPolygonOuterRings()
    {
        // MultiPolygon: list of polygons, each with its own outer+inner rings.
        var body = """
        {
            "rgn-mp": {
                "name": "Two islets",
                "feature": {
                    "type": "Feature",
                    "geometry": {
                        "type": "MultiPolygon",
                        "coordinates": [
                            [[[8.5, 47.4], [8.6, 47.4], [8.55, 47.5], [8.5, 47.4]]],
                            [[[9.0, 47.4], [9.1, 47.4], [9.05, 47.5], [9.0, 47.4]]]
                        ]
                    }
                }
            }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = Api(http);

        var regions = await api.GetAllAsync();

        await Assert.That(regions.Count).IsEqualTo(1);
        // Both outer rings extracted; holes ignored.
        await Assert.That(regions[0].OuterRings.Count).IsEqualTo(2);
    }

    [Test]
    public async Task GetAll_KeepsRegionsWithoutAValidOutline_WithoutRings()
    {
        // Listed, so that the helm is told of a hazard and can delete it.
        var body = """
        {
            "rgn-bad-point": {
                "name": "Not a region",
                "feature": { "type": "Feature",
                             "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } }
            },
            "rgn-no-feature": { "name": "Nothing" },
            "rgn-degenerate": {
                "feature": { "type": "Feature",
                             "geometry": { "type": "Polygon", "coordinates": [[[8.5, 47.4]]] } }
            },
            "rgn-unreadable": { "name": "Rocks", "isHazard": true, "feature": 5 }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = Api(http);

        var regions = await api.GetAllAsync();
        await Assert.That(regions.Count).IsEqualTo(4);
        await Assert.That(regions.All(r => r.OuterRings.Count == 0 && !r.IsPartial)).IsTrue();
        await Assert.That(regions.Single(r => r.IsHazard).Name).IsEqualTo("Rocks");
    }

    [Test]
    [Arguments("[null, 47.4]")]
    [Arguments("[\"x\", 47.4]")]
    [Arguments("[8.6]")]
    [Arguments("[8.6, 1e999]")]
    [Arguments("[8.6, 97.4]")]
    [Arguments("\"nope\"")]
    public async Task GetAll_RegionWithInvalidVertex_HasNoOutline_OthersLoad(string badVertex)
    {
        // Dropping just the vertex would distort the polygon (a hazard
        // region would lose a corner), so the ring goes whole.
        var body = $$"""
        {
            "rgn-bad": {
                "name": "Kelp",
                "feature": { "type": "Feature", "geometry": { "type": "Polygon",
                    "coordinates": [[[8.5, 47.4], {{badVertex}}, [8.6, 47.4], [8.6, 47.5], [8.5, 47.4]]] } }
            },
            "rgn-ok": {
                "name": "Fine",
                "feature": { "type": "Feature", "geometry": { "type": "Polygon",
                    "coordinates": [[[1.0, 2.0], [1.1, 2.0], [1.1, 2.1], [1.0, 2.0]]] } }
            }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = Api(http);

        var regions = await api.GetAllAsync();

        await Assert.That(regions.Count).IsEqualTo(2);
        await Assert.That(regions.Single(r => r.Id == "rgn-bad").OuterRings.Count).IsEqualTo(0);
        await Assert.That(regions.Single(r => r.Id == "rgn-ok").OuterRings.Count).IsEqualTo(1);
    }

    [Test]
    public async Task GetAll_MultiPolygonWithOneInvalidVertex_KeepsTheOtherPolygon_AsPartial()
    {
        var body = """
        {
            "rgn-1": { "feature": { "type": "Feature", "geometry": { "type": "MultiPolygon",
                "coordinates": [
                    [[[1.0, 2.0], [1.1, 2.0], [1.1, 2.1], [1.0, 2.0]]],
                    [[[3.0, 4.0], [null, 4.0], [3.1, 4.1], [3.0, 4.0]]]
                ] } } }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = Api(http);

        var region = (await api.GetAllAsync()).Single();

        await Assert.That(region.OuterRings.Count).IsEqualTo(1);
        await Assert.That(region.OuterRings[0][0][0]).IsEqualTo(2.0);
        await Assert.That(region.IsPartial).IsTrue();
        await Assert.That(region.UnreadOutlines.Single()).Contains("null");
    }

    [Test]
    [Arguments("""{ "type": "MultiPolygon", "coordinates": [[[[8.5,47.4],[8.6,47.4],[8.5,47.5]]], [[["x",47.4]]]] }""")]
    [Arguments("""{ "type": "Polygon", "coordinates": [[["x",47.4]]] }""")]
    [Arguments("""{ "type": "GeometryCollection", "geometries": [] }""")]
    public async Task UpdatePolygon_RefusesARegionNotReadWhole(string geometry)
    {
        // The helm has not seen what could not be read. Only the list is asked for.
        int requests = 0;
        var http = ApiTestHelpers.MockClient(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{ "rgn-1": { "feature": { "type": "Feature", "geometry": {{geometry}} } } }"""),
            };
        });
        var api = Api(http);
        var region = (await api.GetAllAsync()).Single();

        var result = await api.UpdatePolygonAsync(region, new RegionEdit(
            [[47.40, 8.50], [47.41, 8.51], [47.42, 8.50]], region.OuterRings, "Reefs", IsHazard: true));

        await Assert.That(result.Success).IsFalse();
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    public async Task CreatePolygon_Closes_Ring_And_Swaps_To_GeoJson_Order()
    {
        // Freeform polygon: the page sends [lat, lon] order, API
        // has to emit GeoJSON [lon, lat] order and auto-close by repeating
        // the first vertex. Peer SignalK clients assume a closed ring.
        string? capturedBody = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"rgn-poly-1\""),
            };
        });
        var api = Api(http);

        var vertices = new[]
        {
            new[] { 47.40, 8.50 },
            new[] { 47.41, 8.51 },
            new[] { 47.42, 8.50 },
        };
        var r = await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Triangle", "T-test"), vertices);

        await Assert.That(r.Success).IsTrue();
        // The region as the server has it now, for the chart and the alarm.
        await Assert.That((r.Value!.Id, r.Value.Name, r.Value.OuterRings.Count)).IsEqualTo(("rgn-poly-1", "Triangle", 1));
        await Assert.That(capturedBody).IsNotNull();
        // GeoJSON [lon, lat] ordering (first vertex).
        await Assert.That(capturedBody).Contains("[8.5,47.4]");
        // Ring must be closed; first vertex repeats at the end. The JSON
        // serializer emits the ring inline so we can find the closing
        // pair after the last distinct vertex.
        int firstIdx = capturedBody!.IndexOf("[8.5,47.4]");
        int lastIdx = capturedBody.LastIndexOf("[8.5,47.4]");
        await Assert.That(lastIdx).IsGreaterThan(firstIdx);
        await Assert.That(capturedBody).Contains("\"type\":\"Polygon\"");
        await Assert.That(capturedBody).Contains("\"name\":\"Triangle\"");
    }

    [Test]
    public async Task ANewRegion_WritesItsCreationTimeAsTheSerializerDoes()
    {
        // Not SignalkTimestamp's seven digits, which waypoints and notes write.
        string? body = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, 123, TimeSpan.Zero));
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), time, NullLogger<RegionApi>.Instance);

        await api.CreatePolygonAsync(new NewRegion("r1", "R", ""), [[47.40, 8.50], [47.41, 8.51], [47.42, 8.50]]);

        await Assert.That(body).Contains(
            """
            "createdAt":"2026-01-02T03:04:05.123Z","centerLat":null,"centerLon":null,"radiusMeters":null
            """);
    }

    [Test]
    public async Task AnEditedRing_IsClosedByItsFirstPoint_AndTheRestGoesBackAsStored()
    {
        const string Regions = """
            { "r1": { "feature": { "type": "Feature", "geometry": { "type": "MultiPolygon", "coordinates": [
              [ [[8.50,47.40,3.0],[8.51,47.41],[8.50,47.42],[8.50,47.40,3.0]], [[8.501,47.401],[8.502,47.401],[8.501,47.402],[8.501,47.401]] ],
              [ [[9.0,47.0],[9.1,47.0],[9.0,47.1],[9.0,47.0]] ] ] } } } }
            """;
        string? body = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            if (req.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Regions) };
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = Api(http);
        var region = (await api.GetAllAsync()).Single();

        await api.UpdatePolygonAsync(region, new RegionEdit(
            [[47.40, 8.50], [47.41, 8.52], [47.42, 8.50]], region.OuterRings));

        await Assert.That(JsonDocument.Parse(body!).RootElement.GetProperty("feature").GetProperty("geometry").GetRawText())
            .IsEqualTo("""{"type":"MultiPolygon","coordinates":[[[[8.50,47.40,3.0],[8.52,47.41],[8.50,47.42],[8.50,47.40,3.0]],[[8.501,47.401],[8.502,47.401],[8.501,47.402],[8.501,47.401]]],[[[9.0,47.0],[9.1,47.0],[9.0,47.1],[9.0,47.0]]]]}""");
    }

    public static IEnumerable<Func<double[][]?>> NotSavable() =>
    [
        () => null,
        () => [],
        () => [[47.4, 8.5], [47.5, 8.5]],
        () => [[47.4, 8.5], [47.5], [47.6, 8.6]],          // no longitude
        () => [[47.4, 8.5], [47.5, 8.6], [47.6, 8.7]],     // on one line
        () => [[47.4, 8.5], [47.4, 8.5], [47.4, 8.5]],
        () => [[47.4, 8.5], [95.0, 8.5], [47.5, 8.6]],     // off the chart
    ];

    [Test]
    [MethodDataSource(nameof(NotSavable))]
    public async Task Polygon_ThatWouldNotBeReadBack_IsNotSaved(double[][]? vertices)
    {
        int requests = 0;
        var http = ApiTestHelpers.MockClient(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"never\"") };
        });
        var api = Api(http);

        await Assert.That((await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Line", "", IsHazard: true), vertices!)).Success).IsFalse();
        // No vertices in an edit leaves the outline as it is.
        if (vertices is not null)
            await Assert.That((await api.UpdatePolygonAsync(Triangle(), new RegionEdit(vertices, Triangle().OuterRings, "Line", IsHazard: true))).Success).IsFalse();
        await Assert.That(requests).IsEqualTo(0);
    }

    [Test]
    [Arguments(HttpStatusCode.Created, WriteOutcome.Stored)]
    [Arguments(HttpStatusCode.Forbidden, WriteOutcome.Refused)]
    [Arguments(HttpStatusCode.InternalServerError, WriteOutcome.Refused)]
    [Arguments(HttpStatusCode.BadGateway, WriteOutcome.Unknown)]
    [Arguments(HttpStatusCode.ServiceUnavailable, WriteOutcome.Unknown)]
    [Arguments(HttpStatusCode.GatewayTimeout, WriteOutcome.Unknown)]
    [Arguments(HttpStatusCode.RequestTimeout, WriteOutcome.Unknown)]
    [Arguments((HttpStatusCode)524, WriteOutcome.Unknown)]
    [Arguments(null, WriteOutcome.Unknown)]
    public async Task ANewRegion_IsPutAtItsId_AndTheOutcomeSaysWhatIsKnown(HttpStatusCode? status, WriteOutcome outcome)
    {
        string? sent = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent = $"{req.Method} {req.RequestUri!.Segments[^1]}";
            return status is { } s ? new HttpResponseMessage(s) : throw new HttpRequestException("reset");
        });
        var api = Api(http);

        var r = await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Reef", ""), Triangle().OuterRings[0]);

        await Assert.That(sent).IsEqualTo("PUT rgn-poly-1");
        await Assert.That(r.Outcome).IsEqualTo(outcome);
        await Assert.That(r.Error is null).IsEqualTo(r.Success);
    }

    [Test]
    // At the top level, where the alarm reads it, and in the properties.
    [Arguments(true, new[] { ",\"isHazard\":true,", "\"description\":\"rocky\",\"isHazard\":true}" })]
    // Left out: a region is decorative.
    [Arguments(null, new[] { "\"isHazard\":false" })]
    public async Task CreatePolygon_WritesTheHazardFlag(bool? isHazard, string[] written)
    {
        string? captured = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            captured = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"rgn-poly-1\""),
            };
        });
        var api = Api(http);
        var region = isHazard is { } flag
            ? new NewRegion("rgn-poly-1", "Reefs", "rocky", IsHazard: flag)
            : new NewRegion("rgn-poly-1", "Reefs", "rocky");

        var r = await api.CreatePolygonAsync(region, [[47.40, 8.50], [47.41, 8.51], [47.42, 8.50]]);

        await Assert.That(r.Success).IsTrue();
        foreach (var part in written) await Assert.That(captured).Contains(part);
    }

    [Test]
    public async Task UpdatePolygon_EmitsIsHazardFlag()
    {
        // PUT path mirrors POST - a re-save with the flag set must
        // round-trip the new value, and a re-save with it cleared must
        // round-trip the false explicitly (so toggling OFF actually
        // disarms the alarm rather than silently keeping the old true).
        var bodies = new List<string>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            bodies.Add(req.Content?.ReadAsStringAsync().Result ?? "");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var api = Api(http);

        var setOn = await api.UpdatePolygonAsync(Triangle(), new RegionEdit(null, [], IsHazard: true));
        var setOff = await api.UpdatePolygonAsync(Triangle(), new RegionEdit(null, [], IsHazard: false));

        await Assert.That(setOn.Success).IsTrue();
        await Assert.That(setOff.Success).IsTrue();
        await Assert.That(bodies.Count).IsEqualTo(2);
        await Assert.That(bodies[0]).Contains("\"isHazard\":true");
        await Assert.That(bodies[1]).Contains("\"isHazard\":false");
    }

    [Test]
    public async Task GetAll_ParsesIsHazard_TopLevel()
    {
        var body = """
        {
            "rgn-1": {
                "name": "Hazard Reef",
                "description": "rocky",
                "isHazard": true,
                "feature": {
                    "type": "Feature",
                    "geometry": {
                        "type": "Polygon",
                        "coordinates": [[[8.5, 47.4], [8.6, 47.4], [8.6, 47.5], [8.5, 47.5], [8.5, 47.4]]]
                    }
                }
            },
            "rgn-2": {
                "name": "Decorative",
                "feature": {
                    "type": "Feature",
                    "geometry": {
                        "type": "Polygon",
                        "coordinates": [[[8.5, 47.4], [8.6, 47.4], [8.55, 47.5], [8.5, 47.4]]]
                    }
                }
            }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = Api(http);

        var regions = await api.GetAllAsync();
        await Assert.That(regions.Count).IsEqualTo(2);

        var hazard = regions.Single(r => r.Id == "rgn-1");
        await Assert.That(hazard.IsHazard).IsTrue();

        // Region without the field defaults to false (existing
        // decorative regions keep their pre-feature behaviour).
        var decor = regions.Single(r => r.Id == "rgn-2");
        await Assert.That(decor.IsHazard).IsFalse();
    }

    [Test]
    public async Task Delete_UrlEncodesId()
    {
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedMethod = req.Method;
            capturedUrl = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var api = Api(http);

        var r = await api.DeleteAsync("id with space");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Delete);
        await Assert.That(capturedUrl).EndsWith("/regions/id%20with%20space");
    }

    [Test]
    public async Task ARegionWithTextThatCannotBeWritten_IsRefused_AndNotSent()
    {
        // Half a surrogate pair, which another client may have left there.
        var stored = ResourceNormalizer.Region("g1", ResourceNormalizer.ReadRegion(JsonElement.Parse("""
            { "name": "Reef", "survey": "\ud800", "feature": { "type": "Feature",
              "geometry": { "type": "Polygon", "coordinates": [[[8,47],[9,47],[9,48],[8,47]]] } } }
            """)));
        int requests = 0;
        var http = ApiTestHelpers.MockClient(_ => { requests++; return new HttpResponseMessage(HttpStatusCode.OK); });
        var api = Api(http);

        var r = await api.UpdatePolygonAsync(stored, new RegionEdit(null, [stored.OuterRings[0]], IsHazard: true));

        await Assert.That((r.Outcome, requests)).IsEqualTo((WriteOutcome.Refused, 0));
        await Assert.That(r.Error!).Contains("could not be made");
    }
}

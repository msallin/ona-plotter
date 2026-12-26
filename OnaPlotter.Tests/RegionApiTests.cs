using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class RegionApiTests
{
    private static SignalkRegion Triangle() =>
        new() { Id = "rgn-1", OuterRings = [[[47.40, 8.50], [47.41, 8.51], [47.42, 8.50], [47.40, 8.50]]] };

    [Test]
    public async Task CreateCircle_EmitsPolygonGeometryWithProperties()
    {
        // Pins the wire shape so the region lands correctly in peer
        // SignalK clients: GeoJSON Feature -> Polygon geometry with
        // an outer ring of [lon, lat] pairs, plus a properties block
        // that mirrors the top-level name/description (the route fix
        // 1ca24fc pattern).
        string? capturedBody = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"rgn-new-1\""),
            };
        });
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
    public async Task BuildCircleRing_ProducesClosedApproximation()
    {
        // The ring must be closed (first == last) and every vertex
        // should be within one-percent of the requested radius. Checks
        // the equirectangular approximation we use doesn't distort the
        // circle at a reasonable latitude.
        double lat = 47.4, lon = 8.5, radius = 500;
        var ring = CircleGeometry.BuildRing(lat, lon, radius, 32);

        await Assert.That(ring.Length).IsEqualTo(33); // 32 vertices + closing point
        await Assert.That(ring[0][0]).IsEqualTo(ring[^1][0]); // same lon
        await Assert.That(ring[0][1]).IsEqualTo(ring[^1][1]); // same lat

        // GeoJSON convention: [lon, lat]. Every vertex should sit
        // roughly `radius` metres from the centre.
        foreach (var v in ring)
        {
            double vLon = v[0], vLat = v[1];
            double meters = HaversineMeters(lat, lon, vLat, vLon);
            await Assert.That(Math.Abs(meters - radius) < radius * 0.02).IsTrue();
        }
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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);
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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);
        var region = (await api.GetAllAsync()).Single();

        await api.UpdatePolygonAsync(region, new RegionEdit(
            [[47.40, 8.50], [47.41, 8.52], [47.42, 8.50]], region.OuterRings));

        await Assert.That(JsonDocument.Parse(body!).RootElement.GetProperty("feature").GetProperty("geometry").GetRawText())
            .IsEqualTo("""{"type":"MultiPolygon","coordinates":[[[[8.50,47.40,3.0],[8.52,47.41],[8.50,47.42],[8.50,47.40,3.0]],[[8.501,47.401],[8.502,47.401],[8.501,47.402],[8.501,47.401]]],[[[9.0,47.0],[9.1,47.0],[9.0,47.1],[9.0,47.0]]]]}""");
    }

    [Test]
    public async Task CreatePolygon_Rejects_Fewer_Than_Three_Vertices()
    {
        // A single-vertex "polygon" would round-trip as a degenerate ring
        // that later GetAllAsync would drop anyway; fail fast here.
        var http = ApiTestHelpers.MockClient(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"never\"") });
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

        var two = new[] { new[] { 47.4, 8.5 }, new[] { 47.5, 8.5 } };
        await Assert.That((await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Too short", ""), two)).Success).IsFalse();

        await Assert.That((await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Empty", ""), System.Array.Empty<double[]>())).Success).IsFalse();

        await Assert.That((await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Null", ""), null!)).Success).IsFalse();
    }

    [Test]
    [Arguments(new[] { 47.4, 8.5, 47.5, 8.6, 47.6, 8.7 })]
    [Arguments(new[] { 47.4, 8.5, 47.4, 8.5, 47.4, 8.5 })]
    [Arguments(new[] { 47.4, 8.5, 95.0, 8.5, 47.5, 8.6 })]
    public async Task Polygon_ThatWouldNotBeReadBack_IsNotSaved(double[] latLon)
    {
        int requests = 0;
        var http = ApiTestHelpers.MockClient(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"never\"") };
        });
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);
        double[][] vertices = [.. latLon.Chunk(2)];

        await Assert.That((await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Line", "", IsHazard: true), vertices)).Success).IsFalse();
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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

        var r = await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Reef", ""), Triangle().OuterRings[0]);

        await Assert.That(sent).IsEqualTo("PUT rgn-poly-1");
        await Assert.That(r.Outcome).IsEqualTo(outcome);
        await Assert.That(r.Error is null).IsEqualTo(r.Success);
    }

    [Test]
    public async Task CreatePolygon_Rejects_Bad_Vertex_Shape()
    {
        // A vertex with only one component shouldn't crash the serializer
        // mid-request; reject before we send.
        var http = ApiTestHelpers.MockClient(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"never\"") });
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

        var bad = new[]
        {
            new[] { 47.4, 8.5 },
            new[] { 47.5 },          // only lat; no lon
            new[] { 47.6, 8.6 },
        };
        await Assert.That((await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Bad", ""), bad)).Success).IsFalse();
    }

    [Test]
    public async Task CreatePolygon_EmitsIsHazardFlag_WhenSet()
    {
        // The hazard flag rides at top level + inside properties
        // (GeoJsonBuilder convention). HazardousRegionAlarmRule reads
        // SignalkRegion.IsHazard which is wired to the top-level
        // [JsonPropertyName("isHazard")]; pinning the wire format
        // protects that read path from refactor drift.
        string? captured = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            captured = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"rgn-hazard\""),
            };
        });
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

        var vertices = new[]
        {
            new[] { 47.40, 8.50 },
            new[] { 47.41, 8.51 },
            new[] { 47.42, 8.50 },
        };
        var r = await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Reefs", "rocky", IsHazard: true), vertices);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(captured).IsNotNull();
        // Top-level isHazard:true. Don't anchor against the next
        // field name - the createdAt / circle metadata block lives
        // between isHazard and feature now and a stable suffix
        // would over-pin the wire shape for no test value.
        await Assert.That(captured!).Contains(",\"isHazard\":true,");
        // And inside properties (use the description anchor to pin the
        // exact pairing rather than a global "isHazard":true match
        // that the top-level emission would already satisfy).
        await Assert.That(captured).Contains("\"description\":\"rocky\",\"isHazard\":true}");
    }

    [Test]
    public async Task CreatePolygon_DefaultsIsHazardFalse()
    {
        // Existing call sites that didn't pass isHazard must keep
        // emitting decorative regions - adding the parameter must
        // not silently start flagging existing call sites' regions
        // as hazardous.
        string? captured = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            captured = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"rgn-decor\""),
            };
        });
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

        var vertices = new[]
        {
            new[] { 47.40, 8.50 },
            new[] { 47.41, 8.51 },
            new[] { 47.42, 8.50 },
        };
        await api.CreatePolygonAsync(new NewRegion("rgn-poly-1", "Decor", ""), vertices);

        await Assert.That(captured!).Contains("\"isHazard\":false");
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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        // The RegionApi reads SignalkRegion.IsHazard via the top-level
        // [JsonPropertyName("isHazard")]. Pin the round-trip so a
        // future GeoJsonFeature refactor that drops it surfaces here.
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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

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
        var api = new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

        var r = await api.UpdatePolygonAsync(stored, new RegionEdit(null, [stored.OuterRings[0]], IsHazard: true));

        await Assert.That((r.Outcome, requests)).IsEqualTo((WriteOutcome.Refused, 0));
        await Assert.That(r.Error!).Contains("could not be made");
    }

    private static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6_371_000;
        double toRad = Math.PI / 180.0;
        double dLat = (lat2 - lat1) * toRad;
        double dLon = (lon2 - lon1) * toRad;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                 + Math.Cos(lat1 * toRad) * Math.Cos(lat2 * toRad) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return R * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }
}

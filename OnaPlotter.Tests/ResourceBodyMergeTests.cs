using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Tests;

/// <summary>
/// The merge behind every in-place resource edit: the stored resource's
/// JSON is the base, the edit is laid over it, so a PUT (which Signal K
/// applies as a full replacement) keeps every field the edit does not
/// write.
/// </summary>
public class ResourceBodyMergeTests
{
    /// <summary>A waypoint as the REST / WebSocket read produces it.</summary>
    internal static T Read<T>(string json) where T : class, IStoredResource
    {
        using var doc = JsonDocument.Parse(json);
        return ResourceNormalizer.Read(doc.RootElement.Clone(), Info<T>())!;
    }

    private static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)SignalkJsonContext.Default.GetTypeInfo(typeof(T))!;

    // The edit as an anonymous object, nulls included, for brevity.
    private static JsonObject Merge<T>(T stored, object edit) where T : IStoredResource =>
        ResourceBodyMerge.Merge(stored, (JsonObject)JsonSerializer.SerializeToNode(edit, JsonSerializerOptions.Web)!, Info<T>());

    [Test]
    public async Task FieldsTheEditDoesNotWrite_AreKept()
    {
        var stored = Read<SignalkWaypoint>("""
            { "name": "A", "type": "PoI",
              "feature": { "type": "Feature", "id": "f1",
                "geometry": { "type": "Point", "coordinates": [8.5, 47.4] },
                "properties": { "skIcon": "anchor", "description": "old" } } }
            """);

        var merged = Merge(stored, new { name = "B", feature = new { properties = new { description = "new" } } });

        await Assert.That(merged["name"]!.GetValue<string>()).IsEqualTo("B");
        await Assert.That(merged["type"]!.GetValue<string>()).IsEqualTo("PoI");
        await Assert.That(merged["feature"]!["id"]!.GetValue<string>()).IsEqualTo("f1");
        await Assert.That(merged["feature"]!["type"]!.GetValue<string>()).IsEqualTo("Feature");
        await Assert.That(merged["feature"]!["properties"]!["skIcon"]!.GetValue<string>()).IsEqualTo("anchor");
        await Assert.That(merged["feature"]!["properties"]!["description"]!.GetValue<string>()).IsEqualTo("new");
    }

    // No request could carry it.
    [Test]
    public async Task AFieldWhoseNameIsNoText_IsLeftOut()
    {
        var stored = Read<SignalkWaypoint>("""{ "name": "A", "x": { "a\ud800": 1 } }""");

        var merged = Merge(stored, new { });

        await Assert.That(merged.ToJsonString()).IsEqualTo("""{"name":"A","x":{}}""");
    }

    [Test]
    public async Task StoredValues_GoBackVerbatim()
    {
        // A timestamp OnaPlotter cannot parse, a key in another case the
        // edit does not write, a number format: none of it is OnaPlotter's
        // to rewrite.
        var stored = Read<SignalkWaypoint>("""
            { "name": "A", "createdAt": 1735732800000, "Type": "PoI", "depth": 6.50,
              "feature": { "type": "Feature", "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } } }
            """);

        var merged = Merge(stored, new { name = "B" });

        await Assert.That(merged["createdAt"]!.ToJsonString()).IsEqualTo("1735732800000");
        await Assert.That(merged["Type"]!.GetValue<string>()).IsEqualTo("PoI");
        await Assert.That(merged["depth"]!.ToJsonString()).IsEqualTo("6.50");
    }

    [Test]
    public async Task AFieldInAnotherCase_IsTheFieldTheEditWrites()
    {
        // The models read case-insensitively: a stored "Feature" is the
        // waypoint's feature. The edit merges into it under the spec
        // spelling, keeping its geometry, and never writes the field twice.
        var stored = Read<SignalkWaypoint>("""
            { "Name": "A", "Feature": { "type": "Feature", "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } } }
            """);
        await Assert.That(stored.Feature?.Geometry).IsNotNull();

        var merged = Merge(stored, new { name = "B", feature = new { properties = new { name = "B" } } });

        await Assert.That(merged.Select(p => p.Key).ToArray()).IsEquivalentTo(new[] { "name", "feature" });
        await Assert.That(merged["name"]!.GetValue<string>()).IsEqualTo("B");
        await Assert.That(merged["feature"]!["geometry"]!["coordinates"]!.ToJsonString()).IsEqualTo("[8.5,47.4]");
        await Assert.That(merged["feature"]!["properties"]!["name"]!.GetValue<string>()).IsEqualTo("B");
    }

    [Test]
    public async Task NullOrAbsentInTheEdit_KeepsTheStoredValue()
    {
        var stored = Read<SignalkWaypoint>("""{ "name": "A", "createdAt": "2025-01-01T12:00:00Z", "feature": { "type": "Feature" } }""");

        var merged = Merge(stored, new { name = "B", createdAt = (string?)null });

        await Assert.That(merged["createdAt"]!.GetValue<string>()).IsEqualTo("2025-01-01T12:00:00Z");
    }

    [Test]
    public async Task Geometry_IsReplacedWhole()
    {
        // A bbox (or any other key) of the old shape must not ride along
        // with new coordinates.
        var stored = Read<SignalkWaypoint>("""
            { "feature": { "type": "Feature",
              "geometry": { "type": "Point", "coordinates": [8.5, 47.4], "bbox": [8, 47, 9, 48] } } }
            """);

        var merged = Merge(stored, new { feature = new { geometry = new { type = "Point", coordinates = new[] { 9.0, 48.0 } } } });

        var geometry = merged["feature"]!["geometry"]!.AsObject();
        await Assert.That(geometry.ContainsKey("bbox")).IsFalse();
        await Assert.That(geometry["coordinates"]![0]!.GetValue<double>()).IsEqualTo(9.0);
    }

    [Test]
    public async Task NewGeometry_DropsTheFeatureBbox_TextEditKeepsIt()
    {
        const string Json = """
            { "feature": { "type": "Feature", "bbox": [8, 47, 9, 48],
              "geometry": { "type": "LineString", "coordinates": [[8, 47], [9, 48]] } } }
            """;

        var reshaped = Merge(Read<SignalkRoute>(Json),
            new { feature = new { geometry = new { type = "LineString", coordinates = new[] { new[] { 8.0, 47.0 }, new[] { 10.0, 49.0 } } } } });
        var renamed = Merge(Read<SignalkRoute>(Json), new { name = "R", feature = new { properties = new { name = "R" } } });

        await Assert.That(reshaped["feature"]!.AsObject().ContainsKey("bbox")).IsFalse();
        await Assert.That(renamed["feature"]!["bbox"]!.ToJsonString()).IsEqualTo("[8,47,9,48]");
    }

    [Test]
    public async Task OnlyTheEnvelope_IsMergedKeyByKey()
    {
        // A note's own top-level properties bag is a value like any other:
        // written whole when an edit writes it. Same for an object nested
        // deeper than feature.properties.
        var stored = Read<SignalkNote>("""
            { "title": "T", "properties": { "a": 1, "b": 2 }, "position": { "latitude": 1, "longitude": 2 } }
            """);

        var merged = Merge(stored, new { properties = new { a = 3 } });

        await Assert.That(merged["properties"]!.ToJsonString()).IsEqualTo("""{"a":3}""");
    }

    [Test]
    public async Task ServerStampedFields_AreNotWrittenBack()
    {
        // resources-fs adds its file mtime and its plugin id to every read.
        var stored = Read<SignalkWaypoint>("""
            { "name": "A", "timestamp": "2025-06-02T10:00:00.000Z", "$source": "resources-provider",
              "feature": { "type": "Feature" } }
            """);

        var merged = Merge(stored, new { name = "B" });

        await Assert.That(merged.ContainsKey("timestamp")).IsFalse();
        await Assert.That(merged.ContainsKey("$source")).IsFalse();
    }

    [Test]
    public async Task WithoutStoredJson_TheTypedViewIsTheBase()
    {
        // A pin the app built itself: its typed fields are all there is.
        // Projections (Id, the lifted Latitude / Description) are views,
        // not wire fields.
        var built = new SignalkWaypoint
        {
            Id = "wp1", Latitude = 47.4, Description = "x", Name = "MOB",
            CreatedAt = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc),
        };

        var merged = Merge(built, new { name = "MOB 1" });

        await Assert.That(merged.ToJsonString()).IsEqualTo("""{"name":"MOB 1","createdAt":"2025-01-01T12:00:00.0000000Z"}""");
    }

    [Test]
    public async Task StoredGeometryWithoutCoordinates_DoesNotFailTheEdit()
    {
        // A peer's half-written geometry in a model the app holds without
        // stored JSON: the typed view must still serialise.
        var built = new SignalkWaypoint { Feature = new GeoJsonFeature { Type = "Feature", Geometry = new GeoJsonGeometry { Type = "Point" } } };

        var merged = Merge(built, new { feature = new { geometry = new { type = "Point", coordinates = new[] { 9.0, 48.0 } } } });

        await Assert.That(merged["feature"]!["geometry"]!["coordinates"]!.AsArray().Count).IsEqualTo(2);
    }

    // The edit's envelope is laid over what is stored there; its nulls must not
    // get onto the wire where nothing is stored to take their place.
    [Test]
    [Arguments("""{"name":"A"}""")]
    [Arguments("""{"name":"A","feature":null}""")]
    [Arguments("""{"name":"A","feature":7}""")]
    [Arguments("""{"name":"A","feature":{"type":"Feature","properties":null}}""")]
    public async Task WithoutAStoredEnvelope_NoNullIsWritten(string stored)
    {
        var waypoint = new SignalkWaypoint
        {
            Id = "w1", Latitude = 47.4, Longitude = 8.5, Stored = JsonElement.Parse(stored),
        };

        var body = await PutBody(http => new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(),
            NullLogger<WaypointApi>.Instance).UpdateAsync(waypoint, "B", null));

        await Assert.That(body).DoesNotContain("null");
        await Assert.That(JsonElement.Parse(body).GetProperty("feature").GetProperty("properties").GetRawText())
            .IsEqualTo("""{"name":"B"}""");
    }

    // A model the app built itself has no stored JSON: its typed view is
    // written, without a null at any depth.
    [Test]
    public async Task ARouteWithoutStoredJson_IsWrittenFromItsTypedView()
    {
        var route = new SignalkRoute
        {
            Id = "r1", Name = "A",
            Feature = new() { Type = "Feature", Geometry = new() { Type = "LineString" } },
        };

        var body = await PutBody(http => new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance)
            .UpdateAsync(route, new RouteChanges(null, null, [], "B")));

        await Assert.That(body).IsEqualTo(
            """{"name":"B","feature":{"type":"Feature","geometry":{"type":"LineString"},"properties":{"name":"B"}}}""");
    }

    [Test]
    public async Task AWaypointWithoutStoredJson_IsWrittenFromItsTypedView()
    {
        var waypoint = new SignalkWaypoint
        {
            Id = "w1", Name = "A", Latitude = 47.4, Longitude = 8.5,
            Feature = new() { Type = "Feature", Properties = new() },
        };

        var body = await PutBody(http => new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(),
            NullLogger<WaypointApi>.Instance).UpdateAsync(waypoint, "B", null));

        await Assert.That(body).IsEqualTo(
            """{"name":"B","feature":{"type":"Feature","properties":{"name":"B"},"geometry":{"type":"Point","coordinates":[8.5,47.4]}}}""");
    }

    [Test]
    public async Task ANoteWithoutStoredJson_IsWrittenFromItsTypedView()
    {
        var note = new SignalkNote { Id = "n1", Title = "A", Position = new() { Latitude = 47.4, Longitude = 8.5 } };

        var body = await PutBody(http => new NoteApi(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(),
            NullLogger<NoteApi>.Instance).UpdateAsync(note, "B", null));

        await Assert.That(body).IsEqualTo(
            """{"title":"B","position":{"latitude":47.4,"longitude":8.5}}""");
    }

    [Test]
    public async Task ARegionWithoutStoredJson_IsWrittenFromItsTypedView()
    {
        var region = new SignalkRegion
        {
            Id = "g1", Name = "A", OuterRings = [[[47.40, 8.50], [47.41, 8.51], [47.42, 8.50], [47.40, 8.50]]],
            Feature = new() { Type = "Feature" },
        };

        var body = await PutBody(http => new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(),
            NullLogger<RegionApi>.Instance).UpdatePolygonAsync(region, new RegionEdit(null, [], "B")));

        await Assert.That(body).IsEqualTo(
            """{"name":"B","isHazard":false,"feature":{"type":"Feature","properties":{"name":"B"}}}""");
    }

    private static async Task<string> PutBody(Func<HttpClient, Task> write)
    {
        string body = "";
        await write(ApiTestHelpers.MockClient(req =>
        {
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }));
        return body;
    }

    [Test]
    public async Task IsServerStamp()
    {
        await Assert.That(ResourceBodyMerge.IsServerStamp("timestamp")).IsTrue();
        await Assert.That(ResourceBodyMerge.IsServerStamp("$source")).IsTrue();
        await Assert.That(ResourceBodyMerge.IsServerStamp("name")).IsFalse();
        await Assert.That(ResourceBodyMerge.IsServerStamp("Timestamp")).IsFalse();
    }

    // How a delta takes a single field away.
    [Test]
    [Arguments("feature.properties.a", """{"name":"A","feature":{"type":"F","properties":{"b":2}}}""")]
    [Arguments("name", """{"feature":{"type":"F","properties":{"a":1,"b":2}}}""")]
    public async Task AFieldSetToNull_IsTakenOut_AndItsNeighboursStay(string path, string left)
    {
        var stored = JsonElement.Parse("""{"name":"A","feature":{"type":"F","properties":{"a":1,"b":2}}}""");

        var changed = ResourceBodyMerge.WithField(stored, path, JsonElement.Parse("null"));

        await Assert.That(changed.GetRawText()).IsEqualTo(left);
    }
}

using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Wire-shape pinning for GeoJsonBuilder. Output lands in HTTP
/// request bodies that Signal K servers + peer SignalK clients parse
/// directly, so a shape change - a missing "properties" block, a
/// flipped coord order - silently breaks resource creation. Round-
/// tripping each builder through JsonSerializer lets us assert the
/// exact wire JSON without hand-rolling it.
/// </summary>
public class GeoJsonBuilderTests
{
    private static string Serialize(object body) =>
        JsonSerializer.Serialize(body,
            new JsonSerializerOptions { WriteIndented = false });

    [Test]
    public async Task FeatureBody_EmitsFullFeatureEnvelope_WithEmptyDescriptionByDefault()
    {
        var body = GeoJsonBuilder.FeatureBody(
            "WPT A",
            GeoJsonBuilder.Point(47.4, 8.5));
        var json = Serialize(body);

        // Top-level name + feature envelope.
        await Assert.That(json).Contains("\"name\":\"WPT A\"");
        await Assert.That(json).Contains("\"type\":\"Feature\"");
        // Point geometry, coords in GeoJSON [lon, lat] order.
        await Assert.That(json).Contains("\"type\":\"Point\"");
        await Assert.That(json).Contains("\"coordinates\":[8.5,47.4]");
        // Properties block is required for SignalK resource interop;
        // empty string description (not a missing key) is the spec-
        // friendly default.
        await Assert.That(json).Contains("\"properties\":");
        await Assert.That(json).Contains("\"description\":\"\"");
    }

    [Test]
    public async Task FeatureBody_EmitsDescriptionWhenProvided()
    {
        var body = GeoJsonBuilder.FeatureBody(
            "WPT B", GeoJsonBuilder.Point(0, 0), "waypoint next to anchor");
        var json = Serialize(body);
        await Assert.That(json).Contains("\"description\":\"waypoint next to anchor\"");
    }

    [Test]
    public async Task LineString_FlipsLeafletPairsToGeoJsonOrder()
    {
        // Leaflet hands us [[lat, lon], ...]; GeoJSON wants [[lon, lat], ...].
        var leaflet = new[]
        {
            new[] { 47.4, 8.5 },
            new[] { 47.5, 8.6 },
            new[] { 47.6, 8.7 },
        };
        var geom = GeoJsonBuilder.LineString(leaflet);
        var json = Serialize(geom);

        await Assert.That(json).Contains("\"type\":\"LineString\"");
        // Each pair inverted.
        await Assert.That(json).Contains("[8.5,47.4]");
        await Assert.That(json).Contains("[8.6,47.5]");
        await Assert.That(json).Contains("[8.7,47.6]");
    }

    [Test]
    public async Task RouteFeatureBody_EmitsCoordinatesMeta_OneEntryPerWaypoint()
    {
        var body = GeoJsonBuilder.RouteFeatureBody(
            "My Passage",
            GeoJsonBuilder.LineString(new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 }, new[] { 2.0, 2.0 } }),
            waypointCount: 3,
            distanceMeters: null);
        var json = Serialize(body);

        await Assert.That(json).Contains("\"coordinatesMeta\":");
        // Exactly one slot per waypoint, in order: chartplotters and the
        // server's Course API index into this by waypoint index.
        await Assert.That(json).Contains("[{\"name\":\"WP1\"},{\"name\":\"WP2\"},{\"name\":\"WP3\"}]");
    }

    [Test]
    public async Task RouteFeatureBody_NoWaypoints_EmitsEmptyCoordinatesMeta()
    {
        var body = GeoJsonBuilder.RouteFeatureBody(
            "Empty",
            GeoJsonBuilder.LineString(Array.Empty<double[]>()),
            waypointCount: 0,
            distanceMeters: null);

        await Assert.That(Serialize(body)).Contains("\"coordinatesMeta\":[]");
    }

    [Test]
    public async Task RouteFeatureBody_SingleWaypoint_IsNamedWp1()
    {
        var body = GeoJsonBuilder.RouteFeatureBody(
            "One",
            GeoJsonBuilder.LineString(new[] { new[] { 47.0, 8.0 } }),
            waypointCount: 1,
            distanceMeters: null);

        await Assert.That(Serialize(body)).Contains("\"coordinatesMeta\":[{\"name\":\"WP1\"}]");
    }

    [Test]
    public async Task RouteFeatureBody_EveryWaypointNameIsNonEmptyAndUnique()
    {
        // Use case: an NMEA 0183 autopilot following a route through
        // signalk-to-nmea0183. The server forwards these names as the
        // RMB / APB / BWC waypoint IDs; an empty or repeated ID hides the
        // leg change, so the autopilot keeps steering to the first point.
        const int count = 12;
        var coords = Enumerable.Range(0, count).Select(i => new[] { 47.0 + i * 0.01, 8.0 }).ToArray();
        var body = GeoJsonBuilder.RouteFeatureBody("Passage", GeoJsonBuilder.LineString(coords), count, null);

        using var doc = System.Text.Json.JsonDocument.Parse(Serialize(body));
        var names = doc.RootElement.GetProperty("feature").GetProperty("properties")
            .GetProperty("coordinatesMeta").EnumerateArray()
            .Select(m => m.GetProperty("name").GetString())
            .ToArray();

        await Assert.That(names.Length).IsEqualTo(count);
        await Assert.That(names.All(n => !string.IsNullOrEmpty(n))).IsTrue();
        await Assert.That(names.Distinct().Count()).IsEqualTo(count);
        await Assert.That(names[^1]).IsEqualTo("WP12");
    }

    [Test]
    public async Task RouteFeatureBody_NoMetaNoDescription_ExactBody()
    {
        // Routes without per-point text or a description keep the exact
        // body peer clients have always received.
        var body = GeoJsonBuilder.RouteFeatureBody(
            "R", GeoJsonBuilder.LineString(new[] { new[] { 47.0, 8.0 }, new[] { 48.0, 9.0 } }), 2, 100.0);

        await Assert.That(Serialize(body)).IsEqualTo(
            "{\"name\":\"R\",\"distance\":100,\"feature\":{\"type\":\"Feature\","
            + "\"geometry\":{\"type\":\"LineString\",\"coordinates\":[[8,47],[9,48]]},"
            + "\"properties\":{\"name\":\"R\",\"description\":\"\",\"coordinatesMeta\":[{\"name\":\"WP1\"},{\"name\":\"WP2\"}]}}}");
    }

    [Test]
    public async Task RouteFeatureBody_PointDescriptions_RideWithGenericNames()
    {
        RoutePointMeta?[] meta = [new(null, "16:00 TWS 13.9"), null, new(null, "  ")];
        var body = GeoJsonBuilder.RouteFeatureBody(
            "R", GeoJsonBuilder.LineString(new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 }, new[] { 2.0, 2.0 } }),
            3, null, pointMeta: meta);

        await Assert.That(Serialize(body)).Contains(
            "\"coordinatesMeta\":[{\"name\":\"WP1\",\"description\":\"16:00 TWS 13.9\"},{\"name\":\"WP2\"},{\"name\":\"WP3\"}]");
    }

    [Test]
    public async Task RouteFeatureBody_CustomNames_ResolvedThroughRoutePointNames()
    {
        RoutePointMeta?[] meta = [new("WP7", null), new("Buoy, A", "red"), new("Buoy A", null)];
        var body = GeoJsonBuilder.RouteFeatureBody(
            "R", GeoJsonBuilder.LineString(new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 }, new[] { 2.0, 2.0 } }),
            3, null, pointMeta: meta);

        await Assert.That(Serialize(body)).Contains(
            "\"coordinatesMeta\":[{\"name\":\"WP1\"},{\"name\":\"Buoy A\",\"description\":\"red\"},{\"name\":\"WP3\"}]");
    }

    [Test]
    public async Task RouteFeatureBody_MetaShorterThanCount_PadsWithGeneric()
    {
        RoutePointMeta?[] meta = [new(null, "first")];
        var body = GeoJsonBuilder.RouteFeatureBody(
            "R", GeoJsonBuilder.LineString(new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 } }), 2, null, pointMeta: meta);

        await Assert.That(Serialize(body)).Contains(
            "\"coordinatesMeta\":[{\"name\":\"WP1\",\"description\":\"first\"},{\"name\":\"WP2\"}]");
    }

    [Test]
    public async Task RouteFeatureBody_Description_AtTopLevelAndInProperties()
    {
        var body = GeoJsonBuilder.RouteFeatureBody(
            "R", GeoJsonBuilder.LineString(new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 } }), 2, 5.0,
            description: "ECMWF, 15 Dec");
        var json = Serialize(body);

        await Assert.That(json).StartsWith("{\"name\":\"R\",\"description\":\"ECMWF, 15 Dec\",\"distance\":5,");
        await Assert.That(json).Contains("\"properties\":{\"name\":\"R\",\"description\":\"ECMWF, 15 Dec\",");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    public async Task RouteFeatureBody_BlankDescription_NoTopLevelKey(string? description)
    {
        var body = GeoJsonBuilder.RouteFeatureBody(
            "R", GeoJsonBuilder.LineString(new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 } }), 2, null,
            description: description);

        await Assert.That(Serialize(body)).StartsWith("{\"name\":\"R\",\"distance\":null,\"feature\":");
    }

    [Test]
    public async Task RouteFeatureBody_EmitsTopLevelDistance_WhenSupplied()
    {
        // Without the top-level distance field, SignalkRoute.Distance
        // round-trips as null and the Layers panel + Resources page
        // render "-" for any OnaPlotter-saved route. Other SignalK
        // clients always send distance; this test pins the parity.
        var body = GeoJsonBuilder.RouteFeatureBody(
            "With distance",
            GeoJsonBuilder.LineString(new[] { new[] { 0.0, 0.0 }, new[] { 0.5, 0.5 } }),
            waypointCount: 2,
            distanceMeters: 12345.6);
        var json = Serialize(body);

        await Assert.That(json).Contains("\"distance\":12345.6");
    }

    [Test]
    public async Task RegionFeatureBody_CarriesDescriptionAtBothLevels()
    {
        // Regions are the odd one out - description at top level AND
        // in properties because different SignalK clients read
        // different copies. The isHazard flag rides along the same
        // way (top + nested) for the same compatibility reason.
        var ring = new[]
        {
            new[] { 8.5, 47.4 },
            new[] { 8.6, 47.4 },
            new[] { 8.6, 47.5 },
            new[] { 8.5, 47.5 },
            new[] { 8.5, 47.4 },
        };
        var body = GeoJsonBuilder.RegionFeatureBody(
            "Harbour", GeoJsonBuilder.Polygon(ring), "no anchor zone");
        var json = Serialize(body);

        // Top-level description + isHazard (defaults to false).
        await Assert.That(json).StartsWith("{\"name\":\"Harbour\",\"description\":\"no anchor zone\",\"isHazard\":false");
        // And inside properties.
        await Assert.That(json).Contains("\"properties\":{\"name\":\"Harbour\",\"description\":\"no anchor zone\",\"isHazard\":false}");
        // Polygon coords nested one level deeper than LineString
        // (array-of-rings); ring already in GeoJSON order so no flip.
        await Assert.That(json).Contains("\"type\":\"Polygon\"");
        await Assert.That(json).Contains("[[8.5,47.4],[8.6,47.4]");
    }

    [Test]
    public async Task RegionFeatureBody_EmitsIsHazardAtBothLevels()
    {
        // Pin the wire shape for the isHazard flag: top-level (where
        // SignalkRegion.IsHazard reads it back via the [JsonPropertyName]
        // mapping) AND inside properties (so a non-OnaPlotter consumer
        // walking GeoJSON-only sees it). A refactor that drops either
        // copy fails this test instead of silently desyncing one side.
        var ring = new[]
        {
            new[] { 0.0, 0.0 },
            new[] { 0.0, 1.0 },
            new[] { 1.0, 1.0 },
            new[] { 1.0, 0.0 },
            new[] { 0.0, 0.0 },
        };
        var body = GeoJsonBuilder.RegionFeatureBody(
            "Reefs", GeoJsonBuilder.Polygon(ring), description: "rocky", isHazard: true);
        var json = Serialize(body);

        await Assert.That(json).Contains("\"isHazard\":true");
        // Both levels carry it; assert each occurrence is paired with
        // the right scope rather than just counting "true" globally.
        // Top-level isHazard sits before the createdAt / centre /
        // radius optional metadata block.
        await Assert.That(json).Contains(",\"isHazard\":true,\"createdAt\":");
        await Assert.That(json).Contains("\"description\":\"rocky\",\"isHazard\":true}");
    }

    [Test]
    public async Task RegionFeatureBody_CircleMetadata_RoundTripsThroughTopLevel()
    {
        // Circle-created regions stamp the centre + radius + createdAt
        // at the top level so the resources-fs full-replacement PUT
        // preserves the hint and the popup can render "centre + radius"
        // instead of a 32-vertex polygon dump. Pin the wire shape so a
        // future refactor that drops one of the four fields breaks
        // here.
        var ring = new[]
        {
            new[] { 0.0, 0.0 },
            new[] { 0.0, 1.0 },
            new[] { 1.0, 1.0 },
            new[] { 1.0, 0.0 },
            new[] { 0.0, 0.0 },
        };
        var created = new DateTime(2026, 5, 7, 12, 30, 0, DateTimeKind.Utc);
        var body = GeoJsonBuilder.RegionFeatureBody(
            "Bay", GeoJsonBuilder.Polygon(ring),
            description: "favourite anchorage",
            isHazard: false,
            createdAt: created,
            centerLat: 47.4, centerLon: 8.55, radiusMeters: 250);
        var json = Serialize(body);

        // All four fields ride at the TOP level; the inner GeoJSON
        // properties block stays the minimum compatible shape so a
        // peer SignalK client sees the standard region structure
        // even when our extras are unknown.
        await Assert.That(json).Contains("\"createdAt\":\"2026-05-07T12:30:00Z\"");
        await Assert.That(json).Contains("\"centerLat\":47.4");
        await Assert.That(json).Contains("\"centerLon\":8.55");
        await Assert.That(json).Contains("\"radiusMeters\":250");
        // Inner properties stays clean - name + description + isHazard,
        // no extras.
        await Assert.That(json).Contains("\"properties\":{\"name\":\"Bay\",\"description\":\"favourite anchorage\",\"isHazard\":false}");
    }

    [Test]
    public async Task RegionFeatureBody_NullExtras_EmitNullsAtTopLevel()
    {
        // Default (polygon, not circle, no createdAt): extras emit as
        // null at the top level. The DTO's nullable types parse null
        // back to .NET null, so a round-trip through the SK server
        // and a re-fetch yields the same shape.
        var ring = new[]
        {
            new[] { 0.0, 0.0 },
            new[] { 0.0, 1.0 },
            new[] { 1.0, 0.0 },
            new[] { 0.0, 0.0 },
        };
        var body = GeoJsonBuilder.RegionFeatureBody(
            "Anchorage", GeoJsonBuilder.Polygon(ring));
        var json = Serialize(body);

        await Assert.That(json).Contains("\"createdAt\":null");
        await Assert.That(json).Contains("\"centerLat\":null");
        await Assert.That(json).Contains("\"centerLon\":null");
        await Assert.That(json).Contains("\"radiusMeters\":null");
    }

    [Test]
    public async Task RegionFeatureBody_DefaultIsHazardFalse()
    {
        var ring = new[]
        {
            new[] { 0.0, 0.0 },
            new[] { 0.0, 1.0 },
            new[] { 1.0, 0.0 },
            new[] { 0.0, 0.0 },
        };
        var body = GeoJsonBuilder.RegionFeatureBody(
            "Anchorage", GeoJsonBuilder.Polygon(ring));
        var json = Serialize(body);
        await Assert.That(json).Contains("\"isHazard\":false");
    }

    [Test]
    public async Task Point_NullDescriptionRendersAsEmptyString()
    {
        // A missing-key description silently breaks some peer
        // clients' waypoint rendering; pin that null -> "" instead.
        var body = GeoJsonBuilder.FeatureBody(
            "WPT", GeoJsonBuilder.Point(0, 0), description: null);
        var json = Serialize(body);
        await Assert.That(json).Contains("\"description\":\"\"");
    }

    [Test]
    public async Task FeatureBody_WithMobMetadata_EmitsKeysInsideProperties()
    {
        // MOB-as-waypoint composition: isMob/isActive/mobAlarmId must
        // ride INSIDE feature.properties so the post-deserialise lift
        // in WaypointApi.GetAllAsync + ResourceStore.HandleWaypointDelta
        // (both read from feature.properties) round-trips.
        var body = GeoJsonBuilder.FeatureBody(
            "MOB: 14:32:07",
            GeoJsonBuilder.Point(47.5, 8.5),
            description: null,
            isMob: true, isActive: true, mobAlarmId: "alarm-id-abc");
        var json = Serialize(body);

        // Keys land inside the properties block, NOT at the top-level
        // (nothing reads a top-level copy).
        await Assert.That(json).Contains("\"properties\":");
        await Assert.That(json).Contains("\"isMob\":true");
        await Assert.That(json).Contains("\"isActive\":true");
        await Assert.That(json).Contains("\"mobAlarmId\":\"alarm-id-abc\"");
    }

    [Test]
    public async Task FeatureBody_WithoutMobMetadata_OmitsAllMobKeys()
    {
        // Non-MOB waypoint must NOT carry empty/null MOB keys -
        // every regular waypoint POST would otherwise inflate with
        // four extra fields, and feature.properties would render the
        // MOB icon if a future deserialiser interpreted "isMob":null
        // truthily.
        var body = GeoJsonBuilder.FeatureBody(
            "Regular WP",
            GeoJsonBuilder.Point(47.5, 8.5),
            description: "harbour buoy");
        var json = Serialize(body);

        await Assert.That(json).DoesNotContain("isMob");
        await Assert.That(json).DoesNotContain("isActive");
        await Assert.That(json).DoesNotContain("mobAlarmId");
    }

    [Test]
    public async Task FeatureBody_WithMobMetadata_DoesNotEmitMobKeysAtTopLevel()
    {
        // Nothing reads a top-level isMob/isActive/mobAlarmId copy.
        // Emitting one would inflate every MOB waypoint's wire payload.
        var body = GeoJsonBuilder.FeatureBody(
            "MOB: 14:32:07",
            GeoJsonBuilder.Point(47.5, 8.5),
            description: null,
            isMob: true, isActive: false, mobAlarmId: "alarm-id-xyz");
        var json = Serialize(body);

        // Find the substring START of feature.properties; everything
        // before it is "top-level". A naive Contains check catches
        // the "key appears anywhere" case but we want "key appears
        // ONLY inside feature.properties" - count the occurrences.
        int isMobOccurrences = CountOccurrences(json, "\"isMob\":");
        int isActiveOccurrences = CountOccurrences(json, "\"isActive\":");
        int alarmIdOccurrences = CountOccurrences(json, "\"mobAlarmId\":");

        await Assert.That(isMobOccurrences).IsEqualTo(1);
        await Assert.That(isActiveOccurrences).IsEqualTo(1);
        await Assert.That(alarmIdOccurrences).IsEqualTo(1);
    }

    [Test]
    public async Task FeatureBody_WithMobMetadata_AndCreatedAt_EmitsBothBlocks()
    {
        // Combo case: a MOB raise carries a createdAt at the top-
        // level (resources-fs round-trips arbitrary fields) AND the
        // MOB triple inside properties.
        var when = new DateTime(2026, 5, 9, 14, 32, 7, DateTimeKind.Utc);
        var body = GeoJsonBuilder.FeatureBody(
            "MOB: 14:32:07",
            GeoJsonBuilder.Point(47.5, 8.5),
            description: null,
            createdAt: when,
            isMob: true, isActive: true, mobAlarmId: "alarm-combo");
        var json = Serialize(body);

        await Assert.That(json).Contains("\"createdAt\":\"2026-05-09T14:32:07");
        await Assert.That(json).Contains("\"isMob\":true");
        await Assert.That(json).Contains("\"mobAlarmId\":\"alarm-combo\"");
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
}

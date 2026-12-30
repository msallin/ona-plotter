using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins how a resource's <c>createdAt</c> is read off the wire: a MOB
/// waypoint's raise time is what the chart's elapsed counter runs from.
/// It lives at the resource's top level (OnaPlotter's writes) or in the
/// Signal K schema's free-form <c>feature.properties</c> (other clients),
/// and a missing or malformed value must neither invent a time nor fail
/// the document, the waypoint list or the MOB recovery list around it.
/// </summary>
public class ResourceCreatedAtParsingTests
{
    private static readonly DateTime RaisedUtc = new(2026, 12, 21, 3, 8, 15, 782, DateTimeKind.Utc);

    private static async Task<List<SignalkWaypoint>> GetAllAsync(string body)
    {
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new WaypointApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System,
            NullLogger<WaypointApi>.Instance);
        return await api.GetAllAsync();
    }

    private static string MobWaypoint(string topLevel, string properties) => $$"""
        {
          "name": "MOB: 03:08:15",
          "feature": {
            "type": "Feature",
            "geometry": { "type": "Point", "coordinates": [-7.607, 43.207] },
            "properties": { "name": "MOB: 03:08:15", "description": "", "isMob": true,
                            "isActive": true, "mobAlarmId": "bf3363fe" {{properties}} }
          }
          {{topLevel}},
          "timestamp": "2026-12-21T03:40:00.000Z",
          "$source": "resources-provider"
        }
        """;

    [Test]
    public async Task GetAll_TopLevelCreatedAt_WithOffset_IsTheUtcInstant()
    {
        // Real use case: an OnaPlotter MOB pin as signalk-server's
        // resources-provider returns it, written by a plotter whose clock
        // sends an offset. The server's "timestamp" is the file's last
        // modification, not the raise, and must not be read as one.
        var list = await GetAllAsync($$"""
            { "wp1": {{MobWaypoint(", \"createdAt\": \"2026-12-21T04:08:15.782+01:00\"", "")}} }
            """);

        var created = list.Single().CreatedAt;
        await Assert.That(created).IsEqualTo(RaisedUtc);
        await Assert.That(created!.Value.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task GetAll_PropertiesCreatedAt_IsRead_TopLevelWins()
    {
        // Another client's MOB pin keeps createdAt in feature.properties,
        // the schema's extension bag. When both are present the top level
        // (OnaPlotter's own, kept by an edit) wins.
        var list = await GetAllAsync($$"""
            {
              "other": {{MobWaypoint("", ", \"createdAt\": \"2026-12-21T03:08:15.782Z\"")}},
              "both": {{MobWaypoint(", \"createdAt\": \"2026-12-21T03:00:00Z\"",
                                    ", \"createdAt\": \"2026-12-21T03:08:15.782Z\"")}}
            }
            """);

        await Assert.That(list.Single(w => w.Id == "other").CreatedAt).IsEqualTo(RaisedUtc);
        await Assert.That(list.Single(w => w.Id == "both").CreatedAt)
            .IsEqualTo(new DateTime(2026, 12, 21, 3, 0, 0, DateTimeKind.Utc));
    }

    [Test]
    public async Task GetAll_MissingOrMalformedCreatedAt_IsNull_AndKeepsEveryWaypoint()
    {
        // One bad value from one client must not empty the chart: every
        // waypoint is still listed, the bad ones without a time.
        var list = await GetAllAsync($$"""
            {
              "missing":   {{MobWaypoint("", "")}},
              "null":      {{MobWaypoint(", \"createdAt\": null", ", \"createdAt\": null")}},
              "text":      {{MobWaypoint(", \"createdAt\": \"yesterday\"", "")}},
              "nonIso":    {{MobWaypoint(", \"createdAt\": \"12/21/2026 03:08\"", "")}},
              "epochMs":   {{MobWaypoint("", ", \"createdAt\": 1797822495782")}},
              "object":    {{MobWaypoint(", \"createdAt\": { \"value\": \"2026-12-21T03:08:15Z\" }", "")}},
              "array":     {{MobWaypoint("", ", \"createdAt\": [\"2026-12-21T03:08:15Z\"]")}},
              "brokenText": {{MobWaypoint(", \"createdAt\": \"\\ud800\"", "")}},
              "valid":     {{MobWaypoint(", \"createdAt\": \"2026-12-21T03:08:15.782Z\"", "")}}
            }
            """);

        await Assert.That(list.Count).IsEqualTo(9);
        foreach (var wp in list.Where(w => w.Id != "valid"))
            await Assert.That(wp.CreatedAt).IsNull();
        // The fields after a skipped object / array still read.
        foreach (var wp in list)
        {
            await Assert.That(wp.IsMob).IsTrue();
            await Assert.That(wp.MobAlarmId).IsEqualTo("bf3363fe");
        }
        await Assert.That(list.Single(w => w.Id == "valid").CreatedAt).IsEqualTo(RaisedUtc);
    }

    [Test]
    public async Task Delta_MalformedTopLevel_FallsBackToProperties()
    {
        // The WebSocket resource delta deserialises with default options
        // (ResourceSet.ApplyDelta); a malformed top-level value reads as
        // missing, so the properties value is used rather than the
        // waypoint being dropped.
        var wp = JsonSerializer.Deserialize<SignalkWaypoint>(
            MobWaypoint(", \"createdAt\": 42", ", \"createdAt\": \"2026-12-21T03:08:15.782Z\""))!;
        var normalized = ResourceNormalizer.Waypoint("wp1", wp);

        await Assert.That(normalized.CreatedAt).IsEqualTo(RaisedUtc);
    }

    [Test]
    public async Task NoteAndRegion_MalformedCreatedAt_ReadAsNull()
    {
        var note = JsonSerializer.Deserialize<SignalkNote>("""
            { "name": "n", "position": { "latitude": 43.2, "longitude": -7.6 }, "createdAt": "soon" }
            """)!;
        var region = JsonSerializer.Deserialize<SignalkRegion>("""
            { "name": "r", "createdAt": { "at": 1 }, "isHazard": true }
            """)!;

        await Assert.That(note.CreatedAt).IsNull();
        await Assert.That(note.Position).IsNotNull();
        await Assert.That(region.CreatedAt).IsNull();
        await Assert.That(region.IsHazard).IsTrue();
    }
}

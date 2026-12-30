using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>Pin the deserialiser against the actual JSON shape signalk-server
/// returns from GET /signalk/v2/api/notifications. Uses a live
/// response where the MOB + position + createdAt arrive on the wire
/// and asserts every field round-trips correctly, so the chart marker
/// can't go missing on a deserialisation gap.</summary>
public class MobNotificationDeserializationTest
{
    private static async Task<IReadOnlyDictionary<string, ServerNotificationEnvelope>?> ListAsync(string json) =>
        (await new NotificationsApi(ApiTestHelpers.JsonClient(_ => json), ApiTestHelpers.FixedBaseUrl(),
            NullLogger<NotificationsApi>.Instance).ListActiveAsync()).Value;

    [Test]
    public async Task LiveSignalkResponse_DeserializesMobWithPositionAndCreatedAt()
    {
        const string json = """
        {
          "d5c9bae3-b8cd-4aad-8f01-d60f82eac174": {
            "context": "vessels.urn:mrn:imo:mmsi:261006533",
            "path": "notifications.buddy.urn:mrn:imo:mmsi:368194520",
            "value": {
              "state": "alert",
              "method": [],
              "message": "Your buddy SPISEA is near",
              "id": "d5c9bae3-b8cd-4aad-8f01-d60f82eac174",
              "status": {
                "silenced": false,
                "acknowledged": true,
                "canSilence": true,
                "canAcknowledge": true,
                "canClear": false
              }
            }
          },
          "2ece6243-45ca-4381-89a8-e6f6308686eb": {
            "context": "",
            "path": "notifications.mob.2ece6243-45ca-4381-89a8-e6f6308686eb",
            "value": {
              "state": "emergency",
              "method": ["visual", "sound"],
              "message": "Person Overboard!",
              "status": {
                "silenced": false,
                "acknowledged": false,
                "canSilence": false,
                "canAcknowledge": true,
                "canClear": true
              },
              "position": {
                "latitude": 25.536005,
                "longitude": -76.76157666666667
              },
              "createdAt": "2026-05-03T23:13:16.126Z",
              "id": "2ece6243-45ca-4381-89a8-e6f6308686eb"
            }
          }
        }
        """;

        var dict = await ListAsync(json);

        await Assert.That(dict).IsNotNull();
        await Assert.That(dict!.Count).IsEqualTo(2);

        var mob = dict["2ece6243-45ca-4381-89a8-e6f6308686eb"];
        await Assert.That(mob).IsNotNull();
        await Assert.That(mob.Path).IsEqualTo("notifications.mob.2ece6243-45ca-4381-89a8-e6f6308686eb");

        var dto = mob.Value;
        await Assert.That(dto).IsNotNull();
        await Assert.That(dto!.State).IsEqualTo("emergency");
        await Assert.That(dto.Id).IsEqualTo("2ece6243-45ca-4381-89a8-e6f6308686eb");
        await Assert.That(dto.Message).IsEqualTo("Person Overboard!");
        await Assert.That(dto.Position).IsNotNull();
        await Assert.That(dto.Position!.Latitude).IsEqualTo(25.536005);
        await Assert.That(dto.Position.Longitude).IsEqualTo(-76.76157666666667);
        await Assert.That(dto.CreatedAt)
            .IsEqualTo(new DateTime(2026, 5, 3, 23, 13, 16, 126, DateTimeKind.Utc));
        await Assert.That(dto.CreatedAt!.Value.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task MalformedCreatedAt_ReadsAsNull_AndKeepsTheMobInTheList()
    {
        // A notification handler that writes its own createdAt in another
        // shape must not cost the MOB: this is the reload recovery path,
        // and losing it drops a live MOB's banner and chart pin.
        const string json = """
        {
          "a": { "path": "notifications.mob.a",
                 "value": { "state": "emergency", "id": "a", "message": "MOB", "createdAt": 1735732800000 } },
          "b": { "path": "notifications.mob.b",
                 "value": { "state": "emergency", "id": "b", "message": "MOB", "createdAt": "just now" } }
        }
        """;

        var dict = await ListAsync(json);

        await Assert.That(dict!.Count).IsEqualTo(2);
        await Assert.That(dict["a"].Value!.State).IsEqualTo("emergency");
        await Assert.That(dict["a"].Value!.CreatedAt).IsNull();
        await Assert.That(dict["b"].Value!.Id).IsEqualTo("b");
        await Assert.That(dict["b"].Value!.CreatedAt).IsNull();
    }

    [Test]
    public async Task APositionWithoutCoordinates_DoesNotCostTheMob()
    {
        // The server copies the boat's position, whatever its GPS wrote there
        // when it lost its fix.
        var dict = await ListAsync("""
            { "a": { "path": "notifications.mob.a",
                     "value": { "state": "emergency", "position": { "latitude": null, "longitude": null } } } }
            """);

        await Assert.That(dict!["a"].Value!.State).IsEqualTo("emergency");
        await Assert.That(dict["a"].Value!.Position).IsEqualTo(new NotificationPositionDto(null, null));
    }

    [Test]
    [Arguments("\"Aft deck\"", "Aft deck")]
    [Arguments("7", null)]
    [Arguments("true", null)]
    [Arguments("null", null)]
    [Arguments("""[ "Aft deck" ]""", null)]
    [Arguments("""{ "en": "Aft deck" }""", null)]
    public async Task Location_That_Is_No_Text_Does_Not_Cost_The_Mob(string location, string? expected)
    {
        var json = $$"""
            { "a": { "path": "notifications.mob.a",
                     "value": { "state": "emergency", "location": {{location}}, "id": "a", "message": "MOB" } } }
            """;

        var dict = await ListAsync(json);

        await Assert.That(dict!["a"].Value).IsEqualTo(
            new ServerNotificationDto("a", "emergency", "MOB", null, null, null, Location: expected));
    }
}

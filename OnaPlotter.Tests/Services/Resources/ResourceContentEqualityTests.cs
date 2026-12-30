using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// When a resource counts as unchanged: a change that is missed leaves the
/// chart stale and lets the next edit undo what another plotter did; one that
/// is none redraws every resource on each reconnect.
/// </summary>
public class ResourceContentEqualityTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static bool Same(string a, string b) => ResourceContentEquality.SameStored(
        new SignalkRegion { Stored = Json(a) }, new SignalkRegion { Stored = Json(b) });

    // --- What the server stored --------------------------------------

    [Test]
    [Arguments("\"PoI\"", "\"Race Mark\"")]
    [Arguments("\"id\": \"f\"", "\"id\": \"g\"")]
    [Arguments("[8, 47]", "[8, 47.5]")]
    [Arguments("[8, 47, 8, 47]", "[8, 47, 9, 48]")]
    [Arguments("\"anchor\"", "\"buoy\"")]
    [Arguments("2025-01-01T12:00:00Z", "2025-01-02T12:00:00Z")]
    public async Task AChangeAtAnyLevel_AlsoOfAFieldOnaDoesNotKnow_IsAChange(string from, string to)
    {
        const string Base = """
            { "name": "A", "type": "PoI", "feature": { "type": "Feature", "id": "f",
              "geometry": { "type": "Point", "coordinates": [8, 47], "bbox": [8, 47, 8, 47] },
              "properties": { "skIcon": "anchor", "createdAt": "2025-01-01T12:00:00Z" } } }
            """;

        await Assert.That(Same(Base, Base)).IsTrue();
        await Assert.That(Same(Base, Base.Replace(from, to))).IsFalse();
    }

    [Test]
    [Arguments("""{ "name": "R" }""", """{ "name": "R", "start": "/resources/waypoints/a" }""")]
    // The same number of fields, but not the same ones.
    [Arguments("""{ "name": "R", "name": "R" }""", """{ "name": "R", "isHazard": true }""")]
    public async Task AFieldAddedOrRemoved_IsAChange(string without, string with)
    {
        await Assert.That(Same(without, with)).IsFalse();
        await Assert.That(Same(with, without)).IsFalse();
    }

    [Test]
    public async Task TheServersStampsOnly_AreNoChange()
    {
        // The REST read carries timestamp / $source, a delta may not: a
        // reconcile of a delta-fed copy must not redraw every resource.
        const string Rest = """{ "name": "R", "timestamp": "2025-06-02T10:00:00.000Z", "$source": "resources-provider" }""";
        const string Delta = """{ "name": "R" }""";
        await Assert.That(Same(Rest, Delta)).IsTrue();
        await Assert.That(Same(Delta, Rest)).IsTrue();
    }

    [Test]
    [Arguments("""{ "name": "R", "start": { "a": [1, 2] } }""", """{"name":"R","start":{"a":[1,2]}}""")]
    [Arguments("""{ "at": [1.0, 2], "speed": 5.0 }""", """{ "at": [1.00, 2.0], "speed": 5 }""")]
    public async Task OtherSpacingOrSpellingOfNumbers_IsNoChange(string a, string b) =>
        await Assert.That(Same(a, b)).IsTrue();

    [Test]
    [Arguments("""{ "speed": 1e99999999999 }""", """{ "speed": 10e99999999998 }""", false)]
    [Arguments("""{ "speed": 1e99999999999 }""", """{ "speed": 1e99999999999 }""", true)]
    [Arguments("""{ "\ud800": 1 }""", """{ "\ud800": 1 }""", false)]
    public async Task WhatCannotBeCompared_IsAChange_NotAnError(string a, string b, bool isSame) =>
        await Assert.That(Same(a, b)).IsEqualTo(isSame);

    [Test]
    [Arguments("null", "null", true)]
    [Arguments("null", "{}", false)]
    public async Task WhatIsNoObject_IsComparedAsWell(string a, string b, bool isSame) =>
        await Assert.That(Same(a, b)).IsEqualTo(isSame);

    [Test]
    public async Task WithoutTheServersJson_AResourceIsTheSameOnlyAsItself()
    {
        var region = new SignalkRegion { Name = "Rocks" };
        await Assert.That(ResourceContentEquality.SameStored(region, region)).IsTrue();
        await Assert.That(ResourceContentEquality.SameStored(region, new SignalkRegion { Name = "Rocks" })).IsFalse();
    }

    // --- The app's own version of a waypoint --------------------------

    private static SignalkWaypoint OwnPin() => new()
    {
        Id = "mob", Name = "MOB", Latitude = 47.5, Longitude = 9.5,
        CreatedAt = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc),
        IsMob = true, IsMobActive = true, MobAlarmId = "a1",
    };

    [Test]
    public async Task AnOwnPin_IsTheSame_UntilOneOfItsFieldsChanges()
    {
        await Assert.That(ResourceContentEquality.SameWaypoint(OwnPin(), OwnPin())).IsTrue();
        foreach (var change in new Action<SignalkWaypoint>[]
        {
            w => w.Name = "Other",
            w => w.Description = "red jacket",
            w => w.Latitude = 47.6,
            w => w.Longitude = 9.6,
            w => w.CreatedAt = null,
            w => w.IsMob = false,
            w => w.IsMobActive = false,
            w => w.MobAlarmId = "a2",
        })
        {
            var changed = OwnPin();
            change(changed);
            await Assert.That(ResourceContentEquality.SameWaypoint(OwnPin(), changed)).IsFalse();
        }
    }

    [Test]
    public async Task AnOwnPinWithoutATime_IsTheSameAsItsLike()
    {
        var (a, b) = (OwnPin(), OwnPin());
        a.CreatedAt = b.CreatedAt = null;

        await Assert.That(ResourceContentEquality.SameWaypoint(a, b)).IsTrue();
    }

    [Test]
    public async Task TheServersVersionOfAnOwnPin_IsAChange()
    {
        // It carries the JSON that an edit needs.
        var servers = OwnPin();
        servers.Stored = Json("""{ "name": "MOB" }""");
        await Assert.That(ResourceContentEquality.SameWaypoint(OwnPin(), servers)).IsFalse();
        await Assert.That(ResourceContentEquality.SameWaypoint(servers, OwnPin())).IsFalse();
    }

    [Test]
    public async Task APinSetInactiveHere_IsAChange_ThoughItKeepsTheServersJson()
    {
        // Or a MOB that the helm cancelled would stay active on the chart.
        var active = OwnPin();
        active.Stored = Json("""{ "name": "MOB" }""");
        var inactive = OwnPin();
        inactive.Stored = active.Stored;
        await Assert.That(ResourceContentEquality.SameWaypoint(active, inactive)).IsTrue();

        inactive.IsMobActive = false;
        await Assert.That(ResourceContentEquality.SameWaypoint(active, inactive)).IsFalse();
    }
}

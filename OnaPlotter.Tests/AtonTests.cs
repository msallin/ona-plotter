using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Tests;

public class AtonTests
{
    private static JsonElement Parse(string json)
        => JsonDocument.Parse(json).RootElement;

    // For the tests of what a value does, whenever it was heard.
    private static bool Apply(Aton a, string path, DeltaValue value) => a.Apply(path, value, TestClock.FixedUtcNow);

    [Test]
    public async Task Constructor_ExtractsMmsiFromContext()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        await Assert.That(a.Mmsi).IsEqualTo("992111234");
    }

    [Test]
    public async Task Constructor_NoMmsiOnNonStandardContext()
    {
        // Some plugins use custom identifier schemes (e.g. local
        // OpenSeaMap mark ids). Mmsi should be null rather than crash.
        var a = new Aton("atons.local-buoy-7");
        await Assert.That(a.Mmsi).IsNull();
    }

    [Test]
    public async Task ApplyName_SetsName()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "name", Parse("\"BUOY 17\""));
        await Assert.That(changed).IsTrue();
        await Assert.That(a.Name).IsEqualTo("BUOY 17");
    }

    [Test]
    public async Task ApplyName_Idempotent()
    {
        // Re-applying the same value is a no-op so the UI doesn't
        // redraw on every tick. Returns false to signal "no change".
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "name", Parse("\"BUOY 17\""));
        bool secondChanged = Apply(a, "name", Parse("\"BUOY 17\""));
        await Assert.That(secondChanged).IsFalse();
    }

    [Test]
    public async Task ApplyPosition_SetsLatLon()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "navigation.position",
            Parse("{\"latitude\":47.5, \"longitude\":-122.25}"));
        await Assert.That(changed).IsTrue();
        await Assert.That(a.Latitude).IsEqualTo(47.5);
        await Assert.That(a.Longitude).IsEqualTo(-122.25);
    }

    [Test]
    public async Task ApplyPosition_MissingFields_NoChange()
    {
        // Malformed position payload: no lat/lon, just an empty object.
        // Returns false and doesn't write garbage to lat/lon.
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "navigation.position", Parse("{}"));
        await Assert.That(changed).IsFalse();
        await Assert.That(a.Latitude).IsNull();
    }

    [Test]
    public async Task ApplyAtonType_ObjectForm_SetsIdAndName()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "atonType",
            Parse("{\"id\":14, \"name\":\"Lateral Starboard\"}"));
        await Assert.That(changed).IsTrue();
        await Assert.That(a.TypeId).IsEqualTo(14);
        await Assert.That(a.TypeName).IsEqualTo("Lateral Starboard");
    }

    [Test]
    public async Task ApplyAtonType_NumberForm_SetsIdOnly()
    {
        // Some plugins publish the bare number under atonType instead
        // of the canonical {id, name} object. The handler should
        // accept both.
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "atonType", Parse("9"));
        await Assert.That(changed).IsTrue();
        await Assert.That(a.TypeId).IsEqualTo(9);
        await Assert.That(a.TypeName).IsNull();
    }

    // Whether there is a mark in the water, and whether it is where it belongs:
    // a flag that was cleared must not stay, a malformed one must not change
    // the mark's look.
    [Test]
    [Arguments("virtual")]
    [Arguments("offPosition")]
    public async Task AFlag_IsSetAndCleared_AndAMalformedOneLeavesIt(string path)
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool? Flag() => path == "virtual" ? a.Virtual : a.OffPosition;
        await Assert.That(Flag()).IsNull();

        await Assert.That(Apply(a, path, Parse("true"))).IsTrue();
        await Assert.That(Flag()).IsTrue();
        await Assert.That(Apply(a, path, Parse("true"))).IsFalse();
        await Assert.That(Apply(a, path, Parse("42"))).IsFalse();
        await Assert.That(Flag()).IsTrue();
        await Assert.That(Apply(a, path, Parse("false"))).IsTrue();
        await Assert.That(Flag()).IsFalse();
        await Assert.That(Apply(a, path, Parse("null"))).IsTrue();
        await Assert.That(Flag()).IsNull();
    }

    [Test]
    public async Task ApplyEmptyPath_NonObjectValue_IgnoredQuietly()
    {
        // Signal K has only identity bundles on the empty path, so a
        // bare null / number / string there is a plugin's bug.
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "", Parse("null"));
        await Assert.That(changed).IsFalse();
    }

    [Test]
    public async Task ApplyIdentityBundle_FlattensToAllFields()
    {
        // SignalK servers emit a partial identity bundle on the
        // empty path with the AIS Type 21 static data folded into one
        // object. Make sure the bundle is unpacked into the same
        // typed fields the per-leaf paths set.
        var bundle = Parse(@"{
            ""name"": ""WRECK CAUTION"",
            ""mmsi"": ""992111234"",
            ""atonType"": { ""id"": 28, ""name"": ""Isolated Danger"" },
            ""virtual"": true,
            ""offPosition"": true,
            ""navigation"": { ""position"": { ""latitude"": 51.5, ""longitude"": 1.0 } }
        }");
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "", bundle);

        await Assert.That(changed).IsTrue();
        await Assert.That(a.Name).IsEqualTo("WRECK CAUTION");
        await Assert.That(a.TypeId).IsEqualTo(28);
        await Assert.That(a.TypeName).IsEqualTo("Isolated Danger");
        await Assert.That(a.Virtual).IsTrue();
        await Assert.That(a.OffPosition).IsTrue();
        await Assert.That(a.Latitude).IsEqualTo(51.5);
        await Assert.That(a.Longitude).IsEqualTo(1.0);
    }

    // The server repeats every path each minute: one the chart has no use for
    // must not draw the marks again, but the mark was heard.
    [Test]
    public async Task UnknownPath_ChangesNothing_ButTheMarkWasHeard()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");

        await Assert.That(Apply(a, "plugin.custom.field", Parse("\"hello\""))).IsFalse();

        await Assert.That(a.LastSeen).IsEqualTo(TestClock.FixedUtcNow);
    }

    // Half a surrogate pair is no text: it costs the name, not the mark's place.
    [Test]
    public async Task A_Bundle_With_A_Broken_Name_Keeps_Its_Position()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");

        Apply(a, "", Parse("""
            {"name":"\ud800","mmsi":"\ud800","atonType":{"id":14,"name":"\ud800"},
             "navigation":{"position":{"latitude":47.5,"longitude":8.5}}}
            """));

        await Assert.That((a.Name, a.Mmsi, a.TypeId, a.TypeName, a.Latitude, a.Longitude))
            .IsEqualTo(((string?)null, "992111234", 14, (string?)null, 47.5, 8.5));
    }

    [Test]
    public async Task A_Broken_Name_Of_Its_Own_Leaves_The_One_Held()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "name", Parse("\"BUOY 17\""));

        bool changed = Apply(a, "name", Parse("\"\\ud800\""));

        await Assert.That((changed, a.Name)).IsEqualTo((false, "BUOY 17"));
    }

    [Test]
    public async Task A_Null_Name_Clears_The_One_Held()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "name", Parse("\"BUOY 17\""));

        bool changed = Apply(a, "name", DeltaValue.Null);

        await Assert.That((changed, a.Name)).IsEqualTo((true, (string?)null));
    }

    [Test]
    public async Task A_Bundle_Tells_The_Mmsi_Of_A_Mark_Named_By_Something_Else()
    {
        var a = new Aton("atons.urn:mrn:signalk:uuid:b7590868-1d62-47d9-989c-32321b349fb9");

        bool changed = Apply(a, "", Parse("""{"mmsi":"992111234"}"""));

        await Assert.That((changed, a.Mmsi)).IsEqualTo((true, "992111234"));
    }

    [Test]
    public async Task A_Bundle_That_Tells_Nothing_New_Is_No_Change()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");

        bool changed = Apply(a, "", Parse("""{"mmsi":"992111234"}"""));

        await Assert.That(changed).IsFalse();
    }

    [Test]
    [Arguments("mmsi", "\"992111234\"")]
    [Arguments("atonType", "14")]
    [Arguments("atonType", """{"id":14,"name":"Lateral Starboard"}""")]
    [Arguments("", """{"name":"BUOY 17","mmsi":"992111234"}""")]
    // Malformed.
    [Arguments("atonType", "14.5")]
    [Arguments("atonType", "1e12")]
    [Arguments("atonType", "\"14\"")]
    [Arguments("atonType", """{"id":"15"}""")]
    [Arguments("atonType", """{"id":15.5}""")]
    [Arguments("", """{"mmsi":992111235,"navigation":{"state":"moored"}}""")]
    [Arguments("", """{"navigation":true}""")]
    public async Task WhatTellsNothingNewOfAKnownMark_IsNoChange(string path, string json)
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "", Parse("""{"name":"BUOY 17","atonType":{"id":14,"name":"Lateral Starboard"}}"""));

        bool changed = Apply(a, path, Parse(json));

        await Assert.That(changed).IsFalse();
        await Assert.That((a.Name, a.Mmsi, a.TypeId, a.TypeName)).IsEqualTo(("BUOY 17", "992111234", 14, "Lateral Starboard"));
    }

    [Test]
    [Arguments("name", "\"BUOY\"")]
    [Arguments("mmsi", "\"992111235\"")]
    [Arguments("sensors.ais.class", "\"BASE\"")]
    [Arguments("atonType", "2147483647")]
    [Arguments("atonType", "-2147483648")]
    [Arguments("", "{\"name\":\"BUOY\"}")]
    [Arguments("", "{\"atonType\":{\"id\":14}}")]
    [Arguments("", "{\"virtual\":true}")]
    [Arguments("", "{\"offPosition\":true}")]
    [Arguments("", "{\"navigation\":{\"position\":{\"latitude\":47.5,\"longitude\":8.5}}}")]
    public async Task WhatTellsSomethingNew_IsAChange(string path, string json)
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");

        await Assert.That(Apply(a, path, Parse(json))).IsTrue();
        await Assert.That(Apply(a, path, Parse(json))).IsFalse();
    }

    [Test]
    [Arguments(47.6, 8.5)]
    [Arguments(47.5, 8.6)]
    public async Task APositionThatMovedOnOneAxis_IsAChange(double latitude, double longitude)
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "navigation.position", Parse("""{"latitude":47.5,"longitude":8.5}"""));

        await Assert.That(Apply(a, "navigation.position",
            JsonSerializer.SerializeToElement(new { latitude, longitude }))).IsTrue();
    }
}

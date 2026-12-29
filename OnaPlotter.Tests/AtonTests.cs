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

    [Test]
    public async Task ApplyVirtual_BoolValue_Sets()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "virtual", Parse("true"));
        await Assert.That(a.Virtual).IsTrue();
        Apply(a, "virtual", Parse("false"));
        await Assert.That(a.Virtual).IsFalse();
    }

    [Test]
    public async Task ApplyVirtual_JsonNull_ClearsToNull()
    {
        // Some plugins clear the virtual flag by publishing an
        // explicit JSON null (separately from omitting the path).
        // The handler must distinguish "null" (clear) from
        // "unsupported value type" (no-op) so the dashed outline
        // goes away when the server says it should.
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "virtual", Parse("true"));
        bool changed = Apply(a, "virtual", Parse("null"));
        await Assert.That(changed).IsTrue();
        await Assert.That(a.Virtual).IsNull();
    }

    [Test]
    public async Task ApplyVirtual_UnknownValueType_NoChange()
    {
        // A malformed delta with a number where bool is expected:
        // don't flap the dashed outline. The current state stands.
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "virtual", Parse("true"));
        bool changed = Apply(a, "virtual", Parse("42"));
        await Assert.That(changed).IsFalse();
        await Assert.That(a.Virtual).IsTrue();
    }

    [Test]
    public async Task ApplyEmptyPath_NonObjectValue_IgnoredQuietly()
    {
        // Nothing is stored under Properties[""]: the SignalK spec
        // only emits empty-path deltas as identity bundles, so a
        // bare null / number / string on the empty path is a plugin
        // bug we'd rather just drop.
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "", Parse("null"));
        await Assert.That(changed).IsFalse();
        await Assert.That(a.Properties.ContainsKey("")).IsFalse();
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
            ""navigation"": { ""position"": { ""latitude"": 51.5, ""longitude"": 1.0 } }
        }");
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        bool changed = Apply(a, "", bundle);

        await Assert.That(changed).IsTrue();
        await Assert.That(a.Name).IsEqualTo("WRECK CAUTION");
        await Assert.That(a.TypeId).IsEqualTo(28);
        await Assert.That(a.TypeName).IsEqualTo("Isolated Danger");
        await Assert.That(a.Virtual).IsTrue();
        await Assert.That(a.Latitude).IsEqualTo(51.5);
        await Assert.That(a.Longitude).IsEqualTo(1.0);
    }

    [Test]
    public async Task UnknownPath_StoredInPropertiesBag()
    {
        // A plugin publishes some custom path we don't model. It should
        // land in Properties so the popover can still show it without
        // a code change.
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        Apply(a, "plugin.custom.field", Parse("\"hello\""));
        await Assert.That(a.Properties.ContainsKey("plugin.custom.field")).IsTrue();
    }

    [Test]
    public async Task UnknownPath_SameValueAgain_IsNotAChange()
    {
        var a = new Aton("atons.urn:mrn:imo:mmsi:992111234");
        await Assert.That(Apply(a, "plugin.custom.field", Parse("\"hello\""))).IsTrue();
        await Assert.That(Apply(a, "plugin.custom.field", Parse("\"hello\""))).IsFalse();
        await Assert.That(Apply(a, "plugin.custom.field", Parse("\"bye\""))).IsTrue();
    }

    [Test]
    public async Task ExtractMmsi_WellFormed()
    {
        await Assert.That(Aton.ExtractMmsi("atons.urn:mrn:imo:mmsi:992111234"))
            .IsEqualTo("992111234");
    }

    [Test]
    public async Task ExtractMmsi_NoMmsiSegment_ReturnsNull()
    {
        await Assert.That(Aton.ExtractMmsi("atons.local-buoy-7")).IsNull();
        await Assert.That(Aton.ExtractMmsi("atons.")).IsNull();
        await Assert.That(Aton.ExtractMmsi("")).IsNull();
    }
}

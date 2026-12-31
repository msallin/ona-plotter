using System.Text.Json;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Tests;

/// <summary>
/// Pinning tests for the Radar API response parser: the radar list in
/// its versioned envelope, keyed by id or listed with inline ids.
/// Capabilities + controls follow the documented schemas verbatim, so
/// we just verify our DTOs round-trip a sample drawn from the spec.
/// </summary>
public class RadarApiParseTests
{
    private static RadarList Parse(string json) => RadarApi.ParseRadarList(JsonDocument.Parse(json).RootElement);

    [Test]
    public async Task ParseRadarList_KeyedById_ExtractsIdFromKey()
    {
        // The example of docs/develop/rest-api/radar_api.md, in its envelope.
        const string json = """
            {
              "version": "3.4.0",
              "radars": {
                "nav1034A": {
                  "brand": "AcmeRadar",
                  "model": "R200",
                  "name": "R200 A",
                  "radarIpAddress": "192.168.1.50",
                  "spokeDataUrl": "ws://host/signalk/v2/api/vessels/self/radars/nav1034A/spokes",
                  "streamUrl": "ws://host/signalk/v1/stream"
                },
                "nav1034B": {
                  "brand": "AcmeRadar",
                  "model": "R200",
                  "name": "R200 B",
                  "radarIpAddress": "192.168.1.50",
                  "spokeDataUrl": "ws://host/signalk/v2/api/vessels/self/radars/nav1034B/spokes",
                  "streamUrl": "ws://host/signalk/v1/stream"
                }
              }
            }
            """;

        var list = Parse(json);

        await Assert.That(list.Version).IsEqualTo("3.4.0");
        await Assert.That(list.Radars.Count).IsEqualTo(2);
        await Assert.That(list.Radars[0].Id).IsEqualTo("nav1034A");
        await Assert.That(list.Radars[0].Brand).IsEqualTo("AcmeRadar");
        await Assert.That(list.Radars[0].Model).IsEqualTo("R200");
        await Assert.That(list.Radars[0].SpokeDataUrl).Contains("nav1034A/spokes");
        await Assert.That(list.Radars[1].Id).IsEqualTo("nav1034B");
    }

    [Test]
    public async Task ParseRadarList_Listed_UsesInlineId()
    {
        // No spokeDataUrl / streamUrl: the DTO keeps them nullable so the
        // parser doesn't throw.
        const string json = """
            {
              "version": "3.4.0",
              "radars": [
                {
                  "id": "nav0231A",
                  "name": "R200 31 A",
                  "brand": "AcmeRadar",
                  "status": "standby",
                  "spokesPerRevolution": 2048,
                  "maxSpokeLen": 1024,
                  "range": 22224
                },
                { "id": "nav0231B", "name": "R200 31 B" }
              ]
            }
            """;

        var list = Parse(json).Radars;

        await Assert.That(list.Count).IsEqualTo(2);
        await Assert.That(list[0].Id).IsEqualTo("nav0231A");
        await Assert.That(list[0].Status).IsEqualTo("standby");
        await Assert.That(list[1].Id).IsEqualTo("nav0231B");
    }

    [Test]
    public async Task ParseRadarList_Listed_ABadEntryCostsItselfOnly()
    {
        const string json = """
            { "version": "3.4.0", "radars": [ 42, null, { "id": "nav1", "name": 5 }, { "id": "nav2" } ] }
            """;
        var list = Parse(json).Radars;
        await Assert.That(list.Count).IsEqualTo(1);
        await Assert.That(list[0].Id).IsEqualTo("nav2");
    }

    [Test]
    public async Task ParseRadarList_KeyedById_SkipsNonObjectValues()
    {
        const string json = """
            { "version": "3.4.0", "radars": { "count": 1, "nav1": { "name": "R200 A" }, "\ud800": 2 } }
            """;
        var list = Parse(json).Radars;
        await Assert.That(list.Count).IsEqualTo(1);
        await Assert.That(list[0].Id).IsEqualTo("nav1");
    }

    [Test]
    public async Task LegendPixel_NestedObjectValue_DoesNotDesyncReader()
    {
        // Pedantic guard: if a non-conforming server ships a nested
        // object or array as a channel value, we clamp to zero AND
        // advance the reader past the whole value. A reader left
        // mid-object would trip the outer loop's EndObject check on
        // the nested brace, dropping subsequent channels.
        const string json = """
            { "type": "normal", "color": { "r": { "nested": 5 }, "g": 128, "b": 64 } }
            """;

        var p = JsonSerializer.Deserialize(json, SignalkJsonContext.Default.LegendPixel);

        await Assert.That(p).IsNotNull();
        // r clamped to 0 (unparseable); g + b must still land.
        await Assert.That(p!.Color.R).IsEqualTo((byte)0);
        await Assert.That(p.Color.G).IsEqualTo((byte)128);
        await Assert.That(p.Color.B).IsEqualTo((byte)64);
    }

    [Test]
    [Arguments("""{ "radars": { "nav1": { "name": "A" } } }""")]
    [Arguments("""{ "version": 3.4, "radars": { "nav1": { "name": "A" } } }""")]
    public async Task ParseRadarList_NoStringVersion_ReadsAsNull(string json)
    {
        // The overlay treats such a server as older than Radar API 3.4.0.
        var list = Parse(json);
        await Assert.That(list.Version).IsNull();
        await Assert.That(list.Radars.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("""{ "version": "3.4.0", "radars": {} }""")]
    [Arguments("""{ "version": "3.4.0", "radars": [] }""")]
    public async Task ParseRadarList_NoRadars_ReturnsEmptyList(string json)
    {
        await Assert.That(Parse(json).Radars.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{ "nav1": { "name": "A" } }""")]
    [Arguments("""[ { "id": "nav1" } ]""")]
    public async Task ParseRadarList_PreEnvelopeList_NamesRadarsWithoutReadingThem(string json)
    {
        // A server older than Radar API 3.4.0 answers a bare dict or list.
        // Its radars are not read; the overlay says the server is too old.
        var list = Parse(json);
        await Assert.That(list.Radars).IsEmpty();
        await Assert.That(list.PreEnvelopeRadars).IsTrue();
        await Assert.That(list.Version).IsNull();
    }

    [Test]
    [Arguments("{}")]
    [Arguments("[]")]
    public async Task ParseRadarList_EmptyPreEnvelopeList_HasNoRadars(string json)
    {
        var list = Parse(json);
        await Assert.That(list.NamesRadars).IsFalse();
    }

    [Test]
    [Arguments("null")]
    [Arguments("\"nope\"")]
    [Arguments("42")]
    [Arguments("[ 1 ]")]
    [Arguments("""[ { "id": "nav1" }, "x" ]""")]
    [Arguments("""{ "error": "busy" }""")]
    [Arguments("""{ "version": "3.4.0", "radars": null }""")]
    public async Task ParseRadarList_NotARadarList_IsMalformed(string json)
    {
        // A wrong shape says nothing about the radars. A malformed body
        // (ResourceHttp turns the JsonException into a failed read, no
        // toast) keeps the radars the manager has; an empty list would
        // prune them.
        await Assert.That(() => Parse(json)).Throws<JsonException>();
    }

    [Test]
    public async Task LegendPixel_Color_AcceptsObjectForm()
    {
        // Reference implementation emits the object-colour form; spec
        // documents the hex-string form. Our DTO's converter tolerates
        // both. This test pins the object path.
        const string json = """
            { "type": "normal", "color": { "r": 0, "g": 0, "b": 51, "a": 255 } }
            """;

        var p = JsonSerializer.Deserialize(json, SignalkJsonContext.Default.LegendPixel);

        await Assert.That(p).IsNotNull();
        await Assert.That(p!.Type).IsEqualTo("normal");
        await Assert.That(p.Color.R).IsEqualTo((byte)0);
        await Assert.That(p.Color.G).IsEqualTo((byte)0);
        await Assert.That(p.Color.B).IsEqualTo((byte)51);
        await Assert.That(p.Color.A).IsEqualTo((byte)255);
    }

    [Test]
    [Arguments("#FF00FFFF", 0xFF, 0x00, 0xFF, 0xFF)]
    [Arguments("#FF8040", 0xFF, 0x80, 0x40, 0xFF)]
    [Arguments("#abcdef80", 0xAB, 0xCD, 0xEF, 0x80)]
    [Arguments("#11223300", 0x11, 0x22, 0x33, 0x00)]
    // Not a colour: transparent black.
    [Arguments("", 0, 0, 0, 0)]
    [Arguments("FF8040", 0, 0, 0, 0)]
    [Arguments("#FF80", 0, 0, 0, 0)]
    [Arguments("#FF80401122", 0, 0, 0, 0)]
    [Arguments("#GGHHII", 0, 0, 0, 0)]
    [Arguments("#FF8040Z0", 0, 0, 0, 0)]
    public async Task LegendPixel_Color_AcceptsHexStringForm(string color, int r, int g, int b, int a)
    {
        // Spec-documented form.
        var p = JsonSerializer.Deserialize(
            $$"""{ "type": "normal", "color": "{{color}}" }""", SignalkJsonContext.Default.LegendPixel);
        await Assert.That(p!.Color).IsEqualTo(new RadarColor((byte)r, (byte)g, (byte)b, (byte)a));
    }

    [Test]
    public async Task LegendPixel_Color_TakesAChannelThatIsNoWholeNumber()
    {
        var p = JsonSerializer.Deserialize(
            """{ "type": "normal", "color": { "r": 255.0, "g": 1e3, "b": 127.6, "a": -4 } }""",
            SignalkJsonContext.Default.LegendPixel);
        await Assert.That(p!.Color).IsEqualTo(new RadarColor(255, 255, 128, 0));
    }

    /// <summary>None of these is in the spec; one bad pixel must not stop the rest of
    /// the legend.</summary>
    [Test]
    [Arguments("""{ "type": "normal", "color": null }""")]
    [Arguments("""{ "type": "normal", "color": [255, 0, 0] }""")]
    [Arguments("""{ "type": "normal", "color": 16711680 }""")]
    public async Task LegendPixel_Color_OfAnotherShape_IsTransparent(string json)
    {
        var p = JsonSerializer.Deserialize(json, SignalkJsonContext.Default.LegendPixel);
        await Assert.That(p).IsNotNull();
        await Assert.That(p!.Color).IsEqualTo(default(RadarColor));
    }

    [Test]
    public async Task RadarLegend_DopplerArrayForm_DoesNotBreakDeserialisation()
    {
        // Mayara ships dopplerApproaching / dopplerReceding as
        // [startByte, count] arrays, NOT scalars. Typed as int? in the
        // DTO, STJ would throw a JsonException on the array token,
        // RadarApi.GetCapabilitiesAsync would return null, and the
        // radar layer would fall back to its default palette.
        // The doppler-band byte indices are intentionally not modelled
        // (see RadarDtos.cs), so STJ skips them and the rest of the
        // legend lands. Pin that the array form is harmless: every
        // other legend field reaches the DTO regardless.
        const string json = """
            {
              "lowReturn": 1,
              "mediumReturn": 5,
              "strongReturn": 10,
              "dopplerApproaching": [17, 1],
              "dopplerReceding": [18, 1],
              "dopplerRain": [19, 1],
              "historyStart": 19,
              "pixelColors": 16,
              "pixels": [
                { "type": "normal", "color": "#000000ff" }
              ]
            }
            """;
        var leg = JsonSerializer.Deserialize(json, SignalkJsonContext.Default.RadarLegend);
        await Assert.That(leg).IsNotNull();
        await Assert.That(leg!.MediumReturn).IsEqualTo(5);
        await Assert.That(leg.Pixels.Length).IsEqualTo(1);
    }

    [Test]
    public async Task RadarCapabilities_DeserialisesFullMayaraResponse()
    {
        // End-to-end pin: the actual openplotter / Mayara
        // /capabilities response, whose doppler-array shape can make
        // GetCapabilitiesAsync return null. Verify the full document
        // round-trips and the legend lands non-null (a null legend
        // shows up as bytes 1-4 falling back to default blue).
        const string json = """
            {
              "maxRange": 66672,
              "minRange": 50,
              "supportedRanges": [50, 100, 1852],
              "spokesPerRevolution": 2048,
              "maxSpokeLength": 1024,
              "pixelValues": 16,
              "legend": {
                "dopplerApproaching": [17, 1],
                "dopplerReceding": [18, 1],
                "dopplerRain": null,
                "historyStart": 19,
                "lowReturn": 1,
                "mediumReturn": 5,
                "strongReturn": 10,
                "pixelColors": 16,
                "pixels": [
                  { "type": "normal", "color": "#00000000" },
                  { "type": "normal", "color": "#000033ff" }
                ]
              },
              "hasDoppler": true,
              "hasDualRange": true,
              "hasDualRadar": true,
              "hasSparseSpokes": false,
              "noTransmitSectors": 4,
              "stationary": false,
              "controls": {}
            }
            """;
        var caps = JsonSerializer.Deserialize(json, SignalkJsonContext.Default.RadarCapabilities);
        await Assert.That(caps).IsNotNull();
        await Assert.That(caps!.Legend).IsNotNull();
        await Assert.That(caps.Legend!.MediumReturn).IsEqualTo(5);
        await Assert.That(caps.Legend.Pixels.Length).IsEqualTo(2);
    }

    [Test]
    public async Task Capabilities_ParsesDocSample()
    {
        const string json = """
            {
              "maxRange": 74080,
              "minRange": 50,
              "supportedRanges": [50, 75, 100, 250, 500, 1000, 2000, 24000, 74080],
              "spokesPerRevolution": 2048,
              "maxSpokeLength": 1024,
              "pixelValues": 16,
              "hasDoppler": true,
              "hasDualRadar": false,
              "hasDualRange": true,
              "hasSparseSpokes": false,
              "noTransmitSectors": 2,
              "controls": {
                "gain": {
                  "id": 4, "name": "Gain", "category": "base",
                  "dataType": "number", "minValue": 0, "maxValue": 100,
                  "stepValue": 1, "hasAuto": true
                }
              },
              "legend": {
                "lowReturn": 1, "mediumReturn": 8, "strongReturn": 13,
                "targetBorder": 17, "dopplerApproaching": 18,
                "dopplerReceding": 19, "historyStart": 20,
                "pixelColors": 16,
                "pixels": [
                  { "type": "normal", "color": { "r": 0, "g": 0, "b": 0, "a": 0 } },
                  { "type": "normal", "color": { "r": 0, "g": 0, "b": 51, "a": 255 } }
                ]
              }
            }
            """;

        var cap = JsonSerializer.Deserialize(json, SignalkJsonContext.Default.RadarCapabilities);

        await Assert.That(cap).IsNotNull();
        await Assert.That(cap!.SpokesPerRevolution).IsEqualTo(2048);
        await Assert.That(cap.MaxSpokeLength).IsEqualTo(1024);
        await Assert.That(cap.Controls).ContainsKey("gain");
        await Assert.That(cap.Legend).IsNotNull();
        await Assert.That(cap.Legend!.Pixels.Length).IsEqualTo(2);
    }

    // The body of a control write as the radar API sends it.
    private static async Task<string> PutBody(ControlValue value)
    {
        string body = "";
        var api = new RadarApi(ApiTestHelpers.MockClient(req =>
        {
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }), ApiTestHelpers.FixedBaseUrl(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RadarApi>.Instance, TestClock.New());
        await api.SetControlAsync("nav0231A", "range", value);
        return body;
    }

    [Test]
    public async Task ControlValue_PutBody_IsMinimalSpecShape()
    {
        // Pin the over-the-wire shape for control writes: only the
        // value field. Mayara/SK rejects a body with fields it does not
        // know (HTTP 400).
        //
        // Driven through ControlValue.ForRange so the test exercises
        // the actual production factory, not a stand-in. The range is
        // a JSON number: mayara snaps a numeric range to the radar's
        // nearest supported range.
        var wire = await PutBody(ControlValue.ForRange(1852));
        await Assert.That(wire).IsEqualTo("""{"value":1852}""");
    }

    [Test]
    public async Task ControlValue_ForRange_WireShapeIsCultureInvariant()
    {
        // Lock the contract that the range PUT body does not depend on
        // CurrentCulture: a future refactor that formats the number as
        // text with a culture-sensitive format would otherwise send
        // "74.080" or "74,080" from a non-en-US helm and the server
        // would reject the value.
        var prev = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // de-DE uses "." as thousands separator and "," as decimal,
            // so any leak from CurrentCulture into the wire shape would
            // change the digits or punctuation in the string.
            System.Globalization.CultureInfo.CurrentCulture =
                new System.Globalization.CultureInfo("de-DE");
            var wire = await PutBody(ControlValue.ForRange(74080));
            await Assert.That(wire).IsEqualTo("""{"value":74080}""");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = prev;
        }
    }

    [Test]
    [Arguments("""{ "color": "\ud800" }""", 0, 0)]
    [Arguments("""{ "color": { "\ud800": 9, "g": 128 } }""", 128, 255)]
    public async Task LegendPixel_BrokenText_CostsOnlyItself(string json, int g, int a)
    {
        var p = JsonSerializer.Deserialize(json, SignalkJsonContext.Default.LegendPixel);

        await Assert.That(p!.Color).IsEqualTo(new RadarColor(0, (byte)g, 0, (byte)a));
    }

    [Test]
    public async Task ParseRadarList_AKeyedEntrysOwnIdStands_AndAListedOneWithoutStaysWithout()
    {
        var keyed = Parse("""{ "version": "3.4.0", "radars": { "key": { "id": "own" } } }""");
        var listed = Parse("""{ "version": "3.4.0", "radars": [ { "name": "no id" } ] }""");

        await Assert.That(keyed.Radars.Single().Id).IsEqualTo("own");
        await Assert.That(listed.Radars.Single().Id).IsEqualTo("");
    }
}

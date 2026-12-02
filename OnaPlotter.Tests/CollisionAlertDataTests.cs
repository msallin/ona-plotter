using System.Text.Json;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the parse of the Signal K Collision Alerts plugin's notification
/// <c>data</c> block: the required fields gate the parse, optional ones
/// degrade to null, and malformed input never throws.
/// </summary>
public class CollisionAlertDataTests
{
    private static bool Parse(string json, out CollisionAlertData? data)
    {
        using var doc = JsonDocument.Parse(json);
        return CollisionAlertData.TryParse(doc.RootElement, out data);
    }

    [Test]
    public async Task FullPluginPayload_ParsesEveryField()
    {
        // Real-world shape the plugin's ManagedAlarmSink sends for an AIS target.
        const string json = """
            {"targetRef":"vessels.urn:mrn:imo:mmsi:211234567","source":"ais",
             "cpa":778.2,"tcpa":360,"range":4100,"targetCog":1.57,"targetSog":5.2,
             "cpaPositions":{"own":{"latitude":1,"longitude":2}}}
            """;

        await Assert.That(Parse(json, out var d)).IsTrue();
        await Assert.That(d).IsEqualTo(new CollisionAlertData(
            "vessels.urn:mrn:imo:mmsi:211234567", "ais", 778.2, 360, 4100, 1.57, 5.2));
    }

    [Test]
    public async Task StoppedTarget_NullCog_ParsesAsNull()
    {
        const string json = """{"targetRef":"targets.radar:r1","cpa":0,"tcpa":0,"range":10,"targetCog":null,"targetSog":0}""";

        await Assert.That(Parse(json, out var d)).IsTrue();
        await Assert.That(d!.TargetCogRad).IsNull();
        await Assert.That(d.TargetSogMs).IsEqualTo(0);
        await Assert.That(d.Source).IsNull();
    }

    [Test]
    public async Task OptionalFieldsMissing_ParseAsNull()
    {
        await Assert.That(Parse("""{"targetRef":"vessels.x","cpa":1,"tcpa":2}""", out var d)).IsTrue();
        await Assert.That(d!.RangeMetres).IsNull();
        await Assert.That(d.TargetCogRad).IsNull();
        await Assert.That(d.TargetSogMs).IsNull();
    }

    [Test]
    [Arguments("""{"cpa":1,"tcpa":2}""")]                              // no targetRef
    [Arguments("""{"targetRef":"","cpa":1,"tcpa":2}""")]               // empty targetRef
    [Arguments("""{"targetRef":7,"cpa":1,"tcpa":2}""")]                // non-string targetRef
    [Arguments("""{"targetRef":"vessels.x","tcpa":2}""")]              // no cpa
    [Arguments("""{"targetRef":"vessels.x","cpa":1}""")]               // no tcpa
    [Arguments("""{"targetRef":"vessels.x","cpa":"1","tcpa":2}""")]    // string cpa
    [Arguments("""{"targetRef":"vessels.x","cpa":1,"tcpa":null}""")]   // null tcpa
    [Arguments("""{"targetRef":"vessels.x","cpa":1e400,"tcpa":2}""")]  // overflows to infinity
    [Arguments("null")]
    [Arguments("[]")]
    [Arguments("\"text\"")]
    public async Task MalformedPayload_ReturnsFalse(string json)
    {
        await Assert.That(Parse(json, out var d)).IsFalse();
        await Assert.That(d).IsNull();
    }

    [Test]
    public async Task NegativeTcpa_IsKept()
    {
        // A target just past its closest approach is still reported; the
        // consumer clamps the countdown, the parser does not.
        await Assert.That(Parse("""{"targetRef":"vessels.x","cpa":5,"tcpa":-3}""", out var d)).IsTrue();
        await Assert.That(d!.TcpaSeconds).IsEqualTo(-3);
    }
}

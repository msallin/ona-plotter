using OnaPlotter.Services;

namespace OnaPlotter.Tests;

// Pinning the radar-path parser: Mayara emits target deltas under
// vessels.self on paths like radars.<rid>.targets.<tid>.<field>. A naive
// split('.') mis-parses any ID that contains a dot (IPv4 hardware IDs,
// dotted hex hashes); these tests cover the happy path and the edge cases
// that motivated splitting on the literal ".targets." separator instead.
public class SignalkClientRadarParseTests
{
    [Test]
    public async Task Parse_HappyPath()
    {
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.r1.targets.t1.position");
        await Assert.That(r.HasValue).IsTrue();
        await Assert.That(r!.Value.RadarId.ToString()).IsEqualTo("r1");
        await Assert.That(r.Value.TargetId.ToString()).IsEqualTo("t1");
        await Assert.That(r.Value.Field.ToString()).IsEqualTo("position");
    }

    [Test]
    public async Task Parse_NestedField()
    {
        // Fields like navigation.position arrive dotted; everything after
        // the target id must be preserved verbatim.
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.r1.targets.t1.navigation.position");
        await Assert.That(r!.Value.Field.ToString()).IsEqualTo("navigation.position");
    }

    [Test]
    public async Task Parse_DottedRadarId()
    {
        // Radar ID with dots, e.g. an IPv4 hardware identifier.
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.192.168.1.42.targets.T001.position");
        await Assert.That(r.HasValue).IsTrue();
        await Assert.That(r!.Value.RadarId.ToString()).IsEqualTo("192.168.1.42");
        await Assert.That(r.Value.TargetId.ToString()).IsEqualTo("T001");
        await Assert.That(r.Value.Field.ToString()).IsEqualTo("position");
    }

    [Test]
    public async Task Parse_RejectsWrongPrefix()
    {
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("navigation.position").HasValue).IsFalse();
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radar.r1.targets.t1.position").HasValue).IsFalse();
    }

    [Test]
    public async Task Parse_RejectsMissingTargets()
    {
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.r1.status").HasValue).IsFalse();
    }

    [Test]
    public async Task Parse_RejectsEmptyRadarId()
    {
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars..targets.t1.position").HasValue).IsFalse();
    }

    [Test]
    public async Task Parse_SpecShape_BareTargetId()
    {
        // Radar API v3.1 delta path stops at the target id; the value
        // carries the whole target object. Must now parse (with a
        // null field to signal "whole-object shape") instead of
        // being rejected as before.
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.r1.targets.t1");
        await Assert.That(r.HasValue).IsTrue();
        await Assert.That(r!.Value.RadarId.ToString()).IsEqualTo("r1");
        await Assert.That(r.Value.TargetId.ToString()).IsEqualTo("t1");
        await Assert.That(r.Value.HasField).IsFalse();
    }

    [Test]
    public async Task Parse_SpecShape_DottedRadarId()
    {
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.192.168.1.42.targets.T001");
        await Assert.That(r.HasValue).IsTrue();
        await Assert.That(r!.Value.RadarId.ToString()).IsEqualTo("192.168.1.42");
        await Assert.That(r.Value.TargetId.ToString()).IsEqualTo("T001");
        await Assert.That(r.Value.HasField).IsFalse();
    }

    [Test]
    public async Task BuildContext_JoinsRadarAndTargetUnderTheStorePrefix()
    {
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.192.168.1.42.targets.T001.position");
        await Assert.That(r!.Value.BuildContext()).IsEqualTo($"{AisStore.RadarContextPrefix}192.168.1.42.T001");
    }

    [Test]
    public async Task Parse_RejectsTrailingDot()
    {
        // "radars.r1.targets.t1." was a spec-shape candidate with an
        // empty field, which is nonsense. Rejected outright.
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.r1.targets.t1.").HasValue).IsFalse();
    }

    [Test]
    public async Task Parse_RejectsEmptyTargetId()
    {
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.r1.targets.").HasValue).IsFalse();
    }
}

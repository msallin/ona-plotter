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
    [Arguments("radars.r1.targets.t1.position", "r1", "t1")]
    [Arguments("radars.192.168.1.42.targets.T001.position", "192.168.1.42", "T001")] // an IPv4 hardware id
    [Arguments("radars.r1.targets.targets.position", "r1", "targets")] // the first separator splits
    public async Task Parse_AFieldOfATarget(string path, string radarId, string targetId)
    {
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath(path);
        await Assert.That(r.HasValue).IsTrue();
        await Assert.That(r!.Value.RadarId.ToString()).IsEqualTo(radarId);
        await Assert.That(r.Value.TargetId.ToString()).IsEqualTo(targetId);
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
    public async Task Parse_RejectsWrongPrefix()
    {
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("navigation.position").HasValue).IsFalse();
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radar.r1.targets.t1.position").HasValue).IsFalse();
    }

    [Test]
    [Arguments("radars.r1.status")]
    [Arguments("radars..targets.t1.position")]
    [Arguments("radars.r1.targets.t1.")] // an empty field
    [Arguments("radars.r1.targets.")]
    [Arguments("radars.r1.targets..position")]
    public async Task Parse_RejectsMalformedPaths(string path)
    {
        await Assert.That(OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath(path).HasValue).IsFalse();
    }

    /// <summary>Radar API v3.1: the path stops at the target id and the value carries
    /// the whole target; no field says so.</summary>
    [Test]
    [Arguments("radars.r1.targets.t1", "r1", "t1")]
    [Arguments("radars.192.168.1.42.targets.T001", "192.168.1.42", "T001")]
    public async Task Parse_SpecShape_TheWholeTarget(string path, string radarId, string targetId)
    {
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath(path);
        await Assert.That(r.HasValue).IsTrue();
        await Assert.That(r!.Value.RadarId.ToString()).IsEqualTo(radarId);
        await Assert.That(r.Value.TargetId.ToString()).IsEqualTo(targetId);
        await Assert.That(r.Value.HasField).IsFalse();
    }

    [Test]
    public async Task BuildContext_JoinsRadarAndTargetUnderTheStorePrefix()
    {
        var r = OnaPlotter.Services.Signalk.AisDeltaHandler.TryParseRadarTargetPath("radars.192.168.1.42.targets.T001.position");
        await Assert.That(r!.Value.BuildContext()).IsEqualTo($"{AisStore.RadarContextPrefix}192.168.1.42.T001");
    }
}

using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests.Services.Signalk;

/// <summary>What <see cref="AisDeltaHandler.ApplyRadar"/> makes of a radar
/// target, as one object or field by field.</summary>
public class AisDeltaHandlerTests
{
    private const string Target = "radars.nav1.targets.7";
    private const string Position = """{"latitude":47.0,"longitude":8.0}""";

    private readonly AisStore _ais = TestAis.Store();

    private void Tell(string path, string json) =>
        new AisDeltaHandler(_ais).ApplyRadar(path, JsonDocument.Parse(json).RootElement, null);

    [Test]
    public async Task ATarget_ToldFieldByField_IsOne_UntilItIsLost()
    {
        Tell(Target + ".position", Position);
        Tell(Target + ".course", "1.5");
        Tell(Target + ".speed", "4.2");
        Tell(Target + ".status", "\"tracking\"");

        var v = _ais.GetVessels().Single();
        await Assert.That((v.Latitude, v.Longitude, v.CourseOverGround, v.SpeedOverGround)).IsEqualTo((47.0, 8.0, 1.5, 4.2));

        Tell(Target + ".status", "\"lost\"");
        await Assert.That(_ais.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"course":1.5,"speed":4.2}""", 1.5, 4.2)]
    [Arguments("""{"speed":4.2}""", null, 4.2)]
    [Arguments("""{"course":1.5}""", 1.5, null)]
    [Arguments("""{"course":"N","speed":"fast"}""", null, null)]
    public async Task ATarget_IsShown_WhateverIsKnownOfItsMotion(string motion, double? course, double? speed)
    {
        Tell(Target, $$"""{"id":7,"status":"tracking","position":{{Position}},"motion":{{motion}}}""");

        var v = _ais.GetVessels().Single();
        await Assert.That((v.Latitude, v.CourseOverGround, v.SpeedOverGround)).IsEqualTo((47.0, course, speed));
    }
}

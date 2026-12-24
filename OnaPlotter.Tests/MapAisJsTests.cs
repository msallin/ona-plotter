using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// What the AIS facade answers, and the form of its payloads on the wire.
/// The plain calls are in <see cref="MapFacadeCallTests"/>.
/// </summary>
public class MapAisJsTests
{
    private static AisUpdatePayload Update() => new(
        Seq: 1, BaseSeq: AisUpdatePayload.FullSnapshot,
        NowUtc: "2026-01-01T12:00:00Z",
        Vessels: [new() { Context = "abc", Lat = 0, Lon = 0 }],
        Removed: []);

    [Test]
    public async Task UpdateAisTargetsAsync_ForwardsUpdateAndReturnsAcceptance()
    {
        var fake = new RecordingJsRef();
        fake.Returns["updateAisTargets"] = true;
        var sut = new MapAisJs(fake);
        var update = Update();

        bool accepted = await sut.UpdateAisTargetsAsync(update);

        await Assert.That(fake.Calls.Count).IsEqualTo(1);
        await Assert.That(fake.Calls[0].id).IsEqualTo("updateAisTargets");
        await Assert.That(fake.Calls[0].args.Length).IsEqualTo(1);
        await Assert.That(fake.Calls[0].args[0]).IsSameReferenceAs(update);
        await Assert.That(accepted).IsTrue();
    }

    [Test]
    public async Task UpdateAisTargetsAsync_RefusedByRenderer_ReturnsFalse()
    {
        var fake = new RecordingJsRef();
        fake.Returns["updateAisTargets"] = false;
        var sut = new MapAisJs(fake);

        await Assert.That(await sut.UpdateAisTargetsAsync(Update())).IsFalse();
    }

    [Test]
    public async Task UpdateAisTargetsAsync_OnDisconnected_ReturnsFalse()
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var sut = new MapAisJs(fake);

        await Assert.That(await sut.UpdateAisTargetsAsync(Update())).IsFalse();
    }

    [Test]
    [Arguments(AisLabel.Always, "always")]
    [Arguments(AisLabel.Declutter, "declutter")]
    public async Task AisLabel_WireValues(AisLabel label, string wire)
    {
        // aisLayer.js labelShown compares these strings: pin them.
        var v = new AisVesselPayload { Context = "v1", Label = label };
        var root = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(v)).RootElement;
        await Assert.That(root.GetProperty("label").GetString()).IsEqualTo(wire);
    }

    [Test]
    public async Task AisLabel_Hidden_IsOmitted()
    {
        var v = new AisVesselPayload { Context = "v1", Label = AisLabel.Hidden };
        var root = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(v)).RootElement;
        await Assert.That(root.TryGetProperty("label", out _)).IsFalse();
    }

    [Test]
    public async Task AisUpdatePayload_SerialisesCompactCamelCaseWire()
    {
        // Pins the renderer contract: camelCase keys, enum roles as
        // lower-case strings, null / default fields omitted so an idle
        // vessel costs only a few bytes.
        var update = new AisUpdatePayload(
            Seq: 4, BaseSeq: 3, NowUtc: "2026-01-01T12:00:00Z",
            Vessels:
            [
                new()
                {
                    Context = "v1", Lat = 1.5, Lon = 2.5,
                    MarkerTone = AisTone.Danger,
                    VectorTone = AisTone.Ship,
                    CpaOverlay = AisCpaOverlay.Warn,
                    LastAisSeen = "2026-01-01T11:59:00Z",
                    TrailAppend = [1.5, 2.5],
                    TrailTrim = 2,
                },
            ],
            Removed: ["v2"]);

        string json = System.Text.Json.JsonSerializer.Serialize(update);
        var root = System.Text.Json.JsonDocument.Parse(json).RootElement;
        var v = root.GetProperty("vessels")[0];

        await Assert.That(root.GetProperty("baseSeq").GetInt32()).IsEqualTo(3);
        await Assert.That(root.GetProperty("removed")[0].GetString()).IsEqualTo("v2");
        await Assert.That(v.GetProperty("markerTone").GetString()).IsEqualTo("danger");
        await Assert.That(v.GetProperty("vectorTone").GetString()).IsEqualTo("ship");
        await Assert.That(v.GetProperty("cpaOverlay").GetString()).IsEqualTo("warn");
        await Assert.That(v.GetProperty("trailTrim").GetInt32()).IsEqualTo(2);
        await Assert.That(v.TryGetProperty("static", out _)).IsFalse();
        await Assert.That(v.TryGetProperty("trail", out _)).IsFalse();
        await Assert.That(v.TryGetProperty("opacity", out _)).IsFalse();
        await Assert.That(v.TryGetProperty("label", out _)).IsFalse();
        await Assert.That(v.TryGetProperty("cpaNm", out _)).IsFalse();
    }

    [Test]
    public async Task FocusVesselAsync_PassesContextAndReturnsJsResult()
    {
        var fake = new RecordingJsRef();
        fake.Returns["focusVessel"] = true;
        var sut = new MapAisJs(fake);

        bool result = await sut.FocusVesselAsync("vessels.urn:mrn:imo:mmsi:123");

        await Assert.That(fake.Calls[0].id).IsEqualTo("focusVessel");
        await Assert.That(fake.Calls[0].args[0]).IsEqualTo("vessels.urn:mrn:imo:mmsi:123");
        await Assert.That(result).IsTrue();
    }

    [Test]
    public async Task FocusVesselAsync_AfterDisposed_ReturnsFalseWithoutCall()
    {
        var fake = new RecordingJsRef();
        var sut = new MapAisJs(fake);
        sut.MarkDisposed();

        bool result = await sut.FocusVesselAsync("anything");

        await Assert.That(result).IsFalse();
        await Assert.That(fake.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task FocusVesselAsync_OnDisconnected_ReturnsFalse()
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var sut = new MapAisJs(fake);

        bool result = await sut.FocusVesselAsync("anything");

        await Assert.That(result).IsFalse();
    }
}

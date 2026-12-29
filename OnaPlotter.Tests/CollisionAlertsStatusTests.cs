using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the parse of the Collision Alerts status heartbeat
/// (<c>navigation.collisionAlerts.status</c>): a boolean
/// <c>evaluating</c> is required, unknown presets read as null and
/// unknown quiet reasons still read as quiet, and anything malformed reads as
/// not evaluating.
/// </summary>
public class CollisionAlertsStatusTests
{
    private static CollisionAlertsStatus Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return CollisionAlertsStatus.Parse(doc.RootElement, TestClock.FixedUtcNow);
    }

    [Test]
    public async Task Watching_Coastal_NotQuiet()
    {
        var s = Parse("""{"evaluating":true,"preset":"coastal","quiet":null}""");
        await Assert.That(s).IsEqualTo(new CollisionAlertsStatus(
            true, CollisionAlertsPreset.Coastal, CollisionAlertsQuiet.None, TestClock.FixedUtcNow));
    }

    [Test]
    [Arguments("paused", CollisionAlertsQuiet.Paused)]
    [Arguments("region", CollisionAlertsQuiet.Region)]
    [Arguments("moored", CollisionAlertsQuiet.Moored)]
    [Arguments("anchored", CollisionAlertsQuiet.Anchored)]
    [Arguments("asleep", CollisionAlertsQuiet.Other)]
    public async Task QuietReasons_Map(string wire, CollisionAlertsQuiet expected)
    {
        var s = Parse($$"""{"evaluating":true,"preset":"harbour","quiet":"{{wire}}"}""");
        await Assert.That(s.Quiet).IsEqualTo(expected);
        await Assert.That(s.Preset).IsEqualTo(CollisionAlertsPreset.Harbour);
    }

    [Test]
    public async Task Stopped_UnknownPreset_ParsesWithNullPreset()
    {
        var s = Parse("""{"evaluating":false,"preset":"lake"}""");
        await Assert.That(s.Evaluating).IsFalse();
        await Assert.That(s.Preset).IsNull();
        await Assert.That(s.Quiet).IsEqualTo(CollisionAlertsQuiet.None);
    }

    [Test]
    public async Task WordsThatAreNoText_ReadAsAbsent()
    {
        var s = Parse("""{"evaluating":true,"preset":"\ud800","quiet":"\ud800"}""");
        await Assert.That(s).IsEqualTo(new CollisionAlertsStatus(true, null, CollisionAlertsQuiet.None, TestClock.FixedUtcNow));
    }

    [Test]
    public async Task Offshore_Maps()
    {
        await Assert.That(Parse("""{"evaluating":true,"preset":"offshore"}""").Preset)
            .IsEqualTo(CollisionAlertsPreset.Offshore);
    }

    [Test]
    [Arguments("""{"preset":"coastal"}""")]
    [Arguments("""{"evaluating":1}""")]
    [Arguments("""{"evaluating":"true"}""")]
    [Arguments("null")]
    [Arguments("true")]
    public async Task Malformed_ReadsAsNotEvaluating(string json)
    {
        // Fail-open: a heartbeat that can't be read hands every target
        // back to the local CPA rule.
        await Assert.That(Parse(json)).IsEqualTo(CollisionAlertsStatus.NotEvaluating(TestClock.FixedUtcNow));
    }
}

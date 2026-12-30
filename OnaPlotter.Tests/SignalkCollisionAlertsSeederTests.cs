using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the Collision Alerts REST seeder: it reads the plugin's pause
/// flag from the v1 tree on every connect, ignores a missing plugin
/// quietly, never rolls back a live delta that arrived during the request,
/// and never seeds the status heartbeat.
/// </summary>
public class SignalkCollisionAlertsSeederTests
{
    private sealed record Rig(SignalkCollisionAlertsSeeder Seeder, NavigationData Data, List<string> Urls)
    {
        public int Changed { get; set; }
    }

    private static Rig Build(HttpStatusCode status, string body, NavigationData? data = null)
    {
        var urls = new List<string>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            urls.Add(req.RequestUri!.ToString());
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        });
        data ??= new NavigationData(TestClock.New());
        Rig? rig = null;
        var seeder = new SignalkCollisionAlertsSeeder(http, ApiTestHelpers.FixedBaseUrl(), data,
            NullLogger<SignalkCollisionAlertsSeeder>.Instance, () => rig!.Changed++);
        rig = new Rig(seeder, data, urls);
        return rig;
    }

    [Test]
    public async Task Paused_FromCanonicalLeaf_Seeded()
    {
        var r = Build(HttpStatusCode.OK, """
            {"paused":{"value":1,"$source":"collision-alerts","timestamp":"2025-01-01T11:00:00.000Z"},
             "status":{"value":{"evaluating":true,"preset":"coastal","quiet":"paused"}}}
            """);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Urls.Single())
            .IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v1/api/vessels/self/navigation/collisionAlerts");
        await Assert.That(r.Data.CollisionAlertsPaused).IsEqualTo(1);
        await Assert.That(r.Changed).IsEqualTo(1);
        // A tree value says nothing about whether the plugin still runs.
        await Assert.That(r.Data.CollisionAlertsStatus).IsNull();
    }

    [Test]
    public async Task Paused_BareLeaf_Seeded()
    {
        var r = Build(HttpStatusCode.OK, """{"paused":0}""");
        await r.Seeder.SeedAsync(CancellationToken.None);
        await Assert.That(r.Data.CollisionAlertsPaused).IsEqualTo(0);
    }

    [Test]
    public async Task EveryConnect_CorrectsTheFlag()
    {
        // The flag changed while this plotter was away.
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.collisionAlerts.paused", 0.0);
        var r = Build(HttpStatusCode.OK, """{"paused":{"value":1}}""", data);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Data.CollisionAlertsPaused).IsEqualTo(1);
        await Assert.That(r.Changed).IsEqualTo(1);
    }

    [Test]
    public async Task SameValue_NoChangeEvent()
    {
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.collisionAlerts.paused", 1.0);
        var r = Build(HttpStatusCode.OK, """{"paused":{"value":1}}""", data);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Changed).IsEqualTo(0);
    }

    [Test]
    public async Task LiveDeltaDuringTheRequest_Wins()
    {
        // A delta that lands while the GET is in flight is newer than the
        // response; the seed must not roll it back.
        var data = new NavigationData(TestClock.New());
        var http = ApiTestHelpers.MockClient(_ =>
        {
            data.Apply("navigation.collisionAlerts.paused", 0.0);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"paused":1}""") };
        });
        var seeder = new SignalkCollisionAlertsSeeder(http, ApiTestHelpers.FixedBaseUrl(), data,
            NullLogger<SignalkCollisionAlertsSeeder>.Instance, () => { });

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.CollisionAlertsPaused).IsEqualTo(0);
    }

    [Test]
    public async Task AnAnswerOfTheLastConnection_IsDropped()
    {
        var data = new NavigationData(TestClock.New());
        var http = ApiTestHelpers.MockClient(_ =>
        {
            data.EndConnection();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"paused":1}""") };
        });
        var seeder = new SignalkCollisionAlertsSeeder(http, ApiTestHelpers.FixedBaseUrl(), data,
            NullLogger<SignalkCollisionAlertsSeeder>.Instance, () => { });

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.CollisionAlertsPaused).IsNull();
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound, "{}")]
    [Arguments(HttpStatusCode.OK, "{}")]
    [Arguments(HttpStatusCode.OK, """{"paused":{"value":"yes"}}""")]
    [Arguments(HttpStatusCode.OK, """{"paused":{"value":null}}""")]
    [Arguments(HttpStatusCode.OK, "[]")]
    [Arguments(HttpStatusCode.OK, "not json")]
    public async Task NoPluginOrMalformed_LeavesFlagUnset(HttpStatusCode status, string body)
    {
        var r = Build(status, body);
        await r.Seeder.SeedAsync(CancellationToken.None);
        await Assert.That(r.Data.CollisionAlertsPaused).IsNull();
        await Assert.That(r.Changed).IsEqualTo(0);
    }

    [Test]
    public async Task Cancelled_DoesNotThrow()
    {
        var r = Build(HttpStatusCode.OK, """{"paused":1}""");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await r.Seeder.SeedAsync(cts.Token);

        await Assert.That(r.Data.CollisionAlertsPaused).IsNull();
    }
    // --- proof the plugin is on the server ------------------------------

    [Test]
    public async Task PausedLeafFromThePlugin_ProvesItIsThere()
    {
        var r = Build(HttpStatusCode.OK, """{"paused":{"value":0,"$source":"collision-alerts"}}""");
        await r.Seeder.SeedAsync(CancellationToken.None);
        await Assert.That(r.Data.CollisionAlertsSeen).IsTrue();
        await Assert.That(r.Changed).IsEqualTo(1);
    }

    [Test]
    [Arguments("""{"paused":{"value":0,"$source":"derived-data"}}""")]
    [Arguments("""{"paused":{"value":0}}""")]
    [Arguments("""{"paused":0}""")]
    [Arguments("""{"paused":{"value":0,"$source":7}}""")]
    public async Task PausedLeafFromAnyoneElse_ProvesNothing(string body)
    {
        var r = Build(HttpStatusCode.OK, body);
        await r.Seeder.SeedAsync(CancellationToken.None);
        await Assert.That(r.Data.CollisionAlertsPaused).IsEqualTo(0);
        await Assert.That(r.Data.CollisionAlertsSeen).IsFalse();
    }

    [Test]
    public async Task AlreadyKnownValue_StillProvesThePlugin()
    {
        // Same flag as held, so no value change, but the plugin's $source is
        // news on this connection.
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.collisionAlerts.paused", 0.0);
        var r = Build(HttpStatusCode.OK, """{"paused":{"value":0,"$source":"collision-alerts"}}""", data);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Data.CollisionAlertsSeen).IsTrue();
        await Assert.That(r.Changed).IsEqualTo(1);
    }
}

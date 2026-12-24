using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the design.draft REST seeder's parsing across the three
/// response shapes signalk-server has emitted in the wild
/// (canonical {value: {current, maximum}}, sibling-leaves shape,
/// bare scalars). The seeder lives outside SignalkClient so it is
/// testable in isolation without spinning up the full WebSocket
/// lifecycle.
/// </summary>
public class SignalkDraftSeederTests
{
    private static (SignalkDraftSeeder seeder, NavigationData data, int onChangedCalls)
        Build(HttpStatusCode status, string body)
    {
        var http = ApiTestHelpers.JsonClient(_ => body, status);
        var data = new NavigationData();
        int calls = 0;
        var seeder = new SignalkDraftSeeder(
            http, new FakeBaseUrl(), data,
            NullLogger<SignalkDraftSeeder>.Instance,
            onDataChanged: () => calls++);
        return (seeder, data, calls);
    }

    [Test]
    // signalk-server's shape
    [Arguments("""{"meta":{},"value":{"current":1.5,"maximum":2.0},"timestamp":"..."}""", 1.5)]
    [Arguments("""{"value":{"maximum":2.0}}""", 2.0)] // some servers send only the maximum
    // the leaves at the root, without the value envelope
    [Arguments("""{"current":{"value":1.2,"timestamp":"..."},"maximum":{"value":1.8,"timestamp":"..."}}""", 1.2)]
    public async Task SeedAsync_ReadsTheDraft(string body, double draft)
    {
        var (seeder, data, _) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.DraftFromSignalK).IsEqualTo(draft);
    }

    [Test]
    public async Task SeedAsync_404_LeavesDraftUntouched()
    {
        // No design data on server - silent no-op at Debug level.
        var (seeder, data, _) = Build(HttpStatusCode.NotFound, "");
        await seeder.SeedAsync(CancellationToken.None);
        await Assert.That(data.DraftFromSignalK).IsNull();
    }

    [Test]
    public async Task SeedAsync_NonObjectBody_LeavesDraftUntouched()
    {
        // Defensive: a server returning an array or a bare number
        // shouldn't crash; the seeder bails on non-object.
        var (seeder, data, _) = Build(HttpStatusCode.OK, "[1,2,3]");
        await seeder.SeedAsync(CancellationToken.None);
        await Assert.That(data.DraftFromSignalK).IsNull();
    }

    [Test]
    [Arguments("""{"value":1.5,"timestamp":"x"}""", 1.5)]
    [Arguments("3.14", 3.14)]
    public async Task UnwrapValue_ReadsAnEnvelopeOrABareScalar(string json, double expected)
    {
        var doc = System.Text.Json.JsonDocument.Parse(json);
        var unwrapped = SignalkDraftSeeder.UnwrapValue(doc.RootElement);
        await Assert.That(unwrapped.GetDouble()).IsEqualTo(expected);
    }

    [Test]
    public async Task SeedAsync_MalformedBody_LogsWarningLeavesDraftUntouched()
    {
        // A proxy error page served with 200 must not crash the seed;
        // it is logged through the injected logger so a misconfigured
        // reverse proxy shows up in diagnostics.
        var data = new NavigationData();
        var logger = new RecordingLogger<SignalkDraftSeeder>();
        var seeder = new SignalkDraftSeeder(
            ApiTestHelpers.JsonClient(_ => "<html>bad gateway</html>"),
            new FakeBaseUrl(), data, logger, onDataChanged: () => { });

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.DraftFromSignalK).IsNull();
        await Assert.That(logger.Entries.Any(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("design/draft"))).IsTrue();
    }
}

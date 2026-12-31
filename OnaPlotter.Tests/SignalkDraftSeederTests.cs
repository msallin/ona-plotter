using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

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
    private static (SignalkDraftSeeder seeder, NavigationData data)
        Build(HttpStatusCode status, string body, Action? onDataChanged = null)
    {
        var http = ApiTestHelpers.JsonClient(_ => body, status);
        var data = new NavigationData(TestClock.New());
        var seeder = new SignalkDraftSeeder(
            http, new FakeBaseUrl(), data,
            NullLogger<SignalkDraftSeeder>.Instance,
            onDataChanged ?? (() => { }));
        return (seeder, data);
    }

    [Test]
    // signalk-server's shape
    [Arguments("""{"meta":{},"value":{"current":1.5,"maximum":2.0},"timestamp":"..."}""", 1.5)]
    [Arguments("""{"value":{"current":1.5}}""", 1.5)]
    [Arguments("""{"value":{"maximum":2.0}}""", 2.0)] // some servers send only the maximum
    [Arguments("""{"value":{"current":"1.2","maximum":2.0}}""", 2.0)] // a current draft that is no number
    // the leaves at the root, without the value envelope
    [Arguments("""{"current":{"value":1.2,"timestamp":"..."},"maximum":{"value":1.8,"timestamp":"..."}}""", 1.2)]
    public async Task SeedAsync_ReadsTheDraft(string body, double draft)
    {
        var (seeder, data) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.DraftFromSignalK).IsEqualTo(draft);
    }

    [Test]
    public async Task SeedAsync_KeepsTheMaximumForWhenTheCurrentDraftGoes()
    {
        var (seeder, data) = Build(HttpStatusCode.OK, """{"value":{"current":1.5,"maximum":2.0}}""");

        await seeder.SeedAsync(CancellationToken.None);
        data.Apply(SkPaths.Design.DraftCurrent, default);

        await Assert.That(data.DraftFromSignalK).IsEqualTo(2.0);
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound, "")] // no design data on the server
    [Arguments(HttpStatusCode.OK, "[1,2,3]")] // not an object
    public async Task SeedAsync_NothingUsable_LeavesDraftUntouched(HttpStatusCode status, string body)
    {
        var (seeder, data) = Build(status, body);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(data.DraftFromSignalK).IsNull();
    }

    [Test]
    [Arguments("""{"value":{"current":1.5}}""", 1)]
    [Arguments("""{"value":{}}""", 0)]
    [Arguments("""{"value":{"current":"1.5"}}""", 0)] // no number
    public async Task SeedAsync_IsNews_OnlyWithADraft(string body, int news)
    {
        int calls = 0;
        var (seeder, _) = Build(HttpStatusCode.OK, body, () => calls++);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(calls).IsEqualTo(news);
    }

    [Test]
    public async Task SeedAsync_MalformedBody_LogsWarningLeavesDraftUntouched()
    {
        // A proxy error page served with 200 must not crash the seed;
        // it is logged through the injected logger so a misconfigured
        // reverse proxy shows up in diagnostics.
        var data = new NavigationData(TestClock.New());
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

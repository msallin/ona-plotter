using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the /signalk/v1/api/self REST seeder's parsing across the
/// shapes signalk-server emits in the wild (JSON-quoted URN, raw URN,
/// 404 on misconfigured installs). The seeder is best-effort: a
/// missing endpoint must NOT throw or invoke the callback so the
/// receive loop can keep going on servers that don't expose it.
/// </summary>
public class SignalkSelfContextSeederTests
{
    private static (SignalkSelfContextSeeder seeder, List<string?> calls)
        Build(HttpStatusCode status, string body)
    {
        var calls = new List<string?>();
        var seeder = new SignalkSelfContextSeeder(
            ApiTestHelpers.JsonClient(_ => body, status),
            new FakeBaseUrl(),
            NullLogger<SignalkSelfContextSeeder>.Instance,
            setSelfContext: raw => calls.Add(raw));
        return (seeder, calls);
    }

    [Test]
    // the JSON string signalk-server sends
    [Arguments("\"vessels.urn:mrn:imo:mmsi:261006533\"", "vessels.urn:mrn:imo:mmsi:261006533")]
    // some installs send it without quotes
    [Arguments("urn:mrn:imo:mmsi:261006533", "urn:mrn:imo:mmsi:261006533")]
    public async Task SeedAsync_HandsOnTheUrn(string body, string urn)
    {
        var (seeder, calls) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(calls).HasSingleItem();
        await Assert.That(calls[0]).IsEqualTo(urn);
    }

    [Test]
    public async Task SeedAsync_404_DoesNotInvokeCallback()
    {
        // No /v1/api/self endpoint - silent at Debug level, callback
        // stays untouched so SignalkClient's existing self-resolution
        // paths (hello message, vessels.* delta) remain authoritative.
        var (seeder, calls) = Build(HttpStatusCode.NotFound, "");

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("")]
    [Arguments("  \"\"  ")] // spaces and quotes only
    public async Task SeedAsync_BlankBody_DoesNotInvokeCallback(string body)
    {
        var (seeder, calls) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(calls).IsEmpty();
    }

    [Test]
    public async Task SeedAsync_AlreadyCanceled_SwallowsCancellation()
    {
        // OperationCanceledException must not surface from SeedAsync;
        // the receive loop's own CancellationToken is the only owner.
        // The seeder either short-circuits before reading the body or
        // races and sees it; the contract is that it never throws.
        var (seeder, calls) = Build(HttpStatusCode.OK, "\"urn:mrn:imo:mmsi:1\"");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await seeder.SeedAsync(cts.Token);

        // calls list is observable end-state regardless of whether
        // cancellation hit before or after the body read; the test
        // exists to assert the absence of an unhandled exception.
        await Assert.That(calls.Count).IsLessThanOrEqualTo(1);
    }

    [Test]
    public async Task SeedAsync_TransportException_LogsButDoesNotThrow()
    {
        // A misconfigured server / dead network / TLS failure must not
        // crash the receive loop. ResourceHttp logs it at Warning
        // through the injected logger and the seed returns.
        var calls = new List<string?>();
        var logger = new RecordingLogger<SignalkSelfContextSeeder>();
        var seeder = new SignalkSelfContextSeeder(
            ApiTestHelpers.MockClient(_ => throw new HttpRequestException("boom")),
            new FakeBaseUrl(),
            logger,
            setSelfContext: raw => calls.Add(raw));

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(calls).IsEmpty();
        await Assert.That(logger.Entries.Any(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("/signalk/v1/api/self"))).IsTrue();
    }
}

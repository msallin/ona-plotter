using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the /signalk/v1/api/vessels REST seeder's tree-walk parsing
/// across the leaf shapes signalk-server emits ({value, timestamp}
/// envelope vs bare scalar) and the static-data subset
/// AisVessel.Apply understands (name / mmsi / callsign / ship type /
/// position). The seeder is best-effort: a 404 or malformed body
/// must NOT throw - vessel names just trickle in via deltas instead.
/// </summary>
public class SignalkVesselNamesSeederTests
{
    private sealed class FakeBaseUrl : ISignalKBaseUrl
    {
        public string BaseUrl => "http://test.local";
        public Uri StreamUri(string subscribe = "none") => new("ws://test.local");
        public event Action? OnBaseUrlChanged { add { } remove { } }
        public string Combine(string path) => BaseUrl + path;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        private readonly Exception? _throw;

        public StubHandler(HttpStatusCode status, string body) { _status = status; _body = body; _throw = null; }
        public StubHandler(Exception toThrow) { _status = HttpStatusCode.OK; _body = ""; _throw = toThrow; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_throw is not null) throw _throw;
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body),
            });
        }
    }

    private static (SignalkVesselNamesSeeder seeder, AisStore ais) Build(HttpStatusCode status, string body)
        => Build(status, body, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(TestClock.FixedUtcNow)));

    private static (SignalkVesselNamesSeeder seeder, AisStore ais) Build(
        HttpStatusCode status, string body, TimeProvider clock)
    {
        var ais = new AisStore(clock);
        var seeder = new SignalkVesselNamesSeeder(
            new HttpClient(new StubHandler(status, body)),
            new FakeBaseUrl(),
            ais,
            NullLogger<SignalkVesselNamesSeeder>.Instance);
        return (seeder, ais);
    }

    [Test]
    public async Task SeedAsync_WrappedLeavesWithPosition_PopulatesNameAndCallsign()
    {
        // signalk-server canonical leaf shape: {value, timestamp}.
        // Position included so GetVessels() returns the vessel
        // (the snapshot filters out positionless entries).
        const string body = """
        {
          "urn:mrn:imo:mmsi:111111111": {
            "name": {"value":"Alpha","timestamp":"x"},
            "mmsi": {"value":"111111111","timestamp":"x"},
            "communication": {"callsignVhf": {"value":"ALPHA1","timestamp":"x"}},
            "navigation": {"position": {"value":{"latitude":50.0,"longitude":1.0},"timestamp":"2025-01-01T11:59:00.000Z"}}
          },
          "urn:mrn:imo:mmsi:222222222": {
            "name": {"value":"Bravo","timestamp":"x"},
            "navigation": {"position": {"value":{"latitude":51.0,"longitude":2.0},"timestamp":"2025-01-01T11:59:00.000Z"}}
          }
        }
        """;
        var (seeder, ais) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        var vessels = ais.GetVessels();
        var alpha = vessels.FirstOrDefault(v => v.Context.EndsWith("111111111"));
        var bravo = vessels.FirstOrDefault(v => v.Context.EndsWith("222222222"));
        await Assert.That(alpha).IsNotNull();
        await Assert.That(alpha!.Name).IsEqualTo("Alpha");
        await Assert.That(alpha.Callsign).IsEqualTo("ALPHA1");
        await Assert.That(bravo).IsNotNull();
        await Assert.That(bravo!.Name).IsEqualTo("Bravo");
    }

    [Test]
    public async Task SeedAsync_APositionStampedBeforeTheServersClockWasSetBack_IsNoNewFix()
    {
        const string body = """
        {"urn:mrn:imo:mmsi:111111111": {"navigation": {"position":
            {"value":{"latitude":50.2,"longitude":1.0},"timestamp":"2025-01-01T11:59:00.000Z"}}}}
        """;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var (seeder, ais) = Build(HttpStatusCode.OK, body, clock);
        using var fix = System.Text.Json.JsonDocument.Parse("""{"latitude":50.1,"longitude":1.0}""");
        var heard = TestClock.FixedUtcNow.AddMinutes(-2);
        ais.Apply("vessels.urn:mrn:imo:mmsi:111111111", "navigation.position", fix.RootElement, heard);
        ais.ObserveServerTime(TestClock.FixedUtcNow.AddMinutes(-20));
        clock.Advance(ServerTime.ReplayTime);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(ais.GetVessels().Single().PositionUpdatedUtc).IsEqualTo(heard);
        await Assert.That(ais.GetVessels().Single().Latitude).IsEqualTo(50.1);
    }

    [Test]
    public async Task SeedAsync_BareLeaves_SeedIdentityButNotPosition()
    {
        // Some servers emit bare scalars (no {value, timestamp}
        // envelope). The name still lands, but an undated position has no
        // knowable age, so it is left to the live deltas.
        const string body = """
        {
          "urn:mrn:imo:mmsi:333333333": {
            "name": "Charlie",
            "mmsi": "333333333",
            "navigation": {"position": {"latitude":52.0,"longitude":3.0}}
          }
        }
        """;
        var (seeder, ais) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(ais.GetVessels()).IsEmpty();
        var pos = System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 52.0, longitude = 3.0 });
        ais.Apply("vessels.urn:mrn:imo:mmsi:333333333", "navigation.position", pos);
        var v = ais.GetVessels().Single();
        await Assert.That(v.Name).IsEqualTo("Charlie");
        await Assert.That(v.LastAisSeen).IsEqualTo(TestClock.FixedUtcNow);
    }

    [Test]
    public async Task SeedAsync_FixAgesFromItsTimestamp_NotFromTheFetch()
    {
        // Target last heard 6 min ago: the seeded fix keeps that age, so
        // the dead reckoning and the stale gate (no CPA past 210 s) see
        // a 6 min old fix instead of a fresh one.
        const string body = """
        {
          "urn:mrn:imo:mmsi:555555555": {
            "name": {"value":"Echo","timestamp":"2025-01-01T11:54:00.000Z"},
            "navigation": {"position": {"value":{"latitude":47.0,"longitude":8.0},"timestamp":"2025-01-01T11:54:00.000Z"}}
          }
        }
        """;
        var (seeder, ais) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        var v = ais.GetVessels().Single();
        var sixMinutesAgo = TestClock.FixedUtcNow.AddMinutes(-6);
        await Assert.That(v.LastAisSeen).IsEqualTo(sixMinutesAgo);
        await Assert.That(v.PositionUpdatedUtc).IsEqualTo(sixMinutesAgo);
    }

    [Test]
    public async Task SeedAsync_FixPastRemoveWindow_IsNotResurrected()
    {
        // The server keeps a target in its tree long after its
        // transponder went quiet. 15 min > the 10 min remove window: the
        // re-seed must not bring the pruned target back.
        const string body = """
        {
          "urn:mrn:imo:mmsi:666666666": {
            "name": {"value":"Foxtrot","timestamp":"2025-01-01T11:45:00.000Z"},
            "navigation": {"position": {"value":{"latitude":47.0,"longitude":8.0},"timestamp":"2025-01-01T11:45:00.000Z"}}
          }
        }
        """;
        var (seeder, ais) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(ais.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SeedAsync_OlderFixThanLive_DoesNotMoveTheTarget()
    {
        // A live delta lands while the REST fetch is in flight; the
        // snapshot's older fix must not drag the target back.
        const string body = """
        {
          "urn:mrn:imo:mmsi:777777777": {
            "navigation": {"position": {"value":{"latitude":47.0,"longitude":8.0},"timestamp":"2025-01-01T11:59:00.000Z"}}
          }
        }
        """;
        var (seeder, ais) = Build(HttpStatusCode.OK, body);
        var live = System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 47.01, longitude = 8.01 });
        ais.Apply("vessels.urn:mrn:imo:mmsi:777777777", "navigation.position", live,
            TestClock.FixedUtcNow.AddSeconds(-5));

        await seeder.SeedAsync(CancellationToken.None);

        var v = ais.GetVessels().Single();
        await Assert.That(v.Latitude).IsEqualTo(47.01);
        await Assert.That(v.PositionUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(-5));
    }

    [Test]
    public async Task SeedAsync_ServerClockSlow_AgesFromTheHelloOffset()
    {
        // Pi without RTC, 15 min slow. The hello told the store so; a
        // fix stamped 11:44 server time is 1 min old, not 16.
        const string body = """
        {
          "urn:mrn:imo:mmsi:888888888": {
            "navigation": {"position": {"value":{"latitude":47.0,"longitude":8.0},"timestamp":"2025-01-01T11:44:00.000Z"}}
          }
        }
        """;
        var (seeder, ais) = Build(HttpStatusCode.OK, body);
        ais.ObserveServerTime(TestClock.FixedUtcNow.AddMinutes(-15));

        await seeder.SeedAsync(CancellationToken.None);

        var v = ais.GetVessels().Single();
        await Assert.That(v.LastAisSeen).IsEqualTo(TestClock.FixedUtcNow.AddMinutes(-1));
    }

    [Test]
    public async Task SeedAsync_PrefixedKey_NotDoubledUp()
    {
        // Defensive: if the server already prefixes keys with
        // "vessels.", we must NOT double the prefix - the resulting
        // context must match what the delta stream emits so a later
        // delta merges with the seeded vessel rather than creating a
        // second one.
        const string body = """
        {
          "vessels.urn:mrn:imo:mmsi:444444444": {
            "name": {"value":"Delta"},
            "navigation": {"position": {"value":{"latitude":53.0,"longitude":4.0},"timestamp":"2025-01-01T11:59:00.000Z"}}
          }
        }
        """;
        var (seeder, ais) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        var v = ais.GetVessels().Single();
        await Assert.That(v.Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:444444444");
    }

    [Test]
    public async Task SeedAsync_404_DoesNotPopulateAis()
    {
        // Server without the v1 vessels REST endpoint: silent no-op.
        var (seeder, ais) = Build(HttpStatusCode.NotFound, "");
        await seeder.SeedAsync(CancellationToken.None);
        await Assert.That(ais.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SeedAsync_NonObjectRoot_DoesNotPopulateAis()
    {
        // Defensive: a server returning an array shouldn't crash the
        // walk; the seeder bails on non-object root.
        var (seeder, ais) = Build(HttpStatusCode.OK, "[1,2,3]");
        await seeder.SeedAsync(CancellationToken.None);
        await Assert.That(ais.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SeedAsync_MalformedJson_DoesNotThrow()
    {
        // JsonException must not surface from SeedAsync; ResourceHttp
        // turns it into a failed result so the receive loop keeps going.
        var (seeder, ais) = Build(HttpStatusCode.OK, "{ this is not json");
        await seeder.SeedAsync(CancellationToken.None);
        await Assert.That(ais.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SeedAsync_TransportException_LogsButDoesNotThrow()
    {
        // Network failure / TLS error must not crash the receive loop.
        var ais = new AisStore();
        var logger = new RecordingLogger<SignalkVesselNamesSeeder>();
        var seeder = new SignalkVesselNamesSeeder(
            new HttpClient(new StubHandler(new HttpRequestException("boom"))),
            new FakeBaseUrl(),
            ais,
            logger);

        await seeder.SeedAsync(CancellationToken.None);
        await Assert.That(ais.Count).IsEqualTo(0);
        await Assert.That(logger.Entries.Any(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("/signalk/v1/api/vessels"))).IsTrue();
    }
}

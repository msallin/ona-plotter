using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;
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
public class SignalkVesselsSeederTests
{
    private static (SignalkVesselsSeeder seeder, AisStore ais) Build(HttpStatusCode status, string body)
        => Build(status, body, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(TestClock.FixedUtcNow)));

    private static (SignalkVesselsSeeder seeder, AisStore ais) Build(
        HttpStatusCode status, string body, TimeProvider clock)
    {
        var ais = TestAis.Store(clock, new FakeSettings { AisRemoveMinutes = 10 });
        var seeder = new SignalkVesselsSeeder(
            ApiTestHelpers.JsonClient(_ => body, status),
            new FakeBaseUrl(),
            ais,
            NullLogger<SignalkVesselsSeeder>.Instance);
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
        await Assert.That(alpha.Mmsi).IsEqualTo("111111111");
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
    public async Task SeedAsync_AContextWithoutTheMmsi_TakesItFromTheTree()
    {
        const string body = """
        {"urn:mrn:signalk:uuid:c0d79334": {
            "mmsi": "972000001",
            "navigation": {"position": {"value":{"latitude":50.0,"longitude":1.0},"timestamp":"2025-01-01T11:59:00.000Z"}}}}
        """;
        var (seeder, ais) = Build(HttpStatusCode.OK, body);

        await seeder.SeedAsync(CancellationToken.None);

        var beacon = ais.GetVessels().Single();
        await Assert.That(beacon.Mmsi).IsEqualTo("972000001");
        await Assert.That(beacon.IsDistressBeacon).IsTrue();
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
    [Arguments(HttpStatusCode.NotFound, "")]            // a server without the v1 vessels
    [Arguments(HttpStatusCode.OK, "[1,2,3]")]
    [Arguments(HttpStatusCode.OK, "{ this is not json")] // broken JSON must not stop the receive loop
    public async Task SeedAsync_AnswerWithoutVessels_LeavesAisEmpty(HttpStatusCode status, string body)
    {
        var (seeder, ais) = Build(status, body);
        await seeder.SeedAsync(CancellationToken.None);
        await Assert.That(ais.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SeedAsync_TransportException_LogsButDoesNotThrow()
    {
        // Network failure / TLS error must not crash the receive loop.
        var ais = TestAis.Store();
        var logger = new RecordingLogger<SignalkVesselsSeeder>();
        var seeder = new SignalkVesselsSeeder(
            ApiTestHelpers.MockClient(_ => throw new HttpRequestException("boom")),
            new FakeBaseUrl(),
            ais,
            logger);

        await seeder.SeedAsync(CancellationToken.None);
        await Assert.That(ais.Count).IsEqualTo(0);
        await Assert.That(logger.Entries.Any(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("/signalk/v1/api/vessels"))).IsTrue();
    }

    private const string At = "\"timestamp\":\"2025-01-01T11:59:00Z\"";

    [Test]
    // One without the text a server should send, beside a position.
    [Arguments("""{"name":{"value":42},"navigation":{"position":POS}}""", null)]
    [Arguments("""{"\ud800":1,"navigation":{"position":POS}}""", null)]
    [Arguments("""{"communication":"VHF","design":"steel","navigation":{"position":POS}}""", null)]
    [Arguments("""{"design":{"length":12},"navigation":{"position":POS}}""", null)]
    [Arguments("""{"design":{"aisShipType":{"value":null}},"navigation":{"position":POS}}""", null)]
    [Arguments("""{"design":{"aisShipType":{"value":{"id":36,"name":"Sailing"}}},"navigation":{"position":POS}}""", "Sailing")]
    [Arguments("""{"design":{"aisShipType":"Sailing"},"navigation":{"position":POS}}""", "Sailing")]
    public async Task ATarget_IsSeededWithoutWhatCannotBeRead(string vessel, string? shipType)
    {
        string position = $$$"""{"value":{"latitude":50.0,"longitude":1.0},{{{At}}}}""";
        var (seeder, ais) = Build(HttpStatusCode.OK,
            $$"""{"urn:mrn:imo:mmsi:111111111":{{vessel.Replace("POS", position)}}}""");

        await seeder.SeedAsync(CancellationToken.None);

        var v = ais.GetVessels().Single();
        await Assert.That((v.Latitude, v.Name, v.Callsign, v.ShipType)).IsEqualTo((50.0, (string?)null, (string?)null, shipType));
    }

    [Test]
    [Arguments("42")]
    [Arguments("{}")]
    [Arguments("""{"navigation":"moored"}""")]
    [Arguments("""{"navigation":{"position":{"value":"here","timestamp":"2025-01-01T11:59:00Z"}}}""")]
    [Arguments("""{"navigation":{"position":{"value":{"latitude":50.0,"longitude":1.0}}}}""")] // of unknown age
    public async Task ATarget_WithNothingToRead_IsLeftOut_AndTheNextOneSeeded(string vessel)
    {
        var (seeder, ais) = Build(HttpStatusCode.OK, $$$"""
            {"\ud800":{},"urn:mrn:imo:mmsi:111111111":{{{vessel}}},
             "urn:mrn:imo:mmsi:222222222":{"name":{"value":"Bravo",{{{At}}} } } }
            """);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(ais.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("11:59:00", "11:00:00")]
    [Arguments("11:00:00", "11:59:00")]
    public async Task ATarget_IsAsYoungAsItsNewestValue(string name, string callsign)
    {
        var (seeder, ais) = Build(HttpStatusCode.OK, $$$"""
            {"urn:mrn:imo:mmsi:111111111":{
              "name":{"value":"Alpha","timestamp":"2025-01-01T{{{name}}}Z"},
              "communication":{"callsignVhf":{"value":"ALPHA1","timestamp":"2025-01-01T{{{callsign}}}Z"} } } }
            """);

        await seeder.SeedAsync(CancellationToken.None);

        await Assert.That(ais.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("sar")]
    [Arguments("vessels")]
    public async Task ATreeThatNamesATarget_SaysSo_WhicheverItIs(string root)
    {
        const string mmsi = "urn:mrn:imo:mmsi:972611234";
        var ais = TestAis.Store();
        ais.Apply("vessels." + mmsi, "sensors.ais.class", "A");
        var seeder = new SignalkVesselsSeeder(
            ApiTestHelpers.JsonClient(req => req.RequestUri!.AbsolutePath.EndsWith("/" + root, StringComparison.Ordinal)
                ? $$$"""{"{{{mmsi}}}":{"name":{"value":"MOB 1",{{{At}}} } } }"""
                : "{}"),
            new FakeBaseUrl(), ais, NullLogger<SignalkVesselsSeeder>.Instance);

        await Assert.That(await seeder.SeedAsync(CancellationToken.None)).IsTrue();
        await Assert.That(await seeder.SeedAsync(CancellationToken.None)).IsFalse();
    }

    [Test]
    public async Task SeedAsync_ConnectionEndedDuringTheRequest_LeavesTheTargetsAlone()
    {
        using var cts = new CancellationTokenSource();
        var ais = TestAis.Store();
        var seeder = new SignalkVesselsSeeder(
            ApiTestHelpers.JsonClient(_ =>
            {
                cts.Cancel();
                return $$$"""{"urn:mrn:imo:mmsi:111111111":{"name":{"value":"Alpha",{{{At}}} } } }""";
            }),
            new FakeBaseUrl(), ais, NullLogger<SignalkVesselsSeeder>.Instance);

        await Assert.That(await seeder.SeedAsync(cts.Token)).IsNull();
        await Assert.That(ais.Count).IsEqualTo(0);
    }
}

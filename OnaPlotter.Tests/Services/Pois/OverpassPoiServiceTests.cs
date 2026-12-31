using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Pois;

namespace OnaPlotter.Tests.Services.Pois;

/// <summary>
/// HTTP-tolerance pin for <see cref="OverpassPoiService"/>: every
/// transient failure path collapses to null (the
/// <see cref="IMarinePoiService"/> contract). No throws into the
/// controller, no toast spam, no half-rendered overlays.
/// </summary>
public class OverpassPoiServiceTests
{
    private static IReadOnlySet<MarinePoiCategory> Cat(params MarinePoiCategory[] cats)
        => new HashSet<MarinePoiCategory>(cats);

    private static OverpassPoiService NewService(HttpMessageHandler handler, TimeProvider? time = null)
    {
        return new OverpassPoiService(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            NullLogger<OverpassPoiService>.Instance,
            time ?? TestClock.New(),
            // Endpoint not actually contacted - the handler short-circuits.
            endpoint: "http://test.local/interpreter");
    }

    [Test]
    public async Task EmptyCategories_NoHttpCall()
    {
        // Caller passes nothing to fetch: the service must short-
        // circuit before allocating an HTTP request.
        var svc = NewService(new ThrowingHandler());
        var pois = await svc.FetchAsync(40, -75, 41, -74, Cat());
        // All there is to find, so that nothing is asked again.
        await Assert.That((pois!.Pois.Count, pois.Complete)).IsEqualTo((0, true));
    }

    [Test]
    [Arguments("network")]
    [Arguments("status")] // 429 is the usual failure of the public instance
    [Arguments("malformed")]
    [Arguments("no elements")]
    [Arguments("null")]
    [Arguments("empty")]
    public async Task AFailedRequest_ReturnsNull(string failure)
    {
        // Null, not an exception: the controller falls back to the cache.
        HttpMessageHandler handler = failure switch
        {
            "network" => new ThrowingHandler(),
            "status" => new StatusHandler(HttpStatusCode.TooManyRequests, "rate limited"),
            "no elements" => new StatusHandler(HttpStatusCode.OK, "{}"),
            "null" => new StatusHandler(HttpStatusCode.OK, "null"),
            "empty" => new StatusHandler(HttpStatusCode.OK, ""),
            _ => new StatusHandler(HttpStatusCode.OK, "not json {{{"),
        };

        var pois = await NewService(handler).FetchAsync(40, -75, 41, -74, Cat(MarinePoiCategory.Marina));

        await Assert.That(pois).IsNull();
    }

    [Test]
    public async Task ValidPayload_ParsesAndReturnsPois()
    {
        // Realistic Overpass response shape: top-level elements
        // array with a node + a way+center. Both should survive the
        // round-trip.
        const string body = """
            {
              "version": 0.6,
              "generator": "Overpass API",
              "elements": [
                {
                  "type": "node",
                  "id": 100,
                  "lat": 40.5,
                  "lon": -73.5,
                  "tags": { "leisure": "marina", "name": "Test Marina" }
                },
                {
                  "type": "way",
                  "id": 200,
                  "center": { "lat": 41.0, "lon": -73.0 },
                  "tags": { "amenity": "fuel", "boat": "yes" }
                }
              ]
            }
            """;
        var svc = NewService(new StatusHandler(HttpStatusCode.OK, body));
        var pois = await svc.FetchAsync(40, -75, 41, -74,
            Cat(MarinePoiCategory.Marina, MarinePoiCategory.Fuel));
        await Assert.That(pois!.Complete).IsTrue();
        await Assert.That(pois.Pois.Count).IsEqualTo(2);
        await Assert.That(pois.Pois[0].Id).IsEqualTo("n100");
        await Assert.That(pois.Pois[0].Categories).IsEquivalentTo([MarinePoiCategory.Marina]);
        await Assert.That(pois.Pois[0].Name).IsEqualTo("Test Marina");
        await Assert.That(pois.Pois[1].Id).IsEqualTo("w200");
        await Assert.That(pois.Pois[1].Categories).IsEquivalentTo([MarinePoiCategory.Fuel]);
    }

    [Test]
    public async Task AnAnswerWithACharsetNobodyKnows_IsReadAsTheUtf8ItIs()
    {
        // A proxy's header must not throw into the controller.
        var content = new ByteArrayContent(
            """{"elements":[{"type":"node","id":1,"lat":40.5,"lon":-74.5,"tags":{"leisure":"marina"}}]}"""u8.ToArray());
        content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=nobody-knows");
        var held = new HeldHandler();
        var fetch = NewService(held).FetchAsync(40, -75, 41, -74, Cat(MarinePoiCategory.Marina));
        held.Answer(content);

        await Assert.That((await fetch.WaitAsync(Bound))!.Pois.Count).IsEqualTo(1);
    }

    [Test]
    public async Task EmptyElements_ReturnsEmpty()
    {
        // Server says "nothing in this bbox". Not an error; just no
        // services here.
        var svc = NewService(new StatusHandler(HttpStatusCode.OK,
            "{\"version\":0.6,\"elements\":[]}"));
        var pois = await svc.FetchAsync(40, -75, 41, -74, Cat(MarinePoiCategory.Marina));
        await Assert.That(pois!.Pois).IsEmpty();
    }

    [Test]
    public async Task TheQuery_IsSentAsTheFormFieldOverpassReads()
    {
        var held = new HeldHandler();
        var fetch = NewService(held).FetchAsync(40, -75, 41, -74, Cat(MarinePoiCategory.Marina));
        held.Answer("""{"elements":[],"remark":"a note of the server"}""");

        // A remark that tells of no error takes nothing from the answer.
        await Assert.That((await fetch.WaitAsync(Bound))!.Complete).IsTrue();
        await Assert.That(held.Sent).StartsWith("data=%5Bout%3Ajson%5D");
    }

    [Test]
    public async Task QueryThatRanOutOfTime_ReturnsWhatItFound_AsIncomplete()
    {
        // Overpass reports it in a 200 answer with what it had by then.
        var svc = NewService(new StatusHandler(HttpStatusCode.OK, """
            {"elements":[{"type":"node","id":1,"lat":40.5,"lon":-74.5,"tags":{"leisure":"marina"}}],"remark":"runtime error: Query timed out in \"query\" at line 1 after 26 seconds."}
            """));
        var pois = await svc.FetchAsync(40, -75, 41, -74, Cat(MarinePoiCategory.Marina));
        await Assert.That(pois!.Complete).IsFalse();
        await Assert.That(pois.Pois.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AnAnswerAfterTenSeconds_IsTaken()
    {
        var time = TestClock.New();
        var server = new HeldHandler();
        var fetch = NewService(server, time).FetchAsync(40, -75, 41, -74, Cat(MarinePoiCategory.Marina));

        time.Advance(TimeSpan.FromSeconds(10));
        server.Answer("""{"elements":[{"type":"node","id":1,"lat":40.5,"lon":-74.5,"tags":{"leisure":"marina"}}]}""");

        await Assert.That((await fetch.WaitAsync(Bound))!.Pois.Count).IsEqualTo(1);
    }

    [Test]
    public async Task NoAnswerWithinTheTimeLimit_ReturnsNull()
    {
        var time = TestClock.New();
        var fetch = NewService(new HeldHandler(), time).FetchAsync(40, -75, 41, -74, Cat(MarinePoiCategory.Marina));

        time.Advance(OverpassPoiService.CallTimeout - TimeSpan.FromSeconds(1));
        await Assert.That(fetch.IsCompleted).IsFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(await fetch.WaitAsync(Bound)).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ACancelByTheCaller_ReturnsNull(bool beforeTheCall)
    {
        // The helm panned on.
        using var cts = new CancellationTokenSource();
        if (beforeTheCall) cts.Cancel();
        var fetch = NewService(new HeldHandler()).FetchAsync(40, -75, 41, -74, Cat(MarinePoiCategory.Marina), cts.Token);

        cts.Cancel();

        await Assert.That(await fetch.WaitAsync(Bound)).IsNull();
    }

    /// <summary>Ends a wait that would never complete.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new HttpRequestException("network down");
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public StatusHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var resp = new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(resp);
        }
    }

    /// <summary>A server that answers when the test says so.</summary>
    private sealed class HeldHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _answer = new();

        public string? Sent { get; private set; }

        public void Answer(string body) => Answer(new StringContent(body));

        public void Answer(HttpContent content) => _answer.SetResult(new(HttpStatusCode.OK) { Content = content });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent = request.Content!.ReadAsStringAsync(ct).Result;
            return _answer.Task.WaitAsync(ct);
        }
    }
}

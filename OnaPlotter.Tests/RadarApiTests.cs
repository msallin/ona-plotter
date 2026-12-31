using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Wire contract for <see cref="RadarApi.GetAllAsync"/> and
/// <see cref="RadarApi.GetStateAsync"/> against Radar API 3.4.0: the
/// radar list only names each device, so live status and range come
/// from <c>GET /radars/{id}/state</c>. Pins which URLs are requested,
/// how the state body lands on <see cref="RadarInfo"/>, that a failed
/// state fetch never costs the helm the radar list, and that a failed
/// list read is told apart from "no radars".
/// </summary>
public class RadarApiTests
{
    private const string RadarsUrl = ApiTestHelpers.TestBase + "/signalk/v2/api/vessels/self/radars";

    // GET /radars as signalk-server 2.x with mayara-server-signalk-plugin
    // 1.11 serves it for a dual-range HALO: one entry per range, no
    // live fields.
    private const string LeanDualRangeList = """
        {
          "version": "3.4.0",
          "radars": {
            "nav0231A": { "name": "HALO A", "brand": "Navico", "model": "HALO", "radarIpAddress": "236.6.7.8" },
            "nav0231B": { "name": "HALO B", "brand": "Navico", "model": "HALO", "radarIpAddress": "236.6.7.8" }
          }
        }
        """;

    private static string StateBody(string id, string status, string rangeJson) => $$"""
        {
          "id": "{{id}}",
          "timestamp": "2025-01-01T12:00:00Z",
          "status": "{{status}}",
          "controls": {
            "power": { "value": 2 },
            "range": { "value": {{rangeJson}} },
            "gain": { "value": 50, "auto": true }
          }
        }
        """;

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static string StateUrl(string id) => $"{RadarsUrl}/{id}/state";

    /// <summary>Answers by URL; anything not in the map is a 404. The
    /// log records every requested URL.</summary>
    private static (RadarApi api, List<string> log) NewApi(Dictionary<string, Func<HttpResponseMessage>> routes)
    {
        var log = new List<string>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            string url = req.RequestUri!.ToString();
            lock (log) log.Add(url);
            return routes.TryGetValue(url, out var respond) ? respond() : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        return (new RadarApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TestClock.New()), log);
    }

    // --- state enrichment ----------------------------------------------

    [Test]
    public async Task LeanList_FillsStatusAndRange_FromEachRadarsState()
    {
        // Dual-range HALO transmitting at 1 nm on A and 3 nm on B: each
        // entry gets its own /state, so the HUD shows both ranges and
        // the overlay auto-opens on "transmit".
        var (api, log) = NewApi(new()
        {
            [RadarsUrl] = () => Json(LeanDualRangeList),
            [StateUrl("nav0231A")] = () => Json(StateBody("nav0231A", "transmit", "1852")),
            [StateUrl("nav0231B")] = () => Json(StateBody("nav0231B", "standby", "5556")),
        });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(radars.Count).IsEqualTo(2);
        var a = radars.Single(r => r.Id == "nav0231A");
        var b = radars.Single(r => r.Id == "nav0231B");
        await Assert.That(a.Status).IsEqualTo("transmit");
        await Assert.That(a.Range).IsEqualTo(1852);
        await Assert.That(b.Status).IsEqualTo("standby");
        await Assert.That(b.Range).IsEqualTo(5556);
        await Assert.That(log).Contains(StateUrl("nav0231A"));
        await Assert.That(log).Contains(StateUrl("nav0231B"));
        await Assert.That(log.Count).IsEqualTo(3);
    }

    [Test]
    public async Task LeanList_StringRange_IsParsed()
    {
        // Mayara writes and echoes the range control as a numeric string.
        var (api, _) = NewApi(new()
        {
            [RadarsUrl] = () => Json(LeanDualRangeList),
            [StateUrl("nav0231A")] = () => Json(StateBody("nav0231A", "transmit", "\"1852\"")),
            [StateUrl("nav0231B")] = () => Json(StateBody("nav0231B", "transmit", "\"22224\"")),
        });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(radars.Single(r => r.Id == "nav0231A").Range).IsEqualTo(1852);
        await Assert.That(radars.Single(r => r.Id == "nav0231B").Range).IsEqualTo(22224);
    }

    [Test]
    public async Task StateNotFound_LeavesFieldsNull_AndKeepsTheRadar()
    {
        // 404: the provider has no power reading for B yet. A keeps its
        // state; B stays listed with unknown status / range.
        var (api, _) = NewApi(new()
        {
            [RadarsUrl] = () => Json(LeanDualRangeList),
            [StateUrl("nav0231A")] = () => Json(StateBody("nav0231A", "transmit", "1852")),
        });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(radars.Count).IsEqualTo(2);
        var b = radars.Single(r => r.Id == "nav0231B");
        await Assert.That(b.Status).IsNull();
        await Assert.That(b.Range).IsNull();
        await Assert.That(radars.Single(r => r.Id == "nav0231A").Status).IsEqualTo("transmit");
    }

    [Test]
    public async Task StateNotImplemented_LeavesFieldsNull()
    {
        // 501: the provider doesn't implement getState at all.
        var (api, _) = NewApi(new()
        {
            [RadarsUrl] = () => Json(LeanDualRangeList),
            [StateUrl("nav0231A")] = () => Json("""{"message":"not implemented"}""", HttpStatusCode.NotImplemented),
            [StateUrl("nav0231B")] = () => Json("""{"message":"not implemented"}""", HttpStatusCode.NotImplemented),
        });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(radars.Count).IsEqualTo(2);
        await Assert.That(radars.All(r => r.Status is null && r.Range is null)).IsTrue();
    }

    [Test]
    public async Task StateTransportFailureOrMalformedBody_LeavesFieldsNull()
    {
        // Wifi drops between the list and the state call (A), or the
        // provider answers garbage (B): the list still comes back.
        var (api, _) = NewApi(new()
        {
            [RadarsUrl] = () => Json(LeanDualRangeList),
            [StateUrl("nav0231A")] = () => throw new HttpRequestException("connection reset"),
            [StateUrl("nav0231B")] = () => Json("{ not json"),
        });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(radars.Count).IsEqualTo(2);
        await Assert.That(radars.All(r => r.Status is null && r.Range is null)).IsTrue();
    }

    [Test]
    public async Task ListWithEmbeddedStatus_MakesNoStateCall()
    {
        // A provider that embeds status + range in the list entry: the
        // extra round-trip would only repeat what's already there.
        const string embedded = """
            { "version": "3.4.0", "radars": [
              { "id": "nav0231A", "name": "HALO A", "status": "transmit", "range": 1852 },
              { "id": "nav0231B", "name": "HALO B", "status": "standby", "range": 22224 }
            ] }
            """;
        var (api, log) = NewApi(new() { [RadarsUrl] = () => Json(embedded) });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(log).IsEquivalentTo(new[] { RadarsUrl });
        await Assert.That(radars[0].Status).IsEqualTo("transmit");
        await Assert.That(radars[0].Range).IsEqualTo(1852);
    }

    [Test]
    public async Task EntryWithoutId_MakesNoStateCall()
    {
        // A listed entry missing its id has no /state URL to build.
        var (api, log) = NewApi(new() { [RadarsUrl] = () => Json("""{ "version": "3.4.0", "radars": [ { "name": "anonymous" } ] }""") });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(radars.Count).IsEqualTo(1);
        await Assert.That(log).IsEquivalentTo(new[] { RadarsUrl });
    }

    // Its address would be that of the list.
    [Test]
    public async Task ARadarWithoutAnId_IsNeitherAskedNorSet()
    {
        var (api, log) = NewApi([]);

        var state = await api.GetStateAsync("");
        var capabilities = await api.GetCapabilitiesAsync("");
        var set = await api.SetControlAsync("", "range", ControlValue.ForRange(1852));

        await Assert.That((state, capabilities, set.Success)).IsEqualTo(((RadarLiveState?)null, (RadarCapabilities?)null, false));
        await Assert.That(set.Error).IsEqualTo("missing radar id");
        await Assert.That(log).IsEmpty();
    }

    [Test]
    public async Task ListNotFound_ReturnsEmptyList_WithoutStateCalls()
    {
        // No radar provider installed: 404 on the list itself is a
        // definite "no radars", not a failed read to retry.
        var (api, log) = NewApi(new());

        var list = await api.GetAllAsync();

        await Assert.That(list).IsNotNull();
        await Assert.That(list!.Radars.Count).IsEqualTo(0);
        await Assert.That(list.Version).IsNull();
        await Assert.That(log).IsEquivalentTo(new[] { RadarsUrl });
    }

    [Test]
    [Arguments("{}", HttpStatusCode.InternalServerError)]
    [Arguments("{}", HttpStatusCode.BadGateway)]
    [Arguments("{}", HttpStatusCode.Unauthorized)]
    // A proxy or a provider in the middle of a restart answers 200 without a list.
    [Arguments("null", HttpStatusCode.OK)]
    [Arguments("\"radars\"", HttpStatusCode.OK)]
    [Arguments("42", HttpStatusCode.OK)]
    public async Task AFailedListRead_ReturnsNull(string body, HttpStatusCode status)
    {
        // Null, not an empty list: the manager keeps the radars and overlays
        // it has instead of closing them.
        var (api, log) = NewApi(new() { [RadarsUrl] = () => Json(body, status) });

        await Assert.That(await api.GetAllAsync()).IsNull();
        await Assert.That(log).IsEquivalentTo(new[] { RadarsUrl });
    }

    [Test]
    public async Task PreEnvelopeList_ReadsNoRadarAndNoState()
    {
        // A server older than Radar API 3.4.0: its radars are not read, so
        // no /state is fetched either.
        var (api, log) = NewApi(new() { [RadarsUrl] = () => Json("""[ { "id": "nav1" } ]""") });

        var list = await api.GetAllAsync();

        await Assert.That(list!.PreEnvelopeRadars).IsTrue();
        await Assert.That(list.Radars).IsEmpty();
        await Assert.That(log).IsEquivalentTo(new[] { RadarsUrl });
    }

    [Test]
    public async Task Reads_TransportTimeoutOrMalformed_DegradeToNull()
    {
        // A failed list read is null (not an empty list) so the radar
        // manager keeps the radars and overlays it has.
        foreach (var http in ApiTestHelpers.FailingClients())
        {
            var api = new RadarApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TestClock.New());
            await Assert.That(await api.GetAllAsync()).IsNull();
            await Assert.That(await api.GetStateAsync("r1")).IsNull();
            await Assert.That(await api.GetCapabilitiesAsync("r1")).IsNull();
        }
    }

    [Test]
    public async Task List_CarriesTheServersRadarApiVersion()
    {
        var (api, _) = NewApi(new()
        {
            [RadarsUrl] = () => Json(LeanDualRangeList),
            [StateUrl("nav0231A")] = () => Json(StateBody("nav0231A", "transmit", "1852")),
            [StateUrl("nav0231B")] = () => Json(StateBody("nav0231B", "standby", "5556")),
        });

        var list = await api.GetAllAsync();

        await Assert.That(list!.Version).IsEqualTo("3.4.0");
    }

    [Test]
    public async Task EmptyEnvelope_IsAnEmptyListWithVersion()
    {
        var (api, _) = NewApi(new() { [RadarsUrl] = () => Json("""{ "version": "3.4.0", "radars": {} }""") });

        var list = await api.GetAllAsync();

        await Assert.That(list!.Radars.Count).IsEqualTo(0);
        await Assert.That(list.Version).IsEqualTo("3.4.0");
    }

    [Test]
    public async Task StateFetches_RunConcurrently()
    {
        // Neither state response is released until both requests are
        // in flight; sequential fetching would wait on A forever and
        // the bounded wait below would fail the test.
        var bothInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int inFlight = 0;
        var handler = new AsyncHandler(async req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == RadarsUrl) return Json(LeanDualRangeList);
            if (Interlocked.Increment(ref inFlight) == 2) bothInFlight.TrySetResult();
            await bothInFlight.Task.WaitAsync(TimeSpan.FromSeconds(10));
            string id = url.Contains("nav0231A") ? "nav0231A" : "nav0231B";
            return Json(StateBody(id, "transmit", "1852"));
        });
        var api = new RadarApi(new HttpClient(handler), ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TestClock.New());

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(radars.All(r => r.Status == "transmit")).IsTrue();
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
            : this((req, _) => respond(req)) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => respond(request, ct);
    }

    [Test]
    public async Task StateTimeout_LeavesFieldsNull()
    {
        // HttpClient's own timeout (no caller cancel) on one radar's
        // state: that radar stays listed, unknown.
        var (api, _) = NewApi(new()
        {
            [RadarsUrl] = () => Json(LeanDualRangeList),
            [StateUrl("nav0231A")] = () => throw new TaskCanceledException("timeout"),
            [StateUrl("nav0231B")] = () => Json(StateBody("nav0231B", "transmit", "1852")),
        });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(radars.Single(r => r.Id == "nav0231A").Status).IsNull();
        await Assert.That(radars.Single(r => r.Id == "nav0231B").Status).IsEqualTo("transmit");
    }

    [Test]
    public async Task CallerCancel_Propagates()
    {
        // A deliberate cancel (page teardown) surfaces as a cancel, not
        // as a radar list with unknown states.
        using var cts = new CancellationTokenSource();
        var (api, _) = NewApi(new()
        {
            [RadarsUrl] = () => Json(LeanDualRangeList),
            [StateUrl("nav0231A")] = () => { cts.Cancel(); throw new TaskCanceledException("cancelled"); },
            [StateUrl("nav0231B")] = () => Json(StateBody("nav0231B", "transmit", "1852")),
        });

        await Assert.That(async () => await api.GetAllAsync(cts.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task StateUrl_EscapesRadarId()
    {
        // The id comes from the server's dict key; a slash-bearing one
        // must stay inside its /radars/{id} segment.
        const string list = """{ "version": "3.4.0", "radars": { "a/b": { "name": "odd" } } }""";
        var (api, log) = NewApi(new()
        {
            [RadarsUrl] = () => Json(list),
            [RadarsUrl + "/a%2Fb/state"] = () => Json(StateBody("a/b", "standby", "926")),
        });

        var radars = (await api.GetAllAsync())!.Radars;

        await Assert.That(log).Contains(RadarsUrl + "/a%2Fb/state");
        await Assert.That(radars[0].Status).IsEqualTo("standby");
        await Assert.That(radars[0].Range).IsEqualTo(926);
    }

    // --- GetStateAsync ------------------------------------------------

    [Test]
    public async Task GetState_ReturnsStatusAndRange()
    {
        var (api, log) = NewApi(new()
        {
            [StateUrl("nav0231A")] = () => Json(StateBody("nav0231A", "warming", "1852")),
        });

        var state = await api.GetStateAsync("nav0231A");

        await Assert.That(state).IsEqualTo(new RadarLiveState("warming", 1852));
        await Assert.That(log).IsEquivalentTo(new[] { StateUrl("nav0231A") });
    }

    [Test]
    [Arguments("""{ "antennaForward": { "value": -3.2 }, "antennaStarboard": { "value": 1 } }""", -3.2, 1.0)]
    [Arguments("""{ "antennaForward": { "value": 100 }, "antennaStarboard": { "value": -100.1 } }""", 100.0, null)]
    [Arguments("""{ "antennaForward": { "value": "x" }, "antennaStarboard": 4 }""", null, null)]
    [Arguments("""{ "gain": { "value": 5 } }""", null, null)]
    [Arguments("""{ "antennaForward": { "value": "3.2" }, "antennaStarboard": { "value": "NaN" } }""", 3.2, null)]
    [Arguments("""{ "antennaForward": { "value": "\ud800" }, "antennaStarboard": { "value": 1 } }""", null, 1.0)]
    public async Task ParseState_ReadsTheAntennaOffset(string controls, double? forward, double? starboard)
    {
        using var body = System.Text.Json.JsonDocument.Parse($$"""{ "status": "transmit", "controls": {{controls}} }""");
        await Assert.That(RadarApi.ParseState(body.RootElement))
            .IsEqualTo(new RadarLiveState("transmit", null, forward, starboard));
    }

    [Test]
    public async Task GetState_FailureOrEmptyId_IsNull()
    {
        var (api, log) = NewApi(new());

        await Assert.That(await api.GetStateAsync("nav0231A")).IsNull();
        await Assert.That(await api.GetStateAsync("")).IsNull();
        await Assert.That(log.Count).IsEqualTo(1);
    }

    /// <summary>A provider that answers nothing: only the call's own cap
    /// can end the request, and that on the fake clock at once.</summary>
    private static async Task AssertGivenUpAfterThreeSeconds<T>(Func<RadarApi, Task<T?>> ask) where T : class
    {
        var time = new FakeTimeProvider();
        CancellationToken request = default;
        var handler = new AsyncHandler(async (_, ct) =>
        {
            request = ct;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        });
        var api = new RadarApi(new HttpClient(handler), ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, time);

        var call = ask(api);
        time.Advance(TimeSpan.FromMilliseconds(2999));
        await Assert.That(request.IsCancellationRequested).IsFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That(request.IsCancellationRequested).IsTrue();

        await Assert.That(await call).IsNull();
    }

    [Test]
    public Task GetState_UnansweredForThreeSeconds_IsNull() =>
        AssertGivenUpAfterThreeSeconds(api => api.GetStateAsync("nav0231A"));

    [Test]
    public async Task GetState_CallerCancel_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var (api, _) = NewApi(new()
        {
            [StateUrl("nav0231A")] = () => { cts.Cancel(); throw new TaskCanceledException("cancelled"); },
        });

        await Assert.That(async () => await api.GetStateAsync("nav0231A", cts.Token)).Throws<OperationCanceledException>();
    }

    // --- GetCapabilitiesAsync call cap ----------------------------------

    [Test]
    public Task GetCapabilities_UnansweredForThreeSeconds_IsNull() =>
        AssertGivenUpAfterThreeSeconds(api => api.GetCapabilitiesAsync("nav0231A"));

    [Test]
    public async Task GetCapabilities_CallerCancel_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var handler = new AsyncHandler((req, ct) =>
        {
            cts.Cancel();
            throw new TaskCanceledException("cancelled");
        });
        var api = new RadarApi(new HttpClient(handler), ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TestClock.New());

        await Assert.That(async () => await api.GetCapabilitiesAsync("nav0231A", cts.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments("""{ "controls": null, "supportedRanges": [1852] }""", 0, 1)]
    [Arguments("""{ "controls": { "range": null, "gain": {}, "power": { "validValues": [1, 2] } }, "supportedRanges": [1852] }""", 2, 1)]
    [Arguments("""{ "controls": { "gain": {} }, "supportedRanges": null }""", 1, 0)]
    public async Task GetCapabilities_WithNulls_ReadsAsWithoutThem(string body, int controls, int ranges)
    {
        var (api, _) = NewApi(new() { [$"{RadarsUrl}/nav0231A/capabilities"] = () => Json(body) });

        var caps = await api.GetCapabilitiesAsync("nav0231A");

        await Assert.That(caps!.Controls.Count).IsEqualTo(controls);
        await Assert.That(caps.Controls.Values.All(c => c is not null)).IsTrue();
        await Assert.That(caps.SupportedRanges.Length).IsEqualTo(ranges);
    }

    // --- ParseState ---------------------------------------------------

    private static RadarLiveState ParseState(string json) =>
        RadarApi.ParseState(JsonDocument.Parse(json).RootElement);

    [Test]
    public async Task ParseState_OddlyTypedOtherControls_DoNotMatter()
    {
        // Only status and range are read; a provider-specific control
        // with unexpected field types can't cost the radar its status.
        var state = ParseState("""
            {
              "id": "nav0231A",
              "timestamp": 1700000000,
              "status": "transmit",
              "controls": {
                "gain": { "value": "high", "auto": "yes", "timestamp": 17 },
                "noiseRejection": 3,
                "range": { "value": 3704, "allowed": "sometimes" }
              },
              "disabledControls": ["gain"]
            }
            """);
        await Assert.That(state.Status).IsEqualTo("transmit");
        await Assert.That(state.Range).IsEqualTo(3704);
    }

    [Test]
    [Arguments("null")]
    [Arguments("[]")]
    [Arguments("\"transmit\"")]
    [Arguments("{}")]
    [Arguments("""{ "status": 2, "controls": [] }""")]
    [Arguments("""{ "status": null, "controls": { "range": 1852 } }""")]
    [Arguments("""{ "controls": { "range": { "auto": true } } }""")]
    public async Task ParseState_MissingOrMistypedFields_ReadAsNull(string json)
    {
        var state = ParseState(json);
        await Assert.That(state.Status).IsNull();
        await Assert.That(state.Range).IsNull();
    }

    [Test]
    public async Task ParseState_RadarOff_HasStatusButNoRange()
    {
        // Radar off: Mayara reports power but no range control.
        var state = ParseState("""{ "status": "off", "controls": { "power": { "value": 0 } } }""");
        await Assert.That(state.Status).IsEqualTo("off");
        await Assert.That(state.Range).IsNull();
    }

    // --- ApplyState --------------------------------------------------

    [Test]
    public async Task ApplyState_NullState_ChangesNothing()
    {
        var radar = new RadarInfo { Id = "r", Range = 926 };
        RadarApi.ApplyState(radar, null);
        await Assert.That(radar.Status).IsNull();
        await Assert.That(radar.Range).IsEqualTo(926);
    }

    [Test]
    public async Task ApplyState_CopiesTheLiveFields()
    {
        var radar = new RadarInfo { Id = "r" };
        var state = new RadarLiveState("warming", 1852, -3.2, 1);
        RadarApi.ApplyState(radar, state);
        await Assert.That(radar.Live).IsEqualTo(state);
    }

    [Test]
    public async Task ApplyState_StateWithoutRange_KeepsEmbeddedRange()
    {
        // A list entry that embeds a range but no status: a state
        // without a range control mustn't wipe the range we have.
        var radar = new RadarInfo { Id = "r", Range = 926 };
        RadarApi.ApplyState(radar, new RadarLiveState("standby", null));
        await Assert.That(radar.Status).IsEqualTo("standby");
        await Assert.That(radar.Range).IsEqualTo(926);
    }

    // --- control write errors --------------------------------------------

    private static RadarApi ApiAnswering(HttpStatusCode status, string body) =>
        new(ApiTestHelpers.MockClient(_ => Json(body, status)), ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TestClock.New());

    [Test]
    public async Task SetControl_MayaraRejection_ShowsTheRadarsOwnMessage()
    {
        // Range PUT above the radar's maximum: mayara answers 400, the
        // plugin passes "HTTP 400: <mayara body>" on as its error, and
        // signalk-server wraps that in its own envelope.
        const string serverBody = """
            {"state":"FAILED","statusCode":400,"message":"HTTP 400: {\"state\":\"FAILED\",\"statusCode\":400,\"message\":\"Control range value 12000 is not a legal value\"}"}
            """;
        var api = ApiAnswering(HttpStatusCode.BadRequest, serverBody);

        var r = await api.SetControlAsync("nav0231A", "range", ControlValue.ForRange(12000));

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("Control range value 12000 is not a legal value");
        await Assert.That(r.StatusCode).IsEqualTo(400);
    }

    [Test]
    public async Task SetControl_Forbidden_AsksForWriteAccess()
    {
        // A read-only (or not logged-in) user: signalk-server refuses
        // every control write with 403.
        var api = ApiAnswering(HttpStatusCode.Forbidden, """{"state":"FAILED","statusCode":403,"message":"Unauthorised"}""");

        var r = await api.SetControlAsync("nav0231A", "power", ControlValue.ForRange(1852));

        await Assert.That(r.Error).IsEqualTo(RadarApi.WriteAccessError);
        await Assert.That(r.StatusCode).IsEqualTo(403);
    }

    [Test]
    public async Task SetControl_PutsWithoutNullFields_AndSurfacesServerError()
    {
        // Mayara rejects bodies carrying "auto":null etc. with HTTP 400,
        // so the PUT body must omit unset optional fields.
        string? body = null;
        HttpMethod? method = null;
        string? url = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            method = req.Method;
            url = req.RequestUri!.ToString();
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"success":false,"error":"Control range value 12000 is not a legal value","controlId":"range"}"""),
            };
        });
        var api = new RadarApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TestClock.New());
        var value = new ControlValue { Value = JsonDocument.Parse("12000").RootElement };

        var r = await api.SetControlAsync("r1", "range", value);

        await Assert.That(method).IsEqualTo(HttpMethod.Put);
        await Assert.That(url).IsEqualTo(ApiTestHelpers.TestBase + SignalKUrls.RadarControl("r1", "range"));
        await Assert.That(body).IsEqualTo("""{"value":12000}""");
        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("Control range value 12000 is not a legal value");
        await Assert.That(r.StatusCode).IsEqualTo(400);
    }

    [Test]
    public async Task SetControl_Success_IsOk()
    {
        var api = ApiAnswering(HttpStatusCode.OK, """{"state":"COMPLETED","statusCode":200}""");

        var r = await api.SetControlAsync("nav0231A", "range", ControlValue.ForRange(1852));

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Error).IsNull();
    }

    [Test]
    public async Task SetControl_WithoutAValue_SendsNoNull()
    {
        // mayara answers 400 to a field that is null.
        string? body = null;
        var api = new RadarApi(ApiTestHelpers.MockClient(req =>
        {
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }), ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TestClock.New());

        await api.SetControlAsync("nav0231A", "range", new ControlValue());

        await Assert.That(body).IsEqualTo("{}");
    }

    [Test]
    [Arguments(null, null)]
    [Arguments("", "")]
    [Arguments("Failed to set control", "Failed to set control")]
    [Arguments("HTTP 400", "HTTP 400")]
    [Arguments("HTTP 400: ", "HTTP 400: ")]
    [Arguments("HTTP 500: Internal Server Error", "HTTP 500: Internal Server Error")]
    [Arguments("HTTP abc: {\"message\":\"x\"}", "HTTP abc: {\"message\":\"x\"}")]
    [Arguments("HTTP : {\"message\":\"x\"}", "HTTP : {\"message\":\"x\"}")]
    [Arguments("HTTP 400: {not json", "HTTP 400: {not json")]
    [Arguments("HTTP 400: {\"error\":\"x\"}", "HTTP 400: {\"error\":\"x\"}")]
    [Arguments("HTTP 400: {\"message\":42}", "HTTP 400: {\"message\":42}")]
    [Arguments("HTTP 400: {\"message\":\"  \"}", "HTTP 400: {\"message\":\"  \"}")]
    [Arguments("HTTP 400: [\"message\"]", "HTTP 400: [\"message\"]")]
    [Arguments("HTTP 400: {\"message\":\"Control gain value 101 is out of range\"}", "Control gain value 101 is out of range")]
    [Arguments("HTTP 404: {\"message\":\"Radar nav9 not found\"}\n", "Radar nav9 not found")]
    [Arguments("HTTP 400: {\"message\":\"Range: too far\"}", "Range: too far")]
    [Arguments("HTTP 400: {\"message\":\"\\ud800\"}", "HTTP 400: {\"message\":\"\\ud800\"}")]
    [Arguments("HTTP 400: {\"message\":\"x\",\"\\ud800\\ud800\":1}", "x")]
    public async Task WriteErrorText_UnwrapsOnlyAProviderEnvelope(string? error, string? expected)
    {
        await Assert.That(RadarApi.WriteErrorText(error, 400)).IsEqualTo(expected);
    }

    [Test]
    public async Task WriteErrorText_403_WinsOverAnyText()
    {
        await Assert.That(RadarApi.WriteErrorText("HTTP 403: {\"message\":\"x\"}", 403)).IsEqualTo(RadarApi.WriteAccessError);
        await Assert.That(RadarApi.WriteErrorText(null, 403)).IsEqualTo(RadarApi.WriteAccessError);
        await Assert.That(RadarApi.WriteErrorText("Unauthorized", 401)).IsEqualTo(RadarApi.WriteAccessError);
        await Assert.That(RadarApi.WriteErrorText("request timed out", null)).IsEqualTo("request timed out");
    }
}

using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Anchors the byte-direct ProcessMessageBytes path that the live
/// WebSocket loop uses. The other SignalkClient tests go through the
/// string-shim ProcessMessage(string) overload; this file pins the
/// invariants that come from skipping the UTF-16 transcode:
///
/// 1. A delta with no "self" key never triggers the hello scan, so
///    SetSelfContext stays unmodified.
/// 2. A hello-shaped payload (no updates, contains "self") parses out
///    of raw bytes and resolves _selfContext.
/// 3. The string overload and the byte overload route to the same
///    handler; both produce the same outcome on the same payload.
/// </summary>
public class SignalkClientByteParseTests
{
    private static SignalkClient NewClient(AisStore? store = null, ILoggerFactory? log = null) =>
        new(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: log ?? NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(TestClock.New()),
            track: new TrackBuffer(TestClock.New()),
            ais: store ?? TestAis.Store(),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(TestClock.New()),
            atons: TestAis.Atons(),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(TestClock.New(), new FakeBaseUrl()),
            time: TestClock.New(),
            tokens: new FakeTokens());

    [Test]
    public async Task ProcessMessageBytes_Hello_Resolves_SelfContext()
    {
        // Real-shape SK hello: no updates, "self" at root.
        const string hello = """
            {"name":"signalk-server-node","version":"2.10.0",
             "self":"vessels.urn:mrn:imo:mmsi:244000001",
             "roles":["master","main"]}
            """;
        var c = NewClient();
        c.ProcessMessageBytes(Encoding.UTF8.GetBytes(hello));
        await Assert.That(c.IsSelfContext("vessels.urn:mrn:imo:mmsi:244000001")).IsTrue();
    }

    [Test]
    public async Task ProcessMessageBytes_Plain_Delta_Skips_Self_Scan()
    {
        // A normal AIS delta with no "self" key must not touch
        // SetSelfContext (the empty _selfContext stays empty).
        const string delta = """
            {"context":"vessels.urn:mrn:imo:mmsi:244999999",
             "updates":[{
               "timestamp":"2026-04-22T22:00:00.000Z",
               "values":[{"path":"navigation.speedOverGround","value":2.5}]
             }]}
            """;
        var c = NewClient();
        c.ProcessMessageBytes(Encoding.UTF8.GetBytes(delta));
        // Self never resolved; arbitrary URN is treated as foreign.
        await Assert.That(c.IsSelfContext("vessels.urn:mrn:imo:mmsi:244000001")).IsFalse();
    }

    [Test]
    public async Task ProcessMessage_StringShim_And_Bytes_Produce_Same_Outcome()
    {
        // Equivalence: routing the same payload through both entry
        // points should leave the AisStore in identical states. This
        // is the contract that lets string-based tests use
        // ProcessMessage(string) without diverging from production.
        const string delta = """
            {"context":"vessels.urn:mrn:imo:mmsi:244111222",
             "updates":[{
               "timestamp":"2026-04-22T22:00:00.000Z",
               "values":[
                 {"path":"navigation.position","value":{"latitude":47.4,"longitude":8.5}}
               ]
             }]}
            """;

        var storeA = TestAis.Store();
        NewClient(storeA).ProcessMessage(delta);

        var storeB = TestAis.Store();
        NewClient(storeB).ProcessMessageBytes(Encoding.UTF8.GetBytes(delta));

        await Assert.That(storeA.Count).IsEqualTo(storeB.Count);
        await Assert.That(storeA.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ProcessMessageBytes_Malformed_Payload_Does_Not_Throw()
    {
        // Garbage in must not crash the receive loop. Same contract as
        // the string overload's JsonException-swallow. We assert on the
        // post-call state rather than a constant, so the analyzer is
        // satisfied AND we get a real signal on regression: a thrown
        // JsonException would propagate, fail the test, and never
        // reach the IsEqualTo line.
        var c = NewClient();
        c.ProcessMessageBytes(Encoding.UTF8.GetBytes("{not valid json"));
        // No state was created; AisStore stays empty.
        await Assert.That(c.IsSelfContext("vessels.urn:mrn:imo:mmsi:foo")).IsFalse();
    }

    [Test]
    [Arguments("", 0)]
    [Arguments("null", 0)]
    [Arguments("""{"context":"vessels.self","updates":[null]}""", 1)]
    public async Task An_Unusable_Message_Costs_Only_Itself(string message, int warnings)
    {
        var store = TestAis.Store();
        var log = new RecordingLoggerFactory();
        var c = NewClient(store, log);

        c.ProcessMessage(message);
        c.ProcessMessage("""
            {"context":"vessels.urn:mrn:imo:mmsi:244111222",
             "updates":[{"values":[{"path":"navigation.position","value":{"latitude":47.4,"longitude":8.5}}]}]}
            """);

        await Assert.That(store.Count).IsEqualTo(1);
        await Assert.That(log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(warnings);
    }

    [Test]
    public async Task A_Text_Of_The_Server_Changes_Nothing_And_Is_Logged_Once()
    {
        const string text = "\"Only 'instant' and 'fixed' policies supported, ignoring policy ideal\"";
        var log = new RecordingLoggerFactory();
        var c = NewClient(log: log);
        int changes = 0;
        c.OnDataChanged += () => changes++;

        c.ProcessMessage(text);
        c.ProcessMessage(text);
        c.ProcessMessage("\"another\"");

        await Assert.That(changes).IsEqualTo(0);
        await Assert.That(log.Entries.Select(e => (e.Level, e.Message))).IsEquivalentTo(
            [(LogLevel.Warning, $"SignalK says {text}"), (LogLevel.Warning, "SignalK says \"another\"")]);
    }

    [Test]
    public async Task A_Server_That_Numbers_Its_Texts_Does_Not_Fill_The_Log()
    {
        var log = new RecordingLoggerFactory();
        var c = NewClient(log: log);

        for (int i = 0; i < 60; i++) c.ProcessMessage($"\"error {i}\"");

        await Assert.That(log.Entries.Count).IsEqualTo(50);
    }

    [Test]
    public async Task ProcessMessageBytes_Skips_OnRawMessage_When_No_Subscriber()
    {
        // The byte path's whole point: skip the UTF-16 string
        // allocation when nobody is listening. We can't observe
        // "did we allocate a string?" directly, but we CAN observe
        // "was the subscriber called?" - if a future refactor flips
        // the gate to "always invoke", subscribed-after counts go up
        // when they shouldn't. This test pins the contract: an
        // unsubscribed delta increments no listener; subscribing
        // after the fact and pushing a new delta increments by
        // exactly one.
        var c = NewClient();
        int callCount = 0;
        Action<string> handler = _ => callCount++;

        const string delta = """
            {"context":"vessels.urn:mrn:imo:mmsi:244111222",
             "updates":[{
               "timestamp":"2026-04-22T22:00:00.000Z",
               "values":[{"path":"navigation.speedOverGround","value":2.5}]
             }]}
            """;

        // Phase 1: no subscriber. callCount stays 0.
        c.ProcessMessageBytes(Encoding.UTF8.GetBytes(delta));
        await Assert.That(callCount).IsEqualTo(0);

        // Phase 2: subscribe; one delta -> one invocation.
        c.OnRawMessage += handler;
        c.ProcessMessageBytes(Encoding.UTF8.GetBytes(delta));
        await Assert.That(callCount).IsEqualTo(1);

        // Phase 3: unsubscribe; further deltas don't increment.
        c.OnRawMessage -= handler;
        c.ProcessMessageBytes(Encoding.UTF8.GetBytes(delta));
        c.ProcessMessageBytes(Encoding.UTF8.GetBytes(delta));
        await Assert.That(callCount).IsEqualTo(1);
    }
}

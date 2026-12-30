using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="SignalkClient.OnResumed"/> on a live receive loop against a
/// local websocket server: a page back from the background finds out within
/// seconds whether its link still lives, only a dead one is replaced, and
/// nothing from before the sleep reads live. The client runs on a fake
/// clock, so only the socket itself takes real time.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class SignalkClientResumeTests
{
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);

    [Test]
    public async Task A_Link_That_Does_Not_Answer_Is_Made_Again_At_Once()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.OnResumed();
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);

        await rig.HearsAsync(server, connection: 2);
        await Assert.That(rig.Logged("No answer after a resume from SignalK for 2s - presuming a dead link, reconnecting in 0ms")).IsTrue();
    }

    [Test]
    public async Task A_Link_Given_Up_While_A_Message_Is_Worked_On_Says_So_Too()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        void OnRaw(string raw)
        {
            rig.Client.OnRawMessage -= OnRaw;
            rig.Client.OnResumed();
            rig.Clock.Advance(StreamWatchdog.ResumeLimit);
        }
        rig.Client.OnRawMessage += OnRaw;

        await server.SendAsync(1, """{"context":"vessels.self","updates":[]}""");

        await rig.HearsAsync(server, connection: 2);
        await Assert.That(rig.Logged("No answer after a resume from SignalK for 2s - presuming a dead link, reconnecting in 0ms")).IsTrue();
    }

    [Test]
    public async Task What_Waited_In_The_Browser_Does_Not_Prove_The_Link()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.OnResumed();
        rig.Clock.Advance(StreamWatchdog.ResumeLimit / 2);
        await rig.HearsAsync(server, connection: 1);
        rig.Clock.Advance(StreamWatchdog.ResumeLimit / 2);

        await server.Connections(2);
    }

    [Test]
    public async Task A_Link_That_Answers_Outlasts_The_Resume_However_Quiet_It_Is()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.OnResumed();
        await rig.HearsAnswerAsync(server, connection: 1, query: 1);
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);
        rig.StaysAwake(StreamWatchdog.ReceiveLimit / 2);

        await rig.HearsAsync(server, connection: 1);
    }

    [Test]
    public async Task Only_The_Answer_To_The_Last_Resume_Counts()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.OnResumed();
        rig.Clock.Advance(InstrumentFreshnessWatch.SameResume);
        rig.Client.OnResumed();
        // It waited in the browser during the second sleep.
        await rig.HearsAnswerAsync(server, connection: 1, query: 1);
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);

        await server.Connections(2);
    }

    [Test]
    public async Task A_Link_Closed_During_The_Check_Is_Made_Again_At_Once()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.OnResumed();
        await server.CloseAsync(connection: 1);

        // The clock stands still, so no backoff ran out.
        await rig.HearsAsync(server, connection: 2);
    }

    [Test]
    public async Task A_Beacon_Keeps_Its_One_Alarm_When_The_Server_Comes_Back_With_It_Under_Sar()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        await rig.HearsAsync(server, connection: 1, Position("vessels.urn:mrn:imo:mmsi:972611234"));
        var before = rig.SartAlarm();

        // The server is updated: a new link, and the beacon under sar.
        await server.CloseAsync(connection: 1);
        await rig.BacksOffAsync(FirstBackoff);
        await Assert.That(rig.SartAlarm()).IsEqualTo(before);
        rig.Clock.Advance(FirstBackoff);
        await rig.HearsAsync(server, connection: 2, Position("sar.urn:mrn:imo:mmsi:972611234"));

        await Assert.That(before!.Title).IsEqualTo("AIS-MOB");
        await Assert.That(rig.SartAlarm()).IsEqualTo(before);
        await Assert.That(rig.Ais.GetVessels().Length).IsEqualTo(1);
        foreach (int connection in new[] { 1, 2 })
        {
            await server.Subscribed(connection, "vessels.*");
            await server.Subscribed(connection, "sar.*");
            await server.Subscribed(connection, "shore.basestations.*");
        }
    }

    [Test]
    public async Task A_Handshake_Without_An_Answer_Is_Replaced_And_The_Next_One_Has_Its_Limit()
    {
        await using var server = StreamServer.Started(hangs: 2);
        await using var rig = await Rig.StartAsync(server);
        await server.Connections(1);

        rig.Client.OnResumed();
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);
        await server.Connections(2);
        rig.StaysAwake(StreamWatchdog.HandshakeLimit);
        await rig.BacksOffAsync(FirstBackoff);
        rig.Clock.Advance(FirstBackoff);

        await rig.HearsAsync(server, connection: 3);
        await Assert.That(rig.Logged("No answer to the connect from SignalK for 30s")).IsTrue();
    }

    /// <summary>A handshake as the browser ends a cancelled one: not with an
    /// <see cref="OperationCanceledException"/>.</summary>
    private static async Task<WebSocket> AbortedWhenCancelled(Uri url, CancellationToken cancel)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancel.Register(cancelled.SetResult);
        await cancelled.Task;
        throw new WebSocketException("aborted");
    }

    [Test]
    public async Task A_Handshake_Aborted_At_Its_Limit_Is_Logged_As_Unanswered()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.StartAsync(server, AbortedWhenCancelled);

        rig.StaysAwake(StreamWatchdog.HandshakeLimit);
        await rig.BacksOffAsync(FirstBackoff);

        await Assert.That(rig.Logged("No answer to the connect from SignalK for 30s")).IsTrue();
        await Assert.That(rig.Logged("connection lost")).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Handshake_Without_An_Answer_Is_Given_Up_When_The_Helm_Wants_Another(bool changesTheAddress)
    {
        // The clock stands still: neither the limit of the handshake nor a
        // backoff can have run out.
        await using var server = StreamServer.Started();
        var asked = Channel.CreateUnbounded<string>();
        await using var rig = await Rig.StartAsync(server, (url, cancel) =>
        {
            asked.Writer.TryWrite(url.AbsolutePath);
            return AbortedWhenCancelled(url, cancel);
        });
        int told = 0;
        rig.Client.OnConnectionChanged += () => told++;
        await asked.Reader.ReadAsync();

        if (changesTheAddress) server.ChangeBaseUrl("/other");
        else rig.Client.ReconnectNow();

        string next = await asked.Reader.ReadAsync().AsTask().WaitAsync(StreamServer.Patience);
        await Assert.That(next).IsEqualTo((changesTheAddress ? "/other" : "") + "/signalk/v1/stream");
        // No link was lost: nothing sounds or is shown for it.
        await Assert.That(told).IsEqualTo(0);
        await Assert.That(rig.Logged("connection lost")).IsFalse();
    }

    [Test]
    public async Task A_Handshake_Given_Up_Does_Not_Lengthen_The_Backoff()
    {
        await using var server = StreamServer.Started();
        int connects = 0;
        var hangs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.StartAsync(server, (url, cancel) =>
        {
            if (++connects != 3) throw new WebSocketException("refused");
            hangs.SetResult();
            return AbortedWhenCancelled(url, cancel);
        });
        foreach (int seconds in new[] { 1, 2 })
        {
            await rig.BacksOffAsync(TimeSpan.FromSeconds(seconds));
            rig.StaysAwake(TimeSpan.FromSeconds(seconds));
        }
        await hangs.Task.WaitAsync(StreamServer.Patience);

        server.ChangeBaseUrl("/other");

        // The freshness watch's own timer, and the wait after the first refusal.
        await rig.Clock.WaitForTimerAsync(FirstBackoff, 3);
    }

    [Test]
    public async Task A_New_Address_Is_Connected_To_At_Once_And_The_Helm_Keeps_A_Good_Link()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.ReconnectNow();
        await rig.HearsAsync(server, connection: 1);
        server.ChangeBaseUrl("/other");

        // The clock stands still, so no backoff ran out.
        await rig.HearsAsync(server, connection: 2);
        await Assert.That(rig.Logged("connection lost")).IsFalse();
    }

    [Test]
    public async Task Disposing_During_The_Handshake_Ends_It()
    {
        await using var server = StreamServer.Started();
        int handshakes = 0;
        await using var rig = await Rig.StartAsync(server, (url, cancel) =>
        {
            handshakes++;
            return AbortedWhenCancelled(url, cancel);
        });

        await rig.DisposeAsync();
        rig.StaysAwake(StreamWatchdog.HandshakeLimit);

        await Assert.That(handshakes).IsEqualTo(1);
        await Assert.That(rig.Logged("reconnecting")).IsFalse();
    }

    [Test]
    public async Task A_Refused_Replacement_Waits_Out_The_Usual_Backoff()
    {
        await using var server = StreamServer.Started(refuses: 2);
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.OnResumed();
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);
        await rig.BacksOffAsync(FirstBackoff);
        await Assert.That(server.Count).IsEqualTo(2);
        rig.Clock.Advance(FirstBackoff);

        await rig.HearsAsync(server, connection: 3);
    }

    [Test]
    public async Task A_Reconnect_Waiting_Out_Its_Backoff_Goes_Now()
    {
        await using var server = StreamServer.Started();
        int handshakes = 0;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.StartAsync(server, (url, cancel) =>
        {
            if (++handshakes == 1) throw new WebSocketException("refused");
            second.TrySetResult();
            return AbortedWhenCancelled(url, cancel);
        });
        await rig.BacksOffAsync(FirstBackoff);

        rig.Client.OnResumed();

        // The clock stands still: only the resume can have ended the wait.
        await second.Task.WaitAsync(StreamServer.Patience);
    }

    [Test]
    public async Task A_Subscriber_That_Throws_Costs_Neither_The_Link_Nor_The_Others()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        var edges = new List<bool>();
        int changes = 0;
        rig.Client.OnConnectionChanged += () => throw new InvalidOperationException("broken page");
        rig.Client.OnConnectionChanged += () => edges.Add(rig.Client.IsConnected);
        rig.Client.OnDataChanged += () => throw new InvalidOperationException("broken page");
        rig.Client.OnDataChanged += () => changes++;
        await rig.HearsAsync(server, 1, Wind(1, 5));
        await Assert.That(changes).IsEqualTo(1);

        await server.CloseAsync(connection: 1);
        await rig.BacksOffAsync(FirstBackoff);
        rig.Clock.Advance(FirstBackoff);
        await rig.HearsAsync(server, connection: 2);

        await Assert.That(edges).IsEquivalentTo([false, true], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Logged("A subscriber to a connection change of SignalK failed")).IsTrue();
    }

    [Test]
    public async Task A_Raw_Page_That_Throws_Costs_Neither_The_Link_Nor_The_Data()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        void Broken(string raw) => throw new InvalidOperationException("broken page");
        rig.Client.OnRawMessage += Broken;
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Client.OnDataChanged += () =>
        {
            if (rig.Client.Data.WindSpeedTrue == 6.0) heard.TrySetResult();
        };

        await server.SendAsync(1, Wind(1, 5));
        await server.SendAsync(1, Wind(2, 6));

        await heard.Task.WaitAsync(StreamServer.Patience);
        await Assert.That(server.Count).IsEqualTo(1);
        await Assert.That(rig.LogCount("A subscriber to the raw messages of SignalK failed")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Link_Gone_Silent_Is_Given_Up_And_Made_Again_After_A_Backoff()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        // Each message gives the link its whole time again.
        rig.StaysAwake(StreamWatchdog.ReceiveLimit / 2);
        await rig.HearsAsync(server, connection: 1);
        rig.StaysAwake(StreamWatchdog.ReceiveLimit / 2);
        await rig.HearsAsync(server, connection: 1);

        rig.StaysAwake(StreamWatchdog.ReceiveLimit);
        await rig.BacksOffAsync(FirstBackoff);
        await Assert.That(rig.Logged("No data from SignalK for 60s - presuming a dead link, reconnecting in 1000ms")).IsTrue();

        rig.Clock.Advance(FirstBackoff);
        await rig.HearsAsync(server, connection: 2);
    }

    [Test]
    public async Task A_Message_In_Many_Parts_Is_Read_Whole_And_One_Beyond_4_MB_Ends_The_Link()
    {
        const int limit = 4 * 1024 * 1024;
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        await rig.HearsAsync(server, connection: 1, Wind(1, 4));
        await rig.HearsAsync(server, connection: 1, Wind(2, 5).PadRight(limit));
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsEqualTo(5.0);

        await server.SendAsync(1, Wind(3, 6).PadRight(limit + 1));
        await rig.BacksOffAsync(FirstBackoff);
        rig.Clock.Advance(FirstBackoff);
        await rig.HearsAsync(server, connection: 2);

        await Assert.That(rig.Logged("Message buffer exceeded")).IsTrue();
    }

    [Test]
    public async Task A_Server_That_Stays_Away_Is_Asked_Ever_Less_Often_Up_To_Every_30s()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.StartAsync(server, (_, _) => throw new WebSocketException("refused"));

        foreach (int seconds in new[] { 1, 2, 4, 8, 16 })
        {
            await rig.BacksOffAsync(TimeSpan.FromSeconds(seconds));
            rig.StaysAwake(TimeSpan.FromSeconds(seconds));
        }
        // Six handshakes had a limit as long as the capped wait.
        await rig.Clock.WaitForTimerAsync(TimeSpan.FromSeconds(30), 7);
        await Assert.That(rig.Logged("reconnecting in 30000ms")).IsTrue();
        rig.StaysAwake(TimeSpan.FromSeconds(30));
        await rig.Clock.WaitForTimerAsync(TimeSpan.FromSeconds(30), 9);
    }

    [Test]
    public async Task The_Check_Of_A_Link_Dropped_For_A_New_Address_Does_Not_Touch_The_Next()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.OnResumed();
        server.ChangeBaseUrl();
        await rig.HearsAsync(server, 2, Wind(1, 5));
        await rig.HearsAsync(server, 2, Wind(2, 6));
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsEqualTo(6.0);
        rig.StaysAwake(StreamWatchdog.ReceiveLimit / 2);

        await rig.HearsAsync(server, connection: 2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Link_Is_Of_The_Attempt_That_Runs_Unless_The_Address_Or_Login_Changes(bool changes)
    {
        await using var server = StreamServer.Started();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.StartAsync(server, async (url, _) =>
        {
            // The answer is on its way: too late to cancel.
            await answer.Task;
            return await WebSocketCancellation.ConnectClientAsync(url, CancellationToken.None);
        });
        var edges = new List<bool>();
        rig.Client.OnConnectionChanged += () => edges.Add(rig.Client.IsConnected);
        int before = rig.Client.LinkAttempt;

        if (changes) server.ChangeBaseUrl();
        answer.SetResult();
        await rig.HearsAsync(server, connection: changes ? 2 : 1);

        await Assert.That(rig.Client.LinkAttempt == before).IsEqualTo(!changes);
        await Assert.That(edges).IsEquivalentTo([true]);
    }

    [Test]
    [Arguments("", false)]
    [Arguments("/other", null)]
    public async Task Which_Vessel_Is_Ours_Is_Open_Again_On_Another_Server(string path, bool? isOwn)
    {
        const string vessel = "vessels.urn:mrn:imo:mmsi:244000002";
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        rig.Client.SetSelfContext("vessels.urn:mrn:imo:mmsi:244000001");
        bool? onConnect = true;
        rig.Client.OnConnectionChanged += () =>
        {
            if (rig.Client.IsConnected) onConnect = rig.Client.IsOwnVessel(vessel);
        };

        server.ChangeBaseUrl(path);
        await rig.HearsAsync(server, connection: 2);
        await Assert.That(onConnect).IsEqualTo(isOwn);

        await rig.HearsAsync(server, 2, $$"""{"name":"b","version":"2.0.0","self":"{{vessel}}"}""");
        await Assert.That(rig.Client.IsOwnVessel(vessel)).IsTrue();
    }

    [Test]
    public async Task The_Vessel_Of_The_Last_Server_Is_Traffic_On_Another()
    {
        const string first = "vessels.urn:mrn:imo:mmsi:244000001", second = "vessels.urn:mrn:imo:mmsi:244000002";
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        rig.Client.SetSelfContext(first);

        server.ChangeBaseUrl("/other");
        await rig.HearsAsync(server, 2, $$"""{"name":"b","version":"2.0.0","self":"{{second}}"}""");
        foreach (var vessel in new[] { first, second })
            await rig.HearsAsync(server, 2, Position(vessel));

        await Assert.That(rig.Ais.GetVessels().Select(v => v.Context)).IsEquivalentTo([first]);
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task What_The_Old_Server_Still_Delivers_After_The_Change_Is_Dropped(bool changes, bool taken)
    {
        await using var server = StreamServer.Started();
        var socket = new LateSocket();
        int connects = 0;
        await using var rig = await Rig.StartAsync(server, (url, ct) => connects++ == 0
            ? Task.FromResult<WebSocket>(socket)
            : AbortedWhenCancelled(url, ct));
        var offline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Client.OnConnectionChanged += () => { if (!rig.Client.IsConnected) offline.TrySetResult(); };
        await socket.Reading.WaitAsync(StreamServer.Patience);

        if (changes) server.ChangeBaseUrl("/other");
        socket.Deliver("""{"context":"vessels.self","updates":[{"values":[{"path":"radars.nav1.controls.power","value":{"value":2}}]}]}""");
        await offline.Task.WaitAsync(StreamServer.Patience);

        await Assert.That(rig.Radars.Entries.ContainsKey("nav1")).IsEqualTo(taken);
    }

    /// <summary>An open connection with one message on its way, which an
    /// abort does not stop, and a close after it.</summary>
    private sealed class LateSocket : WebSocket
    {
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<byte[]> _message = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        /// <summary>The client waits for the message.</summary>
        public Task Reading => _reading.Task;

        public void Deliver(string message) => _message.SetResult(System.Text.Encoding.UTF8.GetBytes(message));

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            if (_reads++ > 0) return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            _reading.TrySetResult();
            byte[] message = await _message.Task;
            message.CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(message.Length, WebSocketMessageType.Text, true);
        }

        public override WebSocketState State => WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct) => Task.CompletedTask;
    }

    [Test]
    [Arguments("", 1.4, true)]
    [Arguments("/other", null, false)]
    public async Task The_Draft_And_The_Anchor_Watch_Are_Of_The_Server(string path, double? draft, bool isKept)
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        rig.Client.SetSelfContext("vessels.urn:mrn:imo:mmsi:244000001");
        await rig.HearsAsync(server, 1, """
            {"context":"vessels.self","updates":[{"values":[{"path":"design.draft.maximum","value":1.4},
            {"path":"navigation.anchor.position","value":{"latitude":54.1,"longitude":11.2}},{"path":"navigation.anchor.maxRadius","value":30}]}]}
            """.ReplaceLineEndings(""));
        // Without a gap on the same one, and never on another.
        var watches = new List<bool>();
        bool isKeptOffline = true;
        void Look()
        {
            if (rig.Client.IsConnected) watches.Add(rig.Client.Data is { AnchorActive: true, AnchorMaxRadius: 30 });
            else isKeptOffline &= rig.Client.Data is { AnchorActive: true, AnchorMaxRadius: 30 };
        }
        rig.Client.OnConnectionChanged += Look;
        rig.Client.OnDataChanged += Look;

        server.ChangeBaseUrl(path);
        await rig.HearsAsync(server, 2, """{"name":"b","version":"2.0.0","self":"vessels.urn:mrn:imo:mmsi:244000001"}""");

        await Assert.That(rig.Client.Data.DraftFromSignalK).IsEqualTo(draft);
        await Assert.That(isKeptOffline).IsTrue();
        await Assert.That(watches.Distinct().ToList()).IsEquivalentTo([isKept]);
    }

    [Test]
    public async Task A_Link_Made_Again_Is_Of_Another_Attempt()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        int before = rig.Client.LinkAttempt;

        await server.CloseAsync(connection: 1);
        await rig.BacksOffAsync(FirstBackoff);
        rig.Clock.Advance(FirstBackoff);
        await rig.HearsAsync(server, connection: 2);

        await Assert.That(rig.Client.LinkAttempt).IsNotEqualTo(before);
    }

    [Test]
    public async Task Disposing_During_The_Check_Ends_It()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        rig.Client.OnResumed();
        await rig.DisposeAsync();
        rig.StaysAwake(StreamWatchdog.ReceiveLimit);

        await Assert.That(server.Count).IsEqualTo(1);
        await Assert.That(rig.Logged("presuming a dead link")).IsFalse();
    }

    [Test]
    public async Task A_Link_That_Cannot_Be_Asked_After_A_Resume_Is_Made_Again()
    {
        await using var server = StreamServer.Started();
        var links = new List<FaultySocket>();
        await using var rig = await Rig.StartAsync(server, FaultySocket.Connect(links));
        await rig.HearsAsync(server, connection: 1);

        links[0].FailsToSend = true;
        rig.Client.OnResumed();
        await Assert.That(rig.Logged("Query of the SignalK link after a resume failed: the send failed")).IsTrue();
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);

        await rig.HearsAsync(server, connection: 2);
    }

    [Test]
    public async Task A_Socket_That_Closes_Before_The_Subscribe_Is_No_Link_And_Made_Again_After_The_Backoff()
    {
        await using var server = StreamServer.Started();
        var links = new List<FaultySocket>();
        await using var rig = await Rig.StartAsync(server, FaultySocket.Connect(links, firstFailsToSend: true));

        await rig.BacksOffAsync(FirstBackoff);
        await Assert.That(rig.Client.IsConnected).IsFalse();
        rig.Clock.Advance(FirstBackoff);

        await rig.HearsAsync(server, connection: 2);
        await Assert.That(rig.Client.IsConnected).IsTrue();
    }

    [Test]
    public async Task A_New_Address_Is_Connected_To_Though_The_Old_Socket_Fails_To_Abort()
    {
        await using var server = StreamServer.Started();
        var links = new List<FaultySocket>();
        await using var rig = await Rig.StartAsync(server, FaultySocket.Connect(links));
        await rig.HearsAsync(server, connection: 1);

        links[0].FailsToAbort = true;
        server.ChangeBaseUrl("/other");

        await rig.HearsAsync(server, connection: 2);
        await Assert.That(rig.Logged("Abort of the SignalK socket failed")).IsTrue();
    }

    [Test]
    public async Task Connecting_Again_After_The_End_Does_Nothing()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);

        await rig.DisposeAsync();
        rig.Client.ReconnectNow();

        await Assert.That(rig.Client.IsConnected).IsFalse();
        await Assert.That(server.Count).IsEqualTo(1);
    }

    /// <summary>A real connection of which one thing fails.</summary>
    private sealed class FaultySocket(WebSocket link) : WebSocket
    {
        public bool FailsToSend { get; set; }
        public bool FailsToAbort { get; set; }

        /// <summary>The client's own handshake, with each socket of it in
        /// <paramref name="made"/>.</summary>
        public static Func<Uri, CancellationToken, Task<WebSocket>> Connect(List<FaultySocket> made, bool firstFailsToSend = false) =>
            async (url, ct) =>
            {
                var socket = new FaultySocket(await WebSocketCancellation.ConnectClientAsync(url, ct))
                {
                    FailsToSend = firstFailsToSend && made.Count == 0,
                };
                made.Add(socket);
                return socket;
            };

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct) =>
            FailsToSend ? throw new WebSocketException("the send failed") : link.SendAsync(buffer, type, end, ct);

        public override void Abort()
        {
            link.Abort();
            if (FailsToAbort) throw new InvalidOperationException("the abort failed");
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct) => link.ReceiveAsync(buffer, ct);
        public override WebSocketState State => link.State;
        public override WebSocketCloseStatus? CloseStatus => link.CloseStatus;
        public override string? CloseStatusDescription => link.CloseStatusDescription;
        public override string? SubProtocol => link.SubProtocol;
        public override void Dispose() => link.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => link.CloseAsync(status, description, ct);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => link.CloseOutputAsync(status, description, ct);
    }

    [Test]
    public async Task What_Waited_In_The_Browser_Does_Not_Read_Live()
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        await rig.HearsAsync(server, 1, Wind(1, 5));
        await rig.HearsAsync(server, 1, Wind(2, 6));
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsEqualTo(6.0);
        rig.Clock.Advance(TimeSpan.FromSeconds(6));
        await Assert.That(rig.Client.IsDataStale).IsTrue();

        rig.Client.OnResumed();
        await rig.HearsAsync(server, 1, Wind(3, 7));
        await rig.HearsAsync(server, 1, Wind(4, 8));
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsNull();
        await Assert.That(rig.Client.IsDataStale).IsTrue();

        await rig.HearsAnswerAsync(server, connection: 1, query: 1);
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsNull();
        await Assert.That(rig.Client.IsDataStale).IsFalse();
        // The last value the server kept while its socket was full.
        await rig.HearsAsync(server, 1, Wind(5, 9));
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsNull();
        await rig.HearsAsync(server, 1, Wind(6, 10));
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsEqualTo(10.0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Sleep_With_The_Page_Showing_Is_Taken_For_A_Resume(bool aMessageComesFirst)
    {
        // The browser says nothing. Whichever comes first after waking sees
        // it: a message that waited meanwhile, or the freshness check.
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        await rig.HearsAsync(server, 1, Wind(1, 5));
        await rig.HearsAsync(server, 1, Wind(2, 6));
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsEqualTo(6.0);
        int told = 0;
        rig.Client.OnDataChanged += () => told++;

        rig.Clock.Sleeps(TimeSpan.FromMinutes(5));
        if (aMessageComesFirst)
        {
            await rig.HearsAsync(server, 1, Wind(3, 7));
            await rig.HearsAsync(server, 1, Wind(4, 8));
        }
        else
        {
            rig.Clock.Advance(InstrumentFreshnessWatch.CheckInterval);
        }
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsNull();
        await Assert.That(rig.Client.IsDataStale).IsTrue();
        await Assert.That(told).IsGreaterThan(0);

        await rig.HearsAnswerAsync(server, connection: 1, query: 1);
        await rig.HearsAsync(server, 1, Wind(5, 9));
        await rig.HearsAsync(server, 1, Wind(6, 10));
        await Assert.That(rig.Client.Data.WindSpeedTrue).IsEqualTo(10.0);
    }

    [Test]
    [Arguments(-10)]
    [Arguments(10)]
    public async Task A_Server_Clock_That_Was_Set_Is_Read_Again_On_A_New_Link(int minutes)
    {
        const string ship = "vessels.urn:mrn:imo:mmsi:222222222", silentShip = "vessels.urn:mrn:imo:mmsi:333333333";
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        var ahead = TimeSpan.Zero;
        string Stamp(double minutesAgo = 0) => (rig.Clock.GetUtcNow() + ahead - TimeSpan.FromMinutes(minutesAgo))
            .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        string Hello() => $$$"""{"name":"signalk-server","version":"2.13.0","self":"vessels.self","timestamp":"{{{Stamp()}}}"}""";
        string At(string context, string stamp, string value) =>
            $$"""{"context":"{{context}}","updates":[{"$source":"n2k","timestamp":"{{stamp}}","values":[{{value}}]}]}""";
        string Ship(string context, string stamp, double latitude) =>
            At(context, stamp, $$$"""{"path":"navigation.position","value":{"latitude":{{{latitude}}},"longitude":11}}""");
        string Gust(double speed) =>
            At("vessels.self", Stamp(), $$"""{"path":"{{SkPaths.Environment.Wind.SpeedTrue}}","value":{{speed}}}""");
        await rig.HearsAsync(server, 1, Hello());
        await rig.HearsAsync(server, 1, Gust(5));
        await rig.HearsAsync(server, 1, Ship(ship, Stamp(), 54.0));

        ahead = TimeSpan.FromMinutes(minutes);
        for (int i = 0; i < ServerClockWatch.ConfirmedAfter.TotalSeconds; i++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            await rig.HearsAsync(server, 1, Gust(6 + i));
        }
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await server.SendAsync(1, Gust(20));

        // The clock stands still: no backoff.
        await rig.HearsAsync(server, 2, Hello());
        await rig.HearsAsync(server, 2, Ship(ship, Stamp(), 54.1));
        await rig.HearsAsync(server, 2, Ship(silentShip, Stamp(minutesAgo: 8), 54.2));
        var now = rig.Clock.GetUtcNow().UtcDateTime;
        var held = rig.Ais.GetVessels().OrderBy(v => v.Latitude).ToList();
        await Assert.That(held.Select(v => v.Latitude)).IsEquivalentTo(new double?[] { 54.1, 54.2 });
        await Assert.That(now - held[0].PositionUpdatedUtc).IsEqualTo(TimeSpan.Zero);
        await Assert.That(now - held[1].PositionUpdatedUtc).IsEqualTo(TimeSpan.FromMinutes(8));
    }

    [Test]
    public async Task A_Hello_That_Waited_Through_A_Sleep_Is_Asked_For_Again()
    {
        const string ship = "vessels.urn:mrn:imo:mmsi:222222222";
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        string Stamp() => rig.Clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        string Hello() => $$"""{"name":"signalk-server","version":"2.13.0","self":"vessels.self","timestamp":"{{Stamp()}}"}""";
        string fix = $$$"""{"context":"{{{ship}}}","updates":[{"$source":"n2k","timestamp":"{{{Stamp()}}}","values":[{"path":"navigation.position","value":{"latitude":54,"longitude":11}}]}]}""";
        string before = Hello();
        rig.Clock.Sleeps(TimeSpan.FromMinutes(8));
        await server.SendAsync(1, before);

        await rig.HearsAsync(server, 2, Hello());
        await rig.HearsAsync(server, 2, fix);

        await Assert.That(rig.Clock.GetUtcNow().UtcDateTime - rig.Ais.GetVessels().Single().PositionUpdatedUtc)
            .IsEqualTo(TimeSpan.FromMinutes(8));
    }

    [Test]
    public async Task A_Server_Alarm_Is_Back_With_The_Replaced_Link()
    {
        const string path = "notifications.tanks.fuel.0.level";
        string alarm = Delta($$$"""{"path":"{{{path}}}","value":{"state":"alarm","message":"low","method":["visual"]}}""", 1);
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        await rig.HearsAsync(server, 1, alarm);
        await Assert.That(rig.Alarms.Contains(path)).IsTrue();

        rig.Client.OnResumed();
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);
        await rig.HearsAsync(server, 2);
        await Assert.That(rig.Alarms.Contains(path)).IsFalse();
        await rig.HearsAsync(server, 2, alarm);

        await Assert.That(rig.Alarms.Contains(path)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Arrival_That_Waited_In_The_Browser_Moves_The_Route_Only_From_The_Servers_Leg(bool linkLives)
    {
        await using var server = StreamServer.Started();
        await using var rig = await Rig.OnLinkAsync(server);
        rig.Client.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        rig.Client.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        var course = new FakeCourseApi { Command = FakeCourseApi.Accepting("pointIndex") };
        var onLeg3 = FakeCourseApi.Answering(new("/resources/routes/a", 3, false));
        course.Course = () =>
        {
            course.Calls.Add("asked");
            return onLeg3();
        };
        rig.Client.Data.Apply("navigation.course.activeRoute.pointIndex", 3);
        rig.Client.Data.Apply("navigation.course.activeRoute.pointTotal", 9);
        var queue = new CourseQueue(course, rig.Client);
        var toasts = new ToastService(rig.Clock);
        using var banners = new PassedWaypointBanners(rig.Client, AlarmManagerFactory.Create([], rig.Clock), rig.Clock);
        using var advance = new AutoAdvanceService(rig.Client, new FakeSettings { AutoAdvanceWaypoints = true }, queue,
            new NextWaypointOffers(rig.Client, queue, banners, rig.Alarms, toasts, rig.Clock), banners,
            rig.Alarms, toasts, OnaPlotter.Tests.Services.Resources.ResourceStoreTests.NewStore(), rig.Clock);

        rig.Client.OnResumed();
        await rig.HearsAsync(server, 1, Delta("""{"path":"navigation.course.calcValues.arrivalCircleEntered","value":true}""", 1));
        await Assert.That(course.Calls).IsEmpty();
        if (linkLives) await rig.HearsAnswerAsync(server, connection: 1, query: 1);
        else rig.Clock.Advance(StreamWatchdog.ResumeLimit);
        int connection = linkLives ? 1 : 2;
        await server.Connections(connection);
        await rig.HearsAsync(server, connection, Wind(2, 5));
        rig.Clock.Advance(AutoAdvanceService.LiveSettle);

        await Assert.That(course.Calls).IsEquivalentTo(["asked", "pointIndex=4"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    private static string Wind(int second, double speed) =>
        Delta($$"""{"path":"{{SkPaths.Environment.Wind.SpeedTrue}}","value":{{speed}}}""", second);

    private static string Position(string vessel) =>
        $$"""{"context":"{{vessel}}","updates":[{"timestamp":"2025-01-01T12:00:00Z","values":[{"path":"navigation.position","value":{"latitude":47.4,"longitude":8.5} }]}]}""";

    private static string Delta(string value, int second) =>
        $$"""{"context":"vessels.self","updates":[{"$source":"n2k","timestamp":"2026-01-01T00:00:0{{second}}.000Z","values":[{{value}}]}]}""";

    private sealed class Rig : IAsyncDisposable
    {
        private readonly HttpClient _http = new(new NotFound());
        private readonly LogFactory _log = new();
        private bool _disposed;

        private Rig(StreamServer server, Func<Uri, CancellationToken, Task<WebSocket>> connect)
        {
            Client = new SignalkClient(
                baseUrl: server,
                loggerFactory: _log,
                data: new NavigationData(Clock),
                track: new TrackBuffer(Clock),
                ais: Ais = TestAis.Store(Clock),
                http: _http,
                settings: new FakeSettings(),
                serverNotifs: Alarms,
                atons: TestAis.Atons(Clock),
                radarState: Radars = new RadarStateStore(Clock, server),
                time: Clock,
                tokens: new FakeTokens(),
                connect: connect);
        }

        public SleepingTimeProvider Clock { get; } = new();
        public ServerNotificationStore Alarms { get; } = new();
        public AisStore Ais { get; }
        public RadarStateStore Radars { get; }
        public SignalkClient Client { get; }

        /// <param name="server">Where the client connects to.</param>
        /// <param name="connect">Stands in for its handshake.</param>
        public static async Task<Rig> StartAsync(StreamServer server,
            Func<Uri, CancellationToken, Task<WebSocket>>? connect = null)
        {
            var rig = new Rig(server, connect ?? WebSocketCancellation.ConnectClientAsync);
            await rig.Client.StartAsync();
            return rig;
        }

        /// <summary>A client whose first link has brought a message.</summary>
        public static async Task<Rig> OnLinkAsync(StreamServer server)
        {
            var rig = await StartAsync(server);
            await rig.HearsAsync(server, connection: 1);
            return rig;
        }

        /// <summary>Time passes with the page's timers running; one jump
        /// of the clock would read as a sleep.</summary>
        public void StaysAwake(TimeSpan time)
        {
            var step = InstrumentFreshnessWatch.UnwatchedBySleep / 2;
            for (; time > step; time -= step) Clock.Advance(step);
            Clock.Advance(time);
        }

        /// <summary>The client has begun its first wait of
        /// <paramref name="backoff"/>. The freshness watch, made with the
        /// client, has a timer of <see cref="InstrumentFreshnessWatch.CheckInterval"/>
        /// too, which is no backoff.</summary>
        public Task BacksOffAsync(TimeSpan backoff) =>
            Clock.WaitForTimerAsync(backoff, backoff == InstrumentFreshnessWatch.CheckInterval ? 2 : 1);

        /// <summary>The server sends <paramref name="message"/> on its
        /// <paramref name="connection"/>-th connection, which is the newest,
        /// and the client has worked on it.</summary>
        public async Task HearsAsync(StreamServer server, int connection, string? message = null)
        {
            const string empty = """{"context":"vessels.self","updates":[]}""";
            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRaw(string raw) { if (raw == empty) heard.TrySetResult(); }
            Client.OnRawMessage += OnRaw;
            // The raw event comes before the work on a message, so the empty
            // one behind it tells that the work is done.
            if (message is not null) await server.SendAsync(connection, message);
            await server.SendAsync(connection, empty);
            await heard.Task.WaitAsync(StreamServer.Patience);
            Client.OnRawMessage -= OnRaw;
            await Assert.That(server.Count).IsEqualTo(connection);
        }

        /// <summary>The server answers the <paramref name="query"/>-th
        /// request query of that connection, and the client has worked on
        /// the answer.</summary>
        public async Task HearsAnswerAsync(StreamServer server, int connection, int query) =>
            await HearsAsync(server, connection,
                $$"""{"requestId":"{{await server.QueryIdAsync(connection, query)}}","statusCode":404}""");

        /// <summary>What the SART rule says about the targets now.</summary>
        public AlarmInfo? SartAlarm() => new AisSartAlarmRule().Only(new AlarmEvaluationContext(
            Client.Data, Ais.GetVessels(), new FakeSettings(), Clock.GetUtcNow().UtcDateTime, _ => false));

        public bool Logged(string part) => LogCount(part) > 0;

        public int LogCount(string part) => _log.Lines.Count(l => l.Contains(part, StringComparison.Ordinal));

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await Client.DisposeAsync();
            _http.Dispose();
        }

        private sealed class NotFound : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private sealed class LogFactory : ILoggerFactory, ILogger
        {
            public List<string> Lines { get; } = [];
            public ILogger CreateLogger(string categoryName) => this;
            public void AddProvider(ILoggerProvider provider) { }
            public void Dispose() { }
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                Lines.Add(formatter(state, exception));
            }
        }
    }

    /// <summary>A Signal K stream that says nothing of its own: it sends
    /// only what the test asks for.</summary>
    private sealed class StreamServer : ISignalKBaseUrl, IAsyncDisposable
    {
        /// <summary>Only a broken client waits this long.</summary>
        public static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

        private HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly List<WebSocket?> _sockets = [];
        private readonly List<(int Connection, string Id)> _queries = [];
        private readonly HashSet<(int Connection, string Context)> _subscriptions = [];
        private int _port;
        private string _path = "";
        private int _hangs;
        private int _refuses;

        /// <param name="hangs">The first handshakes that get no answer.</param>
        /// <param name="refuses">The handshake, counted from 1, that is
        /// turned away.</param>
        public static StreamServer Started(int hangs = 0, int refuses = 0)
        {
            var server = new StreamServer { _hangs = hangs, _refuses = refuses };
            server.Listen();
            _ = server.AcceptAsync();
            return server;
        }

        // HttpListener picks no free port itself, so another test may take
        // the one found here before the listener has it.
        private void Listen()
        {
            for (int attempt = 1; ; attempt++)
            {
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    _port = ((IPEndPoint)probe.LocalEndpoint).Port;
                }
                _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
                try
                {
                    _listener.Start();
                    return;
                }
                catch (HttpListenerException) when (attempt < 10)
                {
                    // The failed start disposed it.
                    _listener = new HttpListener();
                }
            }
        }

        public string BaseUrl => $"http://127.0.0.1:{_port}{_path}";
        public Uri StreamUri() => new($"ws://127.0.0.1:{_port}{_path}/signalk/v1/stream?subscribe=none");
        public event Action? OnBaseUrlChanged;
        public string Combine(string path) => BaseUrl + path;

        /// <summary>The same address again as after a login, or another
        /// one with a path.</summary>
        public void ChangeBaseUrl(string path = "")
        {
            _path = path;
            OnBaseUrlChanged?.Invoke();
        }

        /// <summary>Handshakes seen so far.</summary>
        public int Count => _sockets.Count;

        public Task Connections(int count) => Until(() => Count >= count);

        public async Task SendAsync(int connection, string text) =>
            await (await SocketAsync(connection)).SendAsync(
                Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, _stop.Token);

        public async Task CloseAsync(int connection) =>
            await (await SocketAsync(connection)).CloseOutputAsync(
                WebSocketCloseStatus.EndpointUnavailable, null, _stop.Token);

        /// <summary>The id of the <paramref name="n"/>-th request query on
        /// that connection.</summary>
        public async Task<string> QueryIdAsync(int connection, int n)
        {
            string? id = null;
            await Until(() =>
            {
                id = _queries.Where(q => q.Connection == connection).ElementAtOrDefault(n - 1).Id;
                return id is not null;
            });
            return id!;
        }

        /// <summary>The client has subscribed to <paramref name="context"/>
        /// on that connection.</summary>
        public Task Subscribed(int connection, string context) => Until(() => _subscriptions.Contains((connection, context)));

        private async Task<WebSocket> SocketAsync(int connection)
        {
            WebSocket? socket = null;
            await Until(() =>
            {
                socket = _sockets.Count >= connection ? _sockets[connection - 1] : null;
                return socket is not null;
            });
            return socket!;
        }

        private async Task ReadAsync(int connection, WebSocket socket)
        {
            // Larger than any message of the client.
            var buffer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    int length = 0;
                    ValueWebSocketReceiveResult part;
                    do
                    {
                        part = await socket.ReceiveAsync(buffer.AsMemory(length), _stop.Token);
                        length += part.Count;
                    } while (!part.EndOfMessage);
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    using var message = JsonDocument.Parse(buffer.AsMemory(0, length));
                    if (message.RootElement.TryGetProperty("subscribe", out _))
                        _subscriptions.Add((connection, message.RootElement.GetProperty("context").GetString()!));
                    if (!message.RootElement.TryGetProperty("query", out var query) || !query.GetBoolean()) continue;
                    _queries.Add((connection, message.RootElement.GetProperty("requestId").GetString()!));
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    _sockets.Add(null);
                    int n = _sockets.Count;
                    if (n <= _hangs) continue;
                    if (n == _refuses)
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                        context.Response.Close();
                        continue;
                    }
                    var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                    _sockets[n - 1] = socket;
                    _ = ReadAsync(n, socket);
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested) { }
        }

        private static async Task Until(Func<bool> done)
        {
            var waited = Stopwatch.StartNew();
            while (!done())
            {
                if (waited.Elapsed > Patience) throw new TimeoutException($"not within {Patience.TotalSeconds} s");
                await Task.Delay(5);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            foreach (var socket in _sockets) socket?.Abort();
            _listener.Close();
        }
    }
}

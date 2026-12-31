using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Radar;
using TUnit.Assertions.Enums;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// <see cref="RadarStreamStateMachine"/>: every stream-state transition
/// and timing rule, at exact times on a
/// <see cref="FakeTimeProvider"/>: the 3 s to 60 s backoff, 5 s stale,
/// 30 s silent replacement, the 1008 reopen after 500 ms that keeps the
/// picture, pause and resume, and the reports.
/// The machine arms its own timers synchronously, so a plain
/// <see cref="FakeTimeProvider"/> fires them.
/// </summary>
public class RadarStreamStateMachineTests
{
    private static readonly Uri SpokeUrl = new("ws://boat.local/signalk/v2/api/vessels/self/radars/r1/spokes");

    internal sealed class FakeConnection(IRadarSpokeConnectionEvents events, Uri url) : IRadarSpokeConnection
    {
        public Uri Url { get; } = url;
        public bool Closed { get; private set; }
        public void Close() => Closed = true;
        public void Open() => events.OnOpened(this);
        public void Frame(byte[]? frame = null) => events.OnFrame(this, frame ?? [1]);
        public void CloseFromServer(int code, string? reason = null) => events.OnClosed(this, code, reason);
    }

    internal sealed class FakeTransport : IRadarSpokeTransport
    {
        public readonly List<FakeConnection> Opened = [];
        public FakeConnection Last => Opened[^1];

        /// <summary>The URL whose sockets do not open but throw.</summary>
        public Uri? Broken;

        public IRadarSpokeConnection Open(Uri url, IRadarSpokeConnectionEvents events)
        {
            if (url == Broken) throw new InvalidOperationException("a broken transport");
            var c = new FakeConnection(events, url);
            Opened.Add(c);
            return c;
        }
    }

    /// <summary>Answers every frame with <see cref="Next"/>, noting
    /// <see cref="Accept"/> accepted spokes first.</summary>
    internal sealed class ScriptedFrames : IRadarFrameHandler
    {
        public RadarFrameOutcome Next = RadarFrameOutcome.Painted;
        public int Accept = 1;
        public int Frames;
        public Exception? Throws;

        public RadarFrameOutcome HandleFrame(ReadOnlySpan<byte> frame, ref RadarSocketStats stats)
        {
            Frames++;
            if (Throws is { } ex) throw ex;
            for (int i = 0; i < Accept; i++) stats.NoteAccepted();
            if (Next == RadarFrameOutcome.BadFrame) stats.NoteBadFrame(RadarDecodeError.VarintRanOffEnd);
            return Next;
        }
    }

    private sealed class Rig
    {
        public readonly SleepingTimeProvider Time = new();
        public readonly FakeTransport Transport = new();
        public readonly ScriptedFrames Frames = new();
        public readonly RecordingLogger<RadarStreamStateMachine> Log = new();
        public readonly List<string> States = [];
        public readonly RadarStreamStateMachine Machine;
        public int PictureLost;
        public int PictureKept;
        public int OldEchoesLost;

        public Rig(bool paused = false)
        {
            Machine = new RadarStreamStateMachine("r1", SpokeUrl, 2048, paused, Transport, Frames, Time, Log);
            Machine.StateChanged += (id, state) => States.Add($"{id}:{state}");
            Machine.PictureLost += () => PictureLost++;
            Machine.PictureKept += () => PictureKept++;
            Machine.OldEchoesLost += () => OldEchoesLost++;
        }

        public FakeConnection Socket => Transport.Last;

        public string[] StateNames => [.. States.Select(s => s.Split(':')[1])];

        public void Ms(double ms) => Time.Advance(TimeSpan.FromMilliseconds(ms));

        public void Painted() { Frames.Next = RadarFrameOutcome.Painted; Socket.Frame(); }

        /// <summary>Advances 1 ms at a time until a new socket opens;
        /// returns the wait in ms. Throws past 120 s.</summary>
        public int MsUntilNextOpen()
        {
            int opened = Transport.Opened.Count;
            for (int ms = 1; ms <= 120_000; ms++)
            {
                Ms(1);
                if (Transport.Opened.Count > opened) return ms;
            }
            throw new InvalidOperationException("no socket opened within 120 s");
        }
    }

    // --- Connect, pause, resume ---------------------------------------

    [Test]
    public async Task Connect_OpensOnTheSpokeUrl_AndReportsConnecting()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        await Assert.That(rig.Socket.Url).IsEqualTo(SpokeUrl);
        await Assert.That(rig.States).IsEquivalentTo(new[] { "r1:Connecting" }, CollectionOrdering.Matching);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
    }

    [Test]
    public async Task CreatedPaused_ReportsClosed_AndOpensOnResume()
    {
        var rig = new Rig(paused: true);
        rig.Machine.Connect();
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(0);
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Closed" }, CollectionOrdering.Matching);
        rig.Machine.Resume();
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Closed", "Connecting" }, CollectionOrdering.Matching);
        // A stream that is not paused has nothing to resume.
        int lost = rig.PictureLost;
        rig.Machine.Resume();
        await Assert.That((rig.Transport.Opened.Count, rig.PictureLost)).IsEqualTo((1, lost));
    }

    [Test]
    public async Task FramesOfTheCurrentSocket_ReachTheHandler_AReplacedOneIsIgnored()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        var first = rig.Socket;
        first.Frame();
        await Assert.That(rig.Frames.Frames).IsEqualTo(1);
        await Assert.That(rig.Machine.Stats.FramesReceived).IsEqualTo(1);

        rig.Machine.Pause();
        rig.Machine.Resume();
        first.Frame();
        first.Open();
        first.CloseFromServer(1006);
        await Assert.That(rig.Frames.Frames).IsEqualTo(1);
        await Assert.That(first.Closed).IsTrue();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Pause_ClosesTheSocketAndItsPendingRetry_AndReportsClosed()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        rig.Machine.Pause();
        rig.Ms(120_000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);       // no reconnect while paused

        rig.Machine.Resume();
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);       // at once, no backoff
        rig.Machine.Pause();
        await Assert.That(rig.Socket.Closed).IsTrue();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Closed);
        // Its late close neither logs nor reconnects.
        int logs = rig.Log.Entries.Count;
        rig.Socket.CloseFromServer(1005);
        rig.Ms(120_000);
        await Assert.That(rig.Log.Entries.Count).IsEqualTo(logs);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        // Paused, the watchdog arms nothing either.
        await Assert.That(rig.StateNames[^1]).IsEqualTo("Closed");
    }

    [Test]
    public async Task AThrowingFrameHandler_CostsTheFrame_NotTheSocket()
    {
        // The socket stays, nothing about the stream changes,
        // and a failing frame does not reset the reconnect ladder.
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        rig.Ms(3000);                                                      // ladder now at 6 s
        var socket = rig.Socket;
        rig.Frames.Throws = new InvalidOperationException("paint bug");
        socket.Frame();
        socket.Frame();
        await Assert.That(socket.Closed).IsFalse();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        await Assert.That(rig.Machine.Stats.FramesReceived).IsEqualTo(2);
        socket.CloseFromServer(1006);
        await Assert.That(rig.MsUntilNextOpen()).IsEqualTo(6000);
    }

    [Test]
    public async Task AThrowingFrameHandler_IsLoggedOncePerMinute_WithTheQuietCount()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Frames.Throws = new InvalidOperationException("paint bug");
        for (int i = 0; i < 50; i++) rig.Socket.Frame();
        var errors = rig.Log.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(errors[0].Message)
            .IsEqualTo("Radar r1: spoke frame handler failed; frame dropped, socket kept (0 more failures since the last log)");
        rig.Ms(59_999);
        rig.Socket.Frame();
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Error)).IsEqualTo(1);
        rig.Ms(1);
        rig.Socket.Frame();
        errors = [.. rig.Log.Entries.Where(e => e.Level == LogLevel.Error)];
        await Assert.That(errors.Count).IsEqualTo(2);
        await Assert.That(errors[1].Message).Contains("(50 more failures since the last log)");
        // The handler recovers: the stream goes live.
        rig.Frames.Throws = null;
        rig.Painted();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
    }

    [Test]
    public async Task ThroughputReconnects_CountsForTheMachinesLife()
    {
        // The health counter: neither the reopen, a pause and
        // resume nor a silent-socket replacement resets it.
        var rig = new Rig();
        rig.Machine.Connect();
        for (int i = 0; i < 3; i++)
        {
            rig.Painted();
            rig.Socket.CloseFromServer(1008);
            rig.Ms(500);
        }
        rig.Machine.Pause();
        rig.Machine.Resume();
        rig.Ms(30_000);
        rig.Painted();
        rig.Socket.CloseFromServer(1008);
        await Assert.That(rig.Machine.ThroughputReconnects).IsEqualTo(4);
    }

    [Test]
    public async Task Pause_IsIdempotent()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Machine.Pause();
        rig.Machine.Pause();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Closed" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Resume_KeepsAPictureUnder5sOld_ConnectingUntilASpoke_AndItBlanksAt5s()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Ms(1000);
        rig.Machine.Pause();
        rig.Ms(1000);
        rig.Machine.Resume();
        // Away again before a spoke: the picture is still the first one's.
        rig.Machine.Pause();
        rig.Ms(1000);
        rig.Machine.Resume();
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        await Assert.That(rig.PictureKept).IsEqualTo(1);
        await Assert.That(rig.StateNames).IsEquivalentTo(
            new[] { "Connecting", "Live", "Closed", "Connecting", "Closed", "Connecting" }, CollectionOrdering.Matching);

        rig.Ms(1999);
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        rig.Ms(1);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        rig.Painted();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
    }

    [Test]
    [Arguments(4999, 0, 0)]
    [Arguments(5000, 0, 1)]
    // The device slept: only the wall clock counted the time.
    [Arguments(1000, 3999, 0)]
    [Arguments(1000, 4000, 1)]
    [Arguments(0, 3_600_000, 1)]
    // The wall clock set back: a little is still all counted by the other
    // clock, before the pause says nothing about the time away.
    [Arguments(4999, -2000, 0)]
    [Arguments(5000, -2000, 1)]
    [Arguments(1000, -2000, 1)]
    public async Task Resume_LosesAPicture5sOld_ByEitherClock(int awayMs, int wallOnlyMs, int lost)
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Machine.Pause();
        rig.Ms(awayMs);
        rig.Time.Sleeps(TimeSpan.FromMilliseconds(wallOnlyMs));
        var opened = rig.Transport.Opened.Count;
        rig.Machine.Resume();
        await Assert.That(rig.PictureLost).IsEqualTo(lost);
        // What is lost is not first taken as kept.
        await Assert.That(rig.PictureKept).IsEqualTo(1 - lost);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(opened + 1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        // What is kept blanks 5 s after its spoke, the sleep counted.
        if (lost > 0) return;
        rig.Ms(5000 - awayMs - Math.Max(0, wallOnlyMs) - 1);
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        rig.Ms(1);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
    }

    [Test]
    public async Task ASleepBeforeThePause_AgesThePictureToo()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Time.Sleeps(TimeSpan.FromSeconds(5));
        rig.Machine.Pause();
        rig.Machine.Resume();
        await Assert.That(rig.PictureLost).IsEqualTo(1);
    }

    [Test]
    public async Task TheFirstFrameAfterASleep_FindsTheOldPictureGone()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Time.Sleeps(TimeSpan.FromSeconds(5));                       // no timer fired
        rig.Painted();
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.StateNames).IsEquivalentTo(
            new[] { "Connecting", "Live", "Stale", "Live" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ASleepWithThePageShowing_CostsThePicture_WithinASecondOfWaking()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Time.Sleeps(TimeSpan.FromSeconds(20));
        rig.Ms(1000);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
    }

    [Test]
    public async Task ASleepWithAStaleStream_CostsItsSocket_WithinASecondOfWaking()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Ms(6000);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        int sockets = rig.Transport.Opened.Count;
        rig.Time.Sleeps(TimeSpan.FromMinutes(5));
        rig.Ms(1000);
        await Assert.That(rig.Transport.Opened[sockets - 1].Closed).IsTrue();
    }

    [Test]
    public async Task AKeptPicturesEchoes_GoAt5s_UnderAStreamLiveAgain()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        // Hidden again and again, live between: each picture's own 5 s.
        for (int round = 1; round <= 3; round++)
        {
            rig.Machine.Pause();
            rig.Ms(1000);
            rig.Machine.Resume();
            await Assert.That(rig.PictureKept).IsEqualTo(round);
            rig.Ms(1000);
            rig.Painted();
        }
        // The third keeps a picture whose last spoke is 2 s old by now.
        rig.Ms(2000);
        rig.Painted();
        rig.Ms(999);
        await Assert.That(rig.OldEchoesLost).IsEqualTo(0);
        rig.Ms(1);
        await Assert.That(rig.OldEchoesLost).IsEqualTo(1);
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        // Its own watchdog goes on from the last spoke, 1 s ago.
        rig.Ms(3999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        rig.Ms(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        await Assert.That(rig.OldEchoesLost).IsEqualTo(1);
    }

    [Test]
    public async Task ASleepUnderAKeptPicture_TakesItsEchoesAtTheNextFrame()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Machine.Pause();
        rig.Machine.Resume();
        rig.Ms(3000);
        rig.Painted();
        rig.Time.Sleeps(TimeSpan.FromSeconds(2));                       // no timer fired
        rig.Painted();
        await Assert.That(rig.OldEchoesLost).IsEqualTo(1);
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
    }

    [Test]
    public async Task AKeptPicturesEchoes_GoAt5s_AlsoInThe1008Wait()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Machine.Pause();
        rig.Ms(1000);
        rig.Machine.Resume();
        rig.Ms(3800);
        rig.Painted();
        rig.Socket.CloseFromServer(1008);
        rig.Ms(200);
        await Assert.That((rig.OldEchoesLost, rig.PictureLost)).IsEqualTo((1, 0));
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
    }

    [Test]
    public async Task AKeptPicture_GoesAt5s_AlsoWhenItsSocketDoesNotOpen()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Machine.Pause();
        rig.Ms(1000);
        rig.Transport.Broken = SpokeUrl;
        await Assert.That(() => rig.Machine.Resume()).Throws<InvalidOperationException>();
        rig.Ms(3999);
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        rig.Ms(1);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
    }

    [Test]
    public async Task TheNewSocketClosing_TakesTheKeptPicture()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Machine.Pause();
        rig.Machine.Resume();
        rig.Socket.CloseFromServer(1006);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Closed);
        rig.Ms(3000);
        rig.Painted();
        rig.Ms(4000);
        await Assert.That(rig.OldEchoesLost).IsEqualTo(0);
    }

    [Test]
    public async Task APauseDuringTheBackoff_KeepsNoClock_TheNewSocketHasItsWhole5s()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Socket.CloseFromServer(1006);
        rig.Machine.Pause();
        rig.Ms(1000);
        rig.Machine.Resume();
        rig.Ms(4999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        rig.Ms(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
    }

    [Test]
    public async Task Resume_StartsTheLadderAgain()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        rig.Ms(3000);
        rig.Socket.CloseFromServer(1006);                                  // the ladder is at 12 s
        rig.Machine.Pause();
        rig.Machine.Resume();
        rig.Socket.CloseFromServer(1006);
        await Assert.That(rig.MsUntilNextOpen()).IsEqualTo(3000);
    }

    // --- Closes and backoff ---------------------------------------------

    [Test]
    public async Task AClose_ClearsReportsClosed_AndBacksOff3sDoublingTo60s()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        // The server accepts the upgrade, then drops the socket: the open
        // must not reset the ladder.
        rig.Socket.Open();
        rig.Socket.CloseFromServer(1011);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Closed);
        var delays = new List<int>();
        for (int i = 0; i < 7; i++)
        {
            delays.Add(rig.MsUntilNextOpen());
            rig.Socket.Open();
            rig.Socket.CloseFromServer(1006);
        }
        await Assert.That(delays).IsEquivalentTo(new[] { 3000, 6000, 12000, 24000, 48000, 60000, 60000 }, CollectionOrdering.Matching);
        await Assert.That(rig.StateNames.Take(4)).IsEquivalentTo(new[] { "Connecting", "Closed", "Connecting", "Closed" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AClosedStreamWithNoPicture_StaysClosed_ThroughALongBackoff()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        rig.Ms(3000);
        rig.Socket.CloseFromServer(1006);

        // Past the 5 s a silent picture takes to go stale.
        rig.Ms(5999);

        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Closed);
    }

    [Test]
    public async Task TheFirstFrame_ResetsTheLadder()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        rig.Ms(3000);
        rig.Socket.CloseFromServer(1006);
        rig.Ms(6000);
        rig.Frames.Next = RadarFrameOutcome.Refused;                       // any frame, even a useless one
        rig.Socket.Frame();
        rig.Socket.CloseFromServer(1006);
        await Assert.That(rig.MsUntilNextOpen()).IsEqualTo(3000);
    }

    [Test]
    public async Task ASocketThatNeverOpens_ReportsClosed_AndRetries()
    {
        // A refused connection or a 401 on the upgrade: the transport
        // reports 1006 without an open.
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Closed" }, CollectionOrdering.Matching);
        await Assert.That(rig.MsUntilNextOpen()).IsEqualTo(3000);
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Closed", "Connecting" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task TheCloseLog_NamesCodeReasonLifetimeFramesAndCounts()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Ms(200);
        rig.Socket.Open();
        rig.Painted();
        rig.Ms(800);
        rig.Socket.CloseFromServer(1011, "radar gone");
        var entry = rig.Log.Entries.Single(e => e.Level == LogLevel.Information);
        await Assert.That(entry.Message)
            .IsEqualTo("Radar r1: spoke socket closed 1011 \"radar gone\" after 800 ms, 1 frames, 1 accepted, 0 throughput reconnects");
    }

    [Test]
    public async Task ACloseBeforeTheHandshake_CountsItsLifetimeFromTheAttempt()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Ms(1500);
        rig.Socket.CloseFromServer(1006);
        await Assert.That(rig.Log.Entries.Single().Message).Contains("closed 1006 \"\" after 1500 ms, 0 frames");
    }

    // --- The 1008 slow-link drop -----------------------------------------

    [Test]
    public async Task A1008AfterAcceptedSpokes_KeepsPictureAndState_AndReopensAfter500ms()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Ms(1000);
        rig.Socket.CloseFromServer(1008, "Client cannot keep up with data rate");
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        await Assert.That(rig.Machine.ThroughputReconnects).IsEqualTo(1);
        rig.Ms(499);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        rig.Ms(1);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Live" }, CollectionOrdering.Matching);   // no connecting for the reopen
        await Assert.That(rig.Machine.Stats.SpokesAccepted).IsEqualTo(0);                   // the new socket counts afresh

        // A second slow drop warns no more and still reopens without backoff.
        rig.Painted();
        rig.Socket.CloseFromServer(1008);
        rig.Ms(500);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(3);
        await Assert.That(rig.Machine.ThroughputReconnects).IsEqualTo(2);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("code 1008"))).IsEqualTo(1);
    }

    [Test]
    public async Task AReopenedSocketWhoseSpokeNeverComes_GoesStale5sAfterTheLastSpoke()
    {
        // The stale clock carries over the reopen: the picture blanks 5 s
        // after the last spoke, not 5 s after the reopen.
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();                                                     // t = 0
        rig.Ms(2000);
        rig.Socket.CloseFromServer(1008);
        rig.Ms(500);                                                       // reopened at 2.5 s
        rig.Ms(2499);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        rig.Ms(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        // And it is replaced 30 s after the last spoke.
        rig.Ms(24_999);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        rig.Ms(1);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ThePictureTurning5sOldInThe1008Wait_GoesThen_AndTheReopenStillComes()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Ms(4800);
        rig.Socket.CloseFromServer(1008);
        rig.Ms(200);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        rig.Ms(300);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        rig.Painted();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
    }

    [Test]
    [Arguments(4800)]                                                      // the watchdog's timer comes first
    [Arguments(1000)]                                                      // the reopen's does
    public async Task ASleepInThe1008Wait_CostsThePicture_NotTheReopenedSocket(int closedAtMs)
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Ms(closedAtMs);
        rig.Socket.CloseFromServer(1008);
        rig.Time.Sleeps(TimeSpan.FromHours(1));
        rig.Ms(500);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        var reopened = rig.Socket;
        rig.Ms(4999);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        await Assert.That(reopened.Closed).IsFalse();
    }

    [Test]
    public async Task ASubscriberThatThrows_CostsNeitherTheReconnectNorTheSilentReplacement()
    {
        var rig = new Rig();
        rig.Machine.StateChanged += (_, _) => throw new InvalidOperationException("a broken subscriber");
        rig.Machine.PictureLost += () => throw new InvalidOperationException("a broken subscriber");
        rig.Machine.Connect();
        rig.Machine.ReportState();
        rig.Socket.CloseFromServer(1006);
        rig.Ms(3000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        rig.Ms(30_000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(3);
        // Many failures within the minute, one log.
        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("subscriber"))).IsEqualTo(1);
    }

    [Test]
    public async Task APictureThatCannotBeKept_IsLost_AndTheSocketStillOpens()
    {
        var rig = new Rig();
        rig.Machine.PictureKept += () => throw new InvalidOperationException("a broken subscriber");
        rig.Machine.Connect();
        rig.Painted();
        rig.Machine.Pause();
        rig.Ms(3000);
        rig.Machine.Resume();
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        // The new socket has its own 5 s, not the lost picture's last 2.
        rig.Ms(4999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
    }

    [Test]
    public async Task OldEchoesThatCannotBeCleared_TakeThePicture_AndTheStreamStillGoesStale()
    {
        var rig = new Rig();
        rig.Machine.OldEchoesLost += () => throw new InvalidOperationException("a broken subscriber");
        rig.Machine.Connect();
        rig.Painted();
        rig.Machine.Pause();
        rig.Machine.Resume();
        rig.Ms(3000);
        rig.Painted();
        rig.Ms(2000);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        rig.Ms(3000);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
    }

    [Test]
    public async Task APictureThatWasNotCleared_TakesNoSpoke_UntilItIs()
    {
        var rig = new Rig();
        bool broken = true;
        rig.Machine.PictureLost += () => { if (broken) throw new InvalidOperationException("a broken subscriber"); };
        rig.Machine.Connect();
        rig.Painted();
        rig.Ms(5000);
        rig.Painted();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        await Assert.That(rig.Frames.Frames).IsEqualTo(1);
        await Assert.That(rig.Machine.Stats.FramesReceived).IsEqualTo(2);
        broken = false;
        rig.Painted();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        await Assert.That(rig.Frames.Frames).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A1008BeforeAnyAcceptedSpoke_BacksOffLikeAnyClose(bool afterARefusedFrame)
    {
        // A server that accepts and never streams; frames whose spokes were
        // all refused prove nothing either.
        var rig = new Rig();
        rig.Machine.Connect();
        if (afterARefusedFrame)
        {
            rig.Frames.Next = RadarFrameOutcome.Refused;
            rig.Frames.Accept = 0;
            rig.Socket.Frame();
        }
        rig.Socket.CloseFromServer(1008);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Closed);
        await Assert.That(rig.Machine.ThroughputReconnects).IsEqualTo(0);
        await Assert.That(rig.MsUntilNextOpen()).IsEqualTo(3000);
    }

    [Test]
    public async Task APauseDuringThe1008ReopenWait_OpensNothing()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Socket.CloseFromServer(1008);
        rig.Machine.Pause();
        rig.Ms(120_000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
    }

    // --- Stale and silent sockets ---------------------------------------

    [Test]
    public async Task AHandshakeThatNeverCompletes_GoesStaleExactly5sAfterTheAttempt()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Ms(4999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        rig.Ms(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
    }

    [Test]
    public async Task AnOpenSocket_CountsSilenceFromItsOpen()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Ms(2000);
        rig.Socket.Open();
        rig.Ms(4999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        rig.Ms(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
    }

    [Test]
    public async Task ASpoke_RestartsTheStaleClock_TheNextSpokeReportsLive()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Ms(3000);
        rig.Painted();
        rig.Ms(4999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        rig.Ms(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        rig.Painted();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Live", "Stale", "Live" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task LeavingStale_ArmsTheShortDeadlineAgain()
    {
        // Stale at 5 s, a spoke at 10 s: stale again at 15 s, not at the
        // 30 s replacement deadline the stale socket was armed for.
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Ms(5000);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        rig.Ms(5000);
        rig.Painted();
        rig.Ms(4999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
        rig.Ms(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AStaleSocketSilentFor30s_IsReplacedAtOnce_FromTheBottomOfTheLadder()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        // Two refusals stretch the ladder to 12 s.
        rig.Socket.CloseFromServer(1006);
        rig.Ms(3000);
        rig.Socket.CloseFromServer(1006);
        rig.Ms(6000);
        var silent = rig.Socket;
        silent.Open();                                                     // then nothing: a half-open link
        rig.Ms(29_999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(3);        // kept up to the limit
        rig.Ms(1);
        await Assert.That(silent.Closed).IsTrue();
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(4);        // in the same step, no gap
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        await Assert.That(rig.StateNames[^3..]).IsEquivalentTo(new[] { "Connecting", "Stale", "Connecting" }, CollectionOrdering.Matching);

        // The abandoned socket's late events change nothing.
        silent.Frame();
        silent.CloseFromServer(1006);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        await Assert.That(rig.Frames.Frames).IsEqualTo(0);

        // The replacement fails before opening: 3 s, not 12 s.
        rig.Socket.CloseFromServer(1006);
        await Assert.That(rig.MsUntilNextOpen()).IsEqualTo(3000);
    }

    [Test]
    public async Task TheReplaceLog_NamesTheSocketAndItsLastRefusal()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Frames.Next = RadarFrameOutcome.Refused;
        rig.Frames.Accept = 0;
        rig.Socket.Frame();
        rig.Socket.Frame();
        rig.Ms(30_000);
        var warn = rig.Log.Entries.Single(e => e.Level == LogLevel.Warning);
        await Assert.That(warn.Message).IsEqualTo(
            "Radar r1: replacing silent spoke socket (handshake never completed), silent 30000 ms, 2 frames, 0 accepted, 0 dropped; last rejected: none");
        await Assert.That(rig.Machine.Stats.FramesReceived).IsEqualTo(0);  // the replacement counts afresh
    }

    [Test]
    public async Task AWarmingRadar_KeepsASocketAttached_EachSilentSocketReplacedWithoutAGap()
    {
        // mayara holds an antenna up only while a spoke receiver is
        // attached; a warming radar sends nothing for minutes.
        var rig = new Rig();
        rig.Machine.Connect();
        for (int round = 0; round < 6; round++)
        {
            var socket = rig.Socket;
            socket.Open();
            rig.Ms(5000);
            await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
            rig.Ms(25_000);
            await Assert.That(socket.Closed).IsTrue();
            await Assert.That(rig.Socket).IsNotSameReferenceAs(socket);
            await Assert.That(rig.Socket.Closed).IsFalse();
        }
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(7);
    }

    [Test]
    public async Task RefusedAndBadFrames_AreNoEvidenceOfAStream()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Frames.Accept = 0;
        rig.Frames.Next = RadarFrameOutcome.Refused;
        rig.Socket.Frame();
        rig.Frames.Next = RadarFrameOutcome.BadFrame;
        rig.Socket.Frame();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Connecting);
        rig.Ms(5000);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
    }

    [Test]
    public async Task ABadFrame_WarnsOncePerSocket()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Frames.Next = RadarFrameOutcome.BadFrame;
        rig.Socket.Frame();
        rig.Socket.Frame();
        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("bad spoke frame"))).IsEqualTo(1);
        await Assert.That(rig.Log.Entries[0].Message).IsEqualTo("Radar r1: bad spoke frame (VarintRanOffEnd)");
        rig.Machine.Pause();
        rig.Machine.Resume();
        rig.Socket.Frame();
        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("bad spoke frame"))).IsEqualTo(2);
    }

    // --- noHeading ------------------------------------------------------

    [Test]
    public async Task UndrawableSpokes_ReportNoGpu_KeepThePicture_AndLiveReturnsOnceDrawn()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.Open();
        rig.Painted();
        rig.Frames.Next = RadarFrameOutcome.Undrawable;
        rig.Socket.Frame();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.NoGpu);
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        rig.Ms(4000);
        rig.Socket.Frame();
        rig.Ms(4000);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.NoGpu);
        rig.Painted();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Live", "NoGpu", "Live" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task UnanchoredSpokes_ReportNoFix_KeepThePicture_AndLiveReturnsWithAFix()
    {
        // Painted with no anchor it reports noFix and keeps
        // painting (the picture is relative to the antenna); the stream is
        // alive, so it does not go stale.
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.Open();
        rig.Painted();
        rig.Frames.Next = RadarFrameOutcome.Unanchored;
        rig.Socket.Frame();
        rig.Socket.Frame();
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.NoFix);
        await Assert.That(rig.PictureLost).IsEqualTo(0);
        rig.Ms(4000);
        rig.Socket.Frame();
        rig.Ms(4000);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.NoFix);
        rig.Painted();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Live", "NoFix", "Live" }, CollectionOrdering.Matching);
        // Without frames it goes stale like any stream.
        rig.Frames.Next = RadarFrameOutcome.Unanchored;
        rig.Socket.Frame();
        rig.Ms(5000);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
    }

    [Test]
    public async Task UnplacedSpokes_ClearOnce_AndReportNoHeading_UntilTheHeadingReturns()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Frames.Next = RadarFrameOutcome.Unplaced;
        rig.Socket.Frame();
        rig.Socket.Frame();
        await Assert.That(rig.PictureLost).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.NoHeading);
        rig.Painted();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Live", "NoHeading", "Live" }, CollectionOrdering.Matching);
        await Assert.That(rig.PictureLost).IsEqualTo(1);
    }

    [Test]
    public async Task ANoHeadingStreamWhoseSpokesStop_GoesStale()
    {
        // Unplaced spokes keep the stale clock running (the stream works);
        // when they stop the stream is stale like any other.
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Frames.Next = RadarFrameOutcome.Unplaced;
        rig.Socket.Frame();
        rig.Ms(4000);
        rig.Socket.Frame();
        rig.Ms(4999);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.NoHeading);
        rig.Ms(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Stale);
    }

    // --- Reports, drop, dispose ---------------------------------------

    [Test]
    public async Task States_AreReportedOnChangeOnly_ReportStateRepeats()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Painted();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Live" }, CollectionOrdering.Matching);
        rig.Machine.ReportState();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Live", "Live" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AMachineWithNoStateYet_ReportsNothing()
    {
        var rig = new Rig(paused: true);
        rig.Machine.ReportState();
        await Assert.That(rig.States.Count).IsEqualTo(0);
        await Assert.That(rig.Machine.State).IsNull();
    }

    [Test]
    public async Task Dispose_ClosesForGood_NoReconnectNoReports()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        rig.Machine.Dispose();
        rig.Ms(120_000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        rig.Machine.ReportState();
        rig.Machine.Resume();
        rig.Machine.Pause();
        rig.Machine.Connect();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Closed" }, CollectionOrdering.Matching);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);

        var other = new Rig();
        other.Machine.Connect();
        other.Machine.Dispose();
        await Assert.That(other.Socket.Closed).IsTrue();
        other.Socket.CloseFromServer(1005);
        await Assert.That(other.PictureLost).IsEqualTo(0);                 // its late close clears nothing
        other.Machine.Dispose();                                           // idempotent
        other.Machine.Pause();
        await Assert.That(other.StateNames).IsEquivalentTo(new[] { "Connecting" }, CollectionOrdering.Matching);

        var paused = new Rig(paused: true);
        paused.Machine.Connect();
        paused.Machine.Dispose();
        paused.Machine.Resume();
        await Assert.That((paused.Transport.Opened.Count, paused.PictureLost)).IsEqualTo((0, 0));
    }

    [Test]
    public async Task AStateHandlerThatDisposesTheMachine_StopsEverything()
    {
        // The manager stopping an overlay from inside a state report.
        var rig = new Rig();
        rig.Machine.StateChanged += (_, state) =>
        {
            if (state == RadarStreamState.Closed) rig.Machine.Dispose();
        };
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        rig.Ms(120_000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Closed" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task APictureLostHandlerThatDisposesTheMachine_ReportsNothingMore()
    {
        var rig = new Rig();
        rig.Machine.PictureLost += () => rig.Machine.Dispose();
        rig.Machine.Connect();
        rig.Ms(5000);
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting" }, CollectionOrdering.Matching);
        rig.Ms(120_000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
    }

    [Test]
    public async Task APictureLostHandlerThatPauses_LeavesTheMachinePausedAndClosed()
    {
        // The stale step raises PictureLost; a handler pausing the page
        // there must not have the step report stale for a socket that is
        // gone.
        var rig = new Rig();
        bool paused = false;
        rig.Machine.PictureLost += () =>
        {
            if (paused) return;
            paused = true;
            rig.Machine.Pause();
        };
        rig.Machine.Connect();
        rig.Ms(5000);
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Closed" }, CollectionOrdering.Matching);
        await Assert.That(rig.Socket.Closed).IsTrue();
        rig.Ms(120_000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Closed);
    }

    public enum LostBy { Close, Resume, FrameAfterASleep }

    [Test]
    [Arguments(LostBy.Close, true)]
    [Arguments(LostBy.Close, false)]
    [Arguments(LostBy.Resume, true)]
    [Arguments(LostBy.Resume, false)]
    [Arguments(LostBy.FrameAfterASleep, true)]
    [Arguments(LostBy.FrameAfterASleep, false)]
    public async Task APictureLostHandlerThatEndsTheStream_IsTheLastWord(LostBy cause, bool dispose)
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        if (cause == LostBy.Resume) rig.Machine.Pause();
        rig.Time.Sleeps(TimeSpan.FromSeconds(5));
        int frames = rig.Frames.Frames, reports = rig.States.Count;
        rig.Machine.PictureLost += () =>
        {
            if (dispose) rig.Machine.Dispose();
            else rig.Machine.Pause();
        };

        if (cause == LostBy.Close) rig.Socket.CloseFromServer(1006);
        else if (cause == LostBy.Resume) rig.Machine.Resume();
        else rig.Socket.Frame();
        rig.Ms(120_000);

        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        await Assert.That(rig.Frames.Frames).IsEqualTo(frames);
        // A pause reports closed itself, once.
        await Assert.That(rig.StateNames[reports..]).IsEquivalentTo(dispose || cause == LostBy.Resume ? [] : new[] { "Closed" });
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task APictureKeptHandlerThatEndsTheStream_IsTheLastWord(bool dispose)
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Machine.Pause();
        int reports = rig.States.Count;
        rig.Machine.PictureKept += () =>
        {
            if (dispose) rig.Machine.Dispose();
            else rig.Machine.Pause();
        };

        rig.Machine.Resume();

        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
        await Assert.That(rig.States.Count).IsEqualTo(reports);
    }

    [Test]
    public async Task APictureLostInThe1008Wait_ByAHandlerThatDisposes_ReopensNothing()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Painted();
        rig.Socket.CloseFromServer(RadarStreamStateMachine.CloseTooSlow);
        rig.Machine.PictureLost += () => rig.Machine.Dispose();
        // The reopen comes before the watchdog, on a picture too old.
        rig.Time.Sleeps(TimeSpan.FromSeconds(5));
        rig.Ms(500);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AMachineNobodyListensTo_RunsTheSame()
    {
        var time = new SleepingTimeProvider();
        var transport = new FakeTransport();
        var log = new RecordingLogger<RadarStreamStateMachine>();
        using var machine = new RadarStreamStateMachine("r1", SpokeUrl, 2048, paused: false, transport, new ScriptedFrames(), time, log);
        machine.Connect();
        transport.Last.Frame();
        machine.Pause();
        machine.Resume();
        transport.Last.Frame();
        await Assert.That(machine.State).IsEqualTo(RadarStreamState.Live);
        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(machine.State).IsEqualTo(RadarStreamState.Stale);
        await Assert.That(log.Entries.Count(e => e.Level >= LogLevel.Warning)).IsEqualTo(0);
    }

    [Test]
    public async Task APictureLostHandlerThatPausesOnUnplacedSpokes_ReportsNoNoHeading()
    {
        var rig = new Rig();
        rig.Machine.Connect();
        rig.Machine.PictureLost += () => rig.Machine.Pause();
        rig.Frames.Next = RadarFrameOutcome.Unplaced;
        rig.Socket.Frame();
        await Assert.That(rig.StateNames).IsEquivalentTo(new[] { "Connecting", "Closed" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AHandlerThatResumesOnClosed_GetsAFreshSocket_AndNoBackoffIsScheduled()
    {
        // Paused and resumed from inside the closed report of a lost
        // socket: the resume's socket stands, no retry follows it.
        var rig = new Rig();
        bool once = false;
        rig.Machine.StateChanged += (_, state) =>
        {
            if (state != RadarStreamState.Closed || once) return;
            once = true;
            rig.Machine.Pause();
            rig.Machine.Resume();
        };
        rig.Machine.Connect();
        rig.Socket.CloseFromServer(1006);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        rig.Socket.Open();
        rig.Painted();
        rig.Ms(4000);
        await Assert.That(rig.Transport.Opened.Count).IsEqualTo(2);
        await Assert.That(rig.Machine.State).IsEqualTo(RadarStreamState.Live);
    }

    [Test]
    public async Task DefaultStats_AreAFreshSocketsStats()
    {
        RadarSocketStats stats = default;
        await Assert.That(stats.MaxAngleSeen).IsEqualTo(-1L);
        await Assert.That(stats.LastRejectAngle).IsEqualTo(-1L);
        await Assert.That(stats.DescribeLastReject(2048)).IsEqualTo("none");
        stats.NoteAngle(0);
        stats.CountRefusedSpoke(RadarRejectReason.Angle, 0);
        await Assert.That(stats.MaxAngleSeen).IsEqualTo(0L);
        await Assert.That(stats.LastRejectAngle).IsEqualTo(0L);
        stats.NoteAngle(uint.MaxValue);
        await Assert.That(stats.MaxAngleSeen).IsEqualTo((long)uint.MaxValue);
    }

    [Test]
    public async Task EveryTransition_AtItsExactTime()
    {
        // One stream through every state, logged with the fake clock:
        // connecting -> live -> stale -> live -> noHeading -> stale ->
        // connecting (replaced) -> closed -> connecting -> live -> closed
        // (paused) -> connecting (resumed).
        // FakeTimeProvider runs a timer with the clock already at the end
        // of the advance, so each advance below ends on a deadline.
        var rig = new Rig();
        var timeline = new List<string>();
        var start = rig.Time.GetUtcNow();
        rig.Machine.StateChanged += (_, s) => timeline.Add($"{(rig.Time.GetUtcNow() - start).TotalMilliseconds}:{s}");
        rig.Machine.Connect();                                             // 0
        rig.Ms(1000);
        rig.Socket.Open();
        rig.Painted();                                                     // 1000 live
        rig.Ms(5000);                                                      // 6000 stale
        rig.Ms(1000);
        rig.Painted();                                                     // 7000 live
        rig.Frames.Next = RadarFrameOutcome.Unplaced;
        rig.Socket.Frame();                                                // 7000 noHeading
        rig.Ms(5000);                                                      // 12000 stale
        rig.Ms(25_000);                                                    // 37000 replaced: connecting
        rig.Socket.CloseFromServer(1006);                                  // 37000 closed
        rig.Ms(3000);                                                      // 40000 connecting
        rig.Painted();                                                     // 40000 live
        rig.Ms(500);
        rig.Machine.Pause();                                               // 40500 closed
        rig.Ms(500);
        rig.Machine.Resume();                                              // 41000 connecting
        await Assert.That(timeline).IsEquivalentTo(new[]
        {
            "0:Connecting", "1000:Live", "6000:Stale", "7000:Live", "7000:NoHeading", "12000:Stale",
            "37000:Connecting", "37000:Closed", "40000:Connecting", "40000:Live", "40500:Closed",
            "41000:Connecting",
        }, CollectionOrdering.Matching);
    }
}

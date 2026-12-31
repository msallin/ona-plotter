using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>What one connection of <see cref="SignalkClient"/> begins with,
/// and what ends with it.</summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class SignalkClientLinkTests
{
    /// <summary>A server whose REST reads never answer, and a stream of which
    /// the test says when each connection opens and what arrives.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly SilentServer _rest = new();
        private readonly List<FakeStreamSocket> _sockets = [];
        private TaskCompletionSource _opens = new();
        private int _heard;

        public Rig(bool opensAtOnce = true)
        {
            Data = new NavigationData(Clock);
            if (opensAtOnce) _opens.SetResult();
            Client = TestSignalkClient.New(Clock, data: Data, http: new HttpClient(_rest),
                connect: async (_, ct) =>
                {
                    var socket = new FakeStreamSocket();
                    _sockets.Add(socket);
                    await _opens.Task.WaitAsync(ct);
                    return socket;
                });
            Client.OnRawMessage += _ => _heard++;
        }

        public SleepingTimeProvider Clock { get; } = new();
        public NavigationData Data { get; }
        public SignalkClient Client { get; }
        public int Connects => _sockets.Count;
        public IReadOnlyList<CancellationToken> Reads => _rest.Reads;
        public IReadOnlyList<string> Asked => _rest.Asked;
        public IReadOnlyList<string> Sent => _sockets[^1].Sent;

        public async Task StartAsync()
        {
            await Client.StartAsync();
            await Until(() => Connects == 1);
        }

        /// <summary>From here on a handshake waits for <see cref="Open"/>.</summary>
        public void Hold() => _opens = new();

        public void Open() => _opens.TrySetResult();

        public async Task HearsAsync(string message)
        {
            int before = _heard;
            _sockets[^1].Deliver(message);
            await Until(() => _heard > before);
        }

        public Task HearsDepthAsync(double metres, int second) => HearsAsync($$"""
            {"context":"vessels.self","updates":[{"$source":"sounder","timestamp":"2025-01-01T12:00:{{second:00}}.000Z","values":[{"path":"environment.depth.belowTransducer","value":{{metres}}}]}]}
            """);

        /// <summary>Lets the client's continuations run.</summary>
        public static async Task Until(Func<bool> done)
        {
            for (int i = 0; i < 1000 && !done(); i++) await Task.Yield();
            if (!done()) throw new TimeoutException("The client did not get there");
        }

        public ValueTask DisposeAsync() => Client.DisposeAsync();

        private sealed class SilentServer : HttpMessageHandler
        {
            public List<CancellationToken> Reads { get; } = [];
            public List<string> Asked { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Reads.Add(ct);
                Asked.Add(request.RequestUri!.AbsolutePath);
                await Task.Delay(Timeout.Infinite, ct);
                throw new OperationCanceledException(ct);
            }
        }
    }

    [Test]
    public async Task An_Open_Link_May_Be_Quiet_Longer_Than_A_Handshake_May_Take()
    {
        await using var rig = new Rig();
        await rig.StartAsync();

        // Second by second, as awake: one jump would read as a sleep.
        for (var quiet = TimeSpan.Zero; quiet <= StreamWatchdog.HandshakeLimit; quiet += TimeSpan.FromSeconds(1))
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await rig.HearsAsync("{}");

        await Assert.That((rig.Client.IsConnected, rig.Connects)).IsEqualTo((true, 1));
    }

    [Test]
    public async Task The_First_Reading_On_A_Link_May_Be_From_The_Servers_Cache()
    {
        await using var rig = new Rig();
        await rig.StartAsync();

        await rig.HearsDepthAsync(3, second: 0);
        await Assert.That(rig.Data.Depth).IsNull();

        await rig.HearsDepthAsync(3, second: 1);
        await Assert.That(rig.Data.Depth).IsEqualTo(3.0);
    }

    [Test]
    public async Task What_A_Link_Asked_Ends_With_It()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await Rig.Until(() => rig.Reads.Count > 0);
        var asked = rig.Reads.ToArray();
        rig.Hold();

        rig.Client.OnResumed();
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);
        await Rig.Until(() => rig.Connects == 2);

        await Assert.That(asked.All(read => read.IsCancellationRequested)).IsTrue();
    }

    [Test]
    public async Task A_Link_Reads_The_Tide_Forecast_Once_A_Tide_Plugin_Publishes()
    {
        await using var rig = new Rig();
        await rig.StartAsync();

        await rig.HearsAsync("""{"context":"vessels.self","updates":[{"values":[{"path":"environment.tide.heightNow","value":1.2}]}]}""");
        rig.Clock.Advance(SignalkTideForecastSeeder.CheckInterval);

        await Rig.Until(() => rig.Asked.Contains("/" + SignalKUrls.TidesPath.TrimStart('/')));
    }

    [Test]
    public async Task After_A_Check_The_Server_Answered_A_Dead_Sensors_Replay_Stays_Lost()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.HearsDepthAsync(3, second: 0);
        await rig.HearsDepthAsync(3, second: 1);

        rig.Client.OnResumed();
        await Rig.Until(() => rig.Sent.Any(sent => sent.Contains("ona-resume-1")));
        await rig.HearsAsync("""{"requestId":"ona-resume-1","state":"COMPLETED","statusCode":404}""");
        // The sounder stays silent, then the whole link, which is made again.
        for (int second = 0; rig.Connects == 1 && second < 120; second++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }
        await Rig.Until(() => rig.Connects == 2 && rig.Client.IsConnected);

        await rig.HearsDepthAsync(3, second: 1);

        await Assert.That(rig.Data.IsDepthLost).IsTrue();
    }

    [Test]
    public async Task A_Link_Lost_During_The_Check_After_A_Sleep_Leaves_The_Replay_Its_Grace()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.HearsDepthAsync(3, second: 0);
        await rig.HearsDepthAsync(3, second: 1);

        // A check has run, so the resume can tell how long the sleep was.
        rig.Clock.Advance(InstrumentFreshnessWatch.CheckInterval);
        rig.Clock.Sleeps(InstrumentFreshness.LostAfter);
        rig.Hold();
        rig.Client.OnResumed();
        rig.Clock.Advance(StreamWatchdog.ResumeLimit);
        await Rig.Until(() => rig.Connects == 2);
        // The next handshake outlasts the grace of the resume.
        rig.Clock.Advance(InstrumentReadings.ProvisionalGrace);
        await Assert.That(rig.Data.IsDepthLost).IsTrue();
        rig.Open();
        await Rig.Until(() => rig.Client.IsConnected);

        await rig.HearsDepthAsync(3, second: 1);

        await Assert.That(rig.Data.IsDepthLost).IsFalse();
    }

    [Test]
    public async Task The_Boat_Is_Known_By_Its_Mmsi_Once_The_Server_Names_It()
    {
        await using var rig = new Rig();
        await Assert.That(rig.Client.OwnMmsi).IsNull();

        rig.Client.ProcessMessage("""{"version":"2.13.0","self":"vessels.urn:mrn:imo:mmsi:211234567"}""");

        await Assert.That(rig.Client.OwnMmsi).IsEqualTo("211234567");
    }
}

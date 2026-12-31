using System.Net.WebSockets;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;
using OnaPlotter.Services.Auth;

namespace OnaPlotter.Tests;

/// <summary>Whose token the address of the WebSocket carries.</summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class SignalkClientTokenTests
{
    [Test]
    public async Task A_Token_That_Expired_Is_Not_Sent()
    {
        const string server = "http://boat.local:3000";
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var baseUrl = new FakeBaseUrl(server);
        var tokens = new TokenStore(new InMemoryKv(), baseUrl, time);
        await tokens.SetAsync(server, "jwt", time.GetUtcNow().UtcDateTime.AddHours(-1), persist: false);
        var connects = Channel.CreateUnbounded<Uri>();
        await using var client = TestSignalkClient.New(time, baseUrl: baseUrl, tokens: tokens,
            connect: (url, _) =>
            {
                connects.Writer.TryWrite(url);
                throw new WebSocketException("refused");
            });

        await client.StartAsync();
        var url = await connects.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(url.AbsoluteUri).IsEqualTo("ws://boat.local:3000/signalk/v1/stream?subscribe=none");
    }

    [Test]
    public async Task The_First_Connect_After_A_Change_Of_Server_Carries_No_Token()
    {
        const string server = "http://boat.local:3000";
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var baseUrl = new FakeBaseUrl(server);
        var tokens = new TokenStore(new InMemoryKv(), baseUrl, time);
        await tokens.SetAsync(server, "jwt", time.GetUtcNow().UtcDateTime.AddHours(1), persist: false);
        var log = new RecordingLoggerFactory();
        var connects = Channel.CreateUnbounded<Uri>();
        await using var client = TestSignalkClient.New(time, baseUrl: baseUrl, tokens: tokens, log: log,
            connect: (url, _) =>
            {
                connects.Writer.TryWrite(url);
                throw new WebSocketException("refused");
            });
        async Task<string> NextAsync() =>
            (await connects.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10))).AbsoluteUri;

        await client.StartAsync();
        await Assert.That(await NextAsync()).IsEqualTo("ws://boat.local:3000/signalk/v1/stream?subscribe=none&token=jwt");
        // Logs are shared to get help with a connection.
        await Assert.That(log.Entries.Select(e => e.Message)).Contains("Connecting to SignalK at ws://boat.local:3000/signalk/v1/stream?subscribe=none (token: True)");
        await Assert.That(log.Entries.Where(e => e.Message.Contains("jwt"))).IsEmpty();

        baseUrl.BaseUrl = "http://other.local:3000";
        await Assert.That(await NextAsync()).IsEqualTo("ws://other.local:3000/signalk/v1/stream?subscribe=none");
    }
}

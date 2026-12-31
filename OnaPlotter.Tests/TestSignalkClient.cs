using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>A real <see cref="SignalkClient"/> over stores of its own, with
/// only what a test says about them.</summary>
internal static class TestSignalkClient
{
    /// <param name="time">The clock of the client and of every store not
    /// given.</param>
    /// <param name="connect">Stands in for the handshake; left out, a started
    /// client would open a real socket.</param>
    public static SignalkClient New(TimeProvider? time = null, NavigationData? data = null, TrackBuffer? track = null,
        AisStore? ais = null, HttpClient? http = null, ILoggerFactory? log = null,
        ServerNotificationStore? notifications = null, AtonStore? atons = null, RadarStateStore? radar = null,
        ISignalKBaseUrl? baseUrl = null, ITokenStore? tokens = null,
        Func<Uri, CancellationToken, Task<WebSocket>>? connect = null)
    {
        time ??= TestClock.New();
        baseUrl ??= new FakeBaseUrl();
        return new SignalkClient(baseUrl, log ?? NullLoggerFactory.Instance, data ?? new NavigationData(time),
            track ?? new TrackBuffer(time), ais ?? TestAis.Store(time), http ?? new HttpClient(), new FakeSettings(),
            notifications ?? new ServerNotificationStore(time), atons ?? TestAis.Atons(time),
            radar ?? new RadarStateStore(time, baseUrl), time, tokens ?? new FakeTokens(),
            connect ?? WebSocketCancellation.ConnectClientAsync);
    }
}

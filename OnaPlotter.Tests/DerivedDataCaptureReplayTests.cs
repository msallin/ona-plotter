using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Replays live captures from signalk-server 2.31.0 (notification
/// management on) with SK Derived Data 1.48.0 publishing CPA closest
/// approaches and alarms, once beside the Collision Alerts plugin 0.10.1
/// and once without it (see <c>fixtures/README.md</c>). Pins that the
/// <c>$source</c> each publisher stamps keeps Derived Data's data from
/// standing in for the plugin.
/// </summary>
public class DerivedDataCaptureReplayTests
{
    private const string Alpha = "vessels.urn:mrn:imo:mmsi:211234567";
    private const string PluginPath = "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567";
    private const string DerivedDataKey = "notifications.navigation.closestApproach|derived-data|urn:mrn:imo:mmsi:211234567";

    private sealed record Replayed(NavigationData Data, AisStore Ais, ServerNotificationStore Store,
        CollisionAlertSource Source, DateTime Now);

    private static Replayed Replay(string fixture)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var data = new NavigationData(time);
        var ais = TestAis.Store(time);
        var store = new ServerNotificationStore(time);
        var client = new SignalkClient(ApiTestHelpers.FixedBaseUrl(), NullLoggerFactory.Instance, data,
            new TrackBuffer(time), ais, new HttpClient(), new FakeSettings(), store, TestAis.Atons(time),
            new OnaPlotter.Services.Radar.RadarStateStore(time, new FakeBaseUrl()), time, new FakeTokens());
        var connection = new FakeSignalkClient();
        connection.Connect();
        var source = new CollisionAlertSource(new FakeSettings(), data, ais, store, connection, time);
        foreach (var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "fixtures", fixture)))
        {
            if (line.Length > 0) client.ProcessMessage(line);
        }
        // The capture subscribed closest approaches only; give the target
        // a fix so the store lists it.
        ais.Apply(Alpha, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 54.008, longitude = 10.0 }));
        return new Replayed(data, ais, store, source, time.GetUtcNow().UtcDateTime);
    }

    [Test]
    public async Task BothPlugins_OnlyThePluginsDataCountsAsThePlugins()
    {
        var r = Replay("sk2.31-collision-alerts-and-derived-data.jsonl");
        var alpha = r.Ais.GetVessels().Single(v => v.Context == Alpha);

        await Assert.That(r.Data.CollisionAlertsSeen).IsTrue();
        await Assert.That(r.Data.CollisionAlertsPaused).IsEqualTo(0);
        // The plugin judges the boat to pass within centimetres; Derived
        // Data says 2.5 m. Only the plugin's number lands.
        await Assert.That(alpha.ServerCpaMetres).IsNotNull();
        await Assert.That(alpha.ServerCpaMetres!.Value).IsLessThan(2.0);

        await Assert.That(r.Store.TryGet(PluginPath, out var plugin)).IsTrue();
        await Assert.That(plugin.Source).IsEqualTo("notificationsApi");
        await Assert.That(plugin.Collision!.TargetRef).IsEqualTo(Alpha);
        await Assert.That(r.Store.TryGet(DerivedDataKey, out var derived)).IsTrue();
        await Assert.That(derived.Source).IsEqualTo("derived-data");
        await Assert.That(derived.TargetRef).IsEqualTo(Alpha);
        await Assert.That(derived.Message).StartsWith("Crossing vessel ALPHA");
        await Assert.That(derived.Id).IsNotEqualTo(plugin.Id);

        await Assert.That(r.Source.CoversTarget(alpha, r.Now)).IsTrue();
    }

    [Test]
    public async Task DerivedDataOnly_NothingStandsInForTheLocalRule()
    {
        var r = Replay("sk2.31-derived-data-only.jsonl");
        var alpha = r.Ais.GetVessels().Single(v => v.Context == Alpha);

        await Assert.That(r.Data.CollisionAlertsSeen).IsFalse();
        await Assert.That(alpha.ServerCpaUpdatedUtc).IsNull();
        await Assert.That(r.Store.AnyWithPrefix(CollisionAlertPaths.Prefix)).IsFalse();
        await Assert.That(r.Store.Contains(DerivedDataKey)).IsTrue();
        await Assert.That(r.Source.CoversTarget(alpha, r.Now)).IsFalse();
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Absent);
        await Assert.That(r.Source.OtherCpaPublisher).IsEqualTo("SK Derived Data");
    }
}

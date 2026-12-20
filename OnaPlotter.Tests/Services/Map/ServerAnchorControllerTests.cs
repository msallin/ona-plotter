using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the diff-and-watchdog logic of <see cref="ServerAnchorController"/>.
/// Hand-rolled fakes for <see cref="IMapAnchorJs"/> + the connection
/// gate keep these tests free of bUnit and IJSRuntime; we drive the
/// controller with NavigationData and inspect the captured interop
/// calls.
/// </summary>
public class ServerAnchorControllerTests
{
    private sealed class FakeAnchorJs : IMapAnchorJs
    {
        public List<(double lat, double lon, double r)> Drops { get; } = [];
        public List<bool> DropIncompletes { get; } = [];
        public int Clears { get; private set; }
        public List<bool> Raisings { get; } = [];
        public List<double> RadiusUpdates { get; } = [];
        public List<bool> Incompletes { get; } = [];
        /// <summary>Radius and incomplete pushes in call order, so a test
        /// can pin that the radius lands before the incomplete flag clears.</summary>
        public List<string> Ordered { get; } = [];

        public Task SetAnchorAsync(double lat, double lon, double radiusMeters, bool incomplete)
        {
            Drops.Add((lat, lon, radiusMeters));
            DropIncompletes.Add(incomplete);
            return Task.CompletedTask;
        }

        public Task ClearAnchorAsync()
        {
            Clears++;
            return Task.CompletedTask;
        }

        public Task SetAnchorRaisingAsync(bool raising)
        {
            Raisings.Add(raising);
            return Task.CompletedTask;
        }

        public Task UpdateAnchorRadiusAsync(double radiusMeters)
        {
            RadiusUpdates.Add(radiusMeters);
            Ordered.Add($"radius:{radiusMeters}");
            return Task.CompletedTask;
        }

        public Task SetAnchorIncompleteAsync(bool incomplete)
        {
            Incompletes.Add(incomplete);
            Ordered.Add($"incomplete:{incomplete}");
            return Task.CompletedTask;
        }

        // Manual-move surface: ServerAnchorController doesn't call these
        // (move is driven from the page, not the per-tick sync), but
        // the fake must satisfy the interface. Captured anyway so a
        // future sync that DID touch them would be visible here.
        public List<bool> MoveModes { get; } = [];
        public List<(double lat, double lon)> PositionSets { get; } = [];
        public AnchorLatLng? MovedLatLng { get; set; }

        public Task SetAnchorMoveModeAsync(bool enable)
        {
            MoveModes.Add(enable);
            return Task.CompletedTask;
        }

        public Task SetAnchorPositionAsync(double lat, double lon)
        {
            PositionSets.Add((lat, lon));
            return Task.CompletedTask;
        }

        public Task<AnchorLatLng?> GetAnchorMovedLatLngAsync()
            => Task.FromResult(MovedLatLng);
    }

    private static (ServerAnchorController sync, FakeAnchorJs js, List<string> warnings, FakeTimeProvider time) NewSync(
        bool connected = true)
    {
        var js = new FakeAnchorJs();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var warnings = new List<string>();
        var sync = new ServerAnchorController(
            js,
            isSignalKConnected: () => connected,
            raiseTimeoutWarning: msg => warnings.Add(msg),
            time: time);
        return (sync, js, warnings, time);
    }

    private static NavigationData WithAnchor(double lat, double lon, double maxRadius)
    {
        var data = new NavigationData();
        data.ApplyAnchorPosition(lat, lon);
        data.Apply("navigation.anchor.maxRadius", maxRadius);
        return data;
    }

    [Test]
    public async Task First_Sync_With_Server_Anchor_Draws_It()
    {
        // Plugin reports an anchor; controller draws it on first tick.
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 30);

        await sync.SyncAsync(data);

        await Assert.That(js.Drops.Count).IsEqualTo(1);
        await Assert.That(js.Drops[0]).IsEqualTo((54.5, 11.2, 30.0));
        await Assert.That(sync.ServerAnchorDrawn).IsTrue();
    }

    [Test]
    public async Task Anchor_Moved_On_Server_Repositions_Map_Anchor()
    {
        // Another plotter (or the helm's own move-anchor commit) moves
        // the anchor while it is set. The ring must follow the server
        // position; diffing only the radius would leave it at the old
        // spot, so the swing circle the helm watches would be in the
        // wrong place.
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 30);
        await sync.SyncAsync(data);

        data.ApplyAnchorPosition(54.5010, 11.2010);
        await sync.SyncAsync(data);

        await Assert.That(js.PositionSets).IsEquivalentTo([(54.5010, 11.2010)]);
        await Assert.That(js.Drops.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Anchor_Position_Unchanged_Does_Not_Reposition()
    {
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 30);
        await sync.SyncAsync(data);
        await sync.SyncAsync(data);

        await Assert.That(js.PositionSets.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Default_Radius_Is_30m_When_Plugin_Omits_It()
    {
        // signalk-anchoralarm-plugin doesn't always publish maxRadius
        // (older versions skip it); the controller falls back to 30 m
        // so the on-map ring isn't drawn at zero.
        var (sync, js, _, _) = NewSync();
        var data = new NavigationData();
        data.ApplyAnchorPosition(54.5, 11.2);   // no max radius

        await sync.SyncAsync(data);

        await Assert.That(js.Drops[0].r).IsEqualTo(ServerAnchorController.PlaceholderRadiusMeters);
    }

    [Test]
    public async Task Incomplete_Drawn_In_The_First_Call_And_Not_Pushed_Again()
    {
        // Page opened mid-gap: the first draw already carries the
        // "Radius not set" look (no green ring flash), and later ticks
        // push nothing more.
        var (sync, js, _, _) = NewSync();
        var data = new NavigationData();
        data.ApplyAnchorPosition(54.5, 11.2);

        await sync.SyncAsync(data);
        await sync.SyncAsync(data);

        await Assert.That(js.DropIncompletes).IsEquivalentTo([true]);
        await Assert.That(js.Incompletes).IsEmpty();
    }

    [Test]
    public async Task Armed_Anchor_Drawn_As_Armed()
    {
        var (sync, js, _, _) = NewSync();
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        await Assert.That(js.DropIncompletes).IsEquivalentTo([false]);
        await Assert.That(js.Incompletes).IsEmpty();
    }

    [Test]
    public async Task Radius_Cleared_On_Armed_Anchor_Pushes_Incomplete()
    {
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 30);
        await sync.SyncAsync(data);
        data.ClearAnchorRadius();
        await sync.SyncAsync(data);
        await Assert.That(js.Incompletes).IsEquivalentTo([true]);
    }

    [Test]
    public async Task Radius_Arrival_Pushes_Radius_Then_Clears_Incomplete()
    {
        var (sync, js, _, _) = NewSync();
        var data = new NavigationData();
        data.ApplyAnchorPosition(54.5, 11.2);
        await sync.SyncAsync(data);

        data.Apply("navigation.anchor.maxRadius", 45.0);
        await sync.SyncAsync(data);

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo("radius:45,incomplete:False");
    }

    [Test]
    public async Task Raise_While_Incomplete_Clears_And_Resets_The_Flag()
    {
        // A raise, then a fresh drop: the incomplete look must be pushed
        // again for the new pin.
        var (sync, js, _, _) = NewSync();
        var data = new NavigationData();
        data.ApplyAnchorPosition(54.5, 11.2);
        await sync.SyncAsync(data);

        await sync.SyncAsync(new NavigationData());
        await Assert.That(js.Clears).IsEqualTo(1);

        await sync.SyncAsync(data);
        await Assert.That(js.DropIncompletes).IsEquivalentTo([true, true]);
    }

    [Test]
    public async Task Repeat_Sync_Same_Radius_Does_Not_Push_Again()
    {
        // Diff-by-state: once drawn, an unchanged delta is a no-op.
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 30);
        await sync.SyncAsync(data);
        await sync.SyncAsync(data);

        await Assert.That(js.Drops.Count).IsEqualTo(1);
        await Assert.That(js.RadiusUpdates).IsEmpty();
    }

    [Test]
    public async Task Radius_Change_Above_Threshold_Pushes_Update()
    {
        // Helm dials the radius up; controller forwards via the diff-only
        // updateAnchorRadius path (cheap; doesn't re-create the marker).
        var (sync, js, _, _) = NewSync();
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 35));

        await Assert.That(js.RadiusUpdates).IsEquivalentTo([35.0]);
    }

    [Test]
    public async Task Radius_Change_Below_Threshold_Skipped()
    {
        // GPS jitter makes the published radius fluctuate by mm; the
        // 0.1 m floor keeps that quiet.
        var (sync, js, _, _) = NewSync();
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30.05));

        await Assert.That(js.RadiusUpdates).IsEmpty();
    }

    [Test]
    public async Task Server_Anchor_Cleared_Tears_Down_The_Visualisation()
    {
        // Anchor was up; helm raised it via the plugin / button. Next
        // tick has no anchor data; the ring goes away.
        var (sync, js, _, _) = NewSync();
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        await sync.SyncAsync(new NavigationData());

        await Assert.That(js.Clears).IsEqualTo(1);
        await Assert.That(sync.ServerAnchorDrawn).IsFalse();
    }

    [Test]
    public async Task Clearing_When_Never_Drawn_Is_A_No_Op()
    {
        // Page reloads while there's no anchor; controller starts at
        // ServerAnchorDrawn=false. A no-anchor sync stays quiet.
        var (sync, js, _, _) = NewSync();

        await sync.SyncAsync(new NavigationData());

        await Assert.That(js.Clears).IsEqualTo(0);
        await Assert.That(sync.ServerAnchorDrawn).IsFalse();
    }

    [Test]
    public async Task Raise_Pending_Watchdog_Fires_After_Timeout()
    {
        // Helm tapped raise; controller arms the watchdog. SK delta
        // doesn't clear the anchor within the 5 s window; controller
        // surfaces the warning + un-dims the marker.
        var (sync, js, warnings, time) = NewSync();
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        sync.MarkRaisePending();

        // Advance past the timeout. Sync again with anchor still active.
        time.Advance(TimeSpan.FromSeconds(6));
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));

        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(warnings[0]).Contains("not confirmed");
        // Un-dim is the false flip, sent after the warning.
        await Assert.That(js.Raisings).IsEquivalentTo([false]);
    }

    [Test]
    public async Task Raise_Pending_Watchdog_Suppressed_While_Disconnected()
    {
        // WebSocket is down; the timer re-arms each tick instead of
        // false-firing the moment we reconnect.
        var (sync, js, warnings, time) = NewSync(connected: false);
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        sync.MarkRaisePending();

        time.Advance(TimeSpan.FromSeconds(20));
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));

        await Assert.That(warnings).IsEmpty();
        await Assert.That(js.Raisings).IsEmpty();
    }

    [Test]
    public async Task Raise_Pending_Cleared_When_Server_Confirms()
    {
        // Happy path: helm tapped raise; the SK delta clears the
        // anchor before the watchdog fires. Pending flag follows truth.
        var (sync, js, warnings, time) = NewSync();
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        sync.MarkRaisePending();
        await sync.SyncAsync(new NavigationData());      // server cleared anchor

        // Even after the timeout window, no warning should fire because
        // the pending flag was cleared along with the anchor.
        time.Advance(TimeSpan.FromSeconds(20));
        await sync.SyncAsync(new NavigationData());

        await Assert.That(warnings).IsEmpty();
    }
}

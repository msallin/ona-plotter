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
        /// <summary>Draw, position, radius and incomplete pushes in call
        /// order, so a test can pin e.g. that the radius lands before the
        /// incomplete flag clears.</summary>
        public List<string> Ordered { get; } = [];

        public Task SetAnchorAsync(double lat, double lon, double radiusMeters, bool incomplete)
        {
            Drops.Add((lat, lon, radiusMeters));
            DropIncompletes.Add(incomplete);
            Ordered.Add($"draw:{radiusMeters}:{incomplete}");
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

        // Move mode is driven from the page, not the per-tick sync; the
        // controller only repositions the drawn anchor.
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
            Ordered.Add($"position:{lat}:{lon}");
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

        js.Ordered.Clear();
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

    private static ServerAnchorController NewRecordingSync(RecordingJsRef js) =>
        new(new MapAnchorJs(js), isSignalKConnected: () => true, raiseTimeoutWarning: _ => { },
            time: new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)));

    [Test]
    public async Task Reset_Re_Draws_The_Anchor_Where_And_As_Large_As_Last_Pushed()
    {
        // At anchor overnight; the anchor moved on the server and the
        // radius was let out since the drop. The restored ring sits on
        // the current anchor with the current radius.
        var js = new RecordingJsRef();
        var sync = NewRecordingSync(js);
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        await sync.SyncAsync(WithAnchor(54.5001, 11.2001, 45));

        var first = await js.WireOf(sync.ResetAsync);
        var second = await js.WireOf(sync.ResetAsync);

        await Assert.That(first).IsEquivalentTo(["setAnchor[54.5001,11.2001,45,false]"]);
        await Assert.That(second).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Reset_Keeps_The_Incomplete_And_Raising_States()
    {
        // Dropped but not armed (amber), and a raise awaiting the server
        // (dimmed): both look the same after the reset.
        var js = new RecordingJsRef();
        var sync = NewRecordingSync(js);
        var data = new NavigationData();
        data.ApplyAnchorPosition(54.5, 11.2);
        await sync.SyncAsync(data);
        sync.MarkRaisePending();

        var wire = await js.WireOf(sync.ResetAsync);

        await Assert.That(wire).IsEquivalentTo(
            ["setAnchor[54.5,11.2,30,true]", "setAnchorRaising[true]"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Reset_Keeps_A_Live_Preview_On_Top()
    {
        // The Set-radius panel is open on a dropped anchor: the ring shows
        // the helm's pick again, not the placeholder radius.
        var js = new RecordingJsRef();
        var sync = NewRecordingSync(js);
        await sync.SyncAsync(Incomplete(54.5, 11.2));
        await sync.PreviewRadiusAsync(42);

        await Assert.That(await js.WireOf(sync.ResetAsync)).IsEquivalentTo(
            ["setAnchor[54.5,11.2,30,true]", "updateAnchorRadius[42]"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Reset_Sends_Nothing_Without_A_Drawn_Anchor()
    {
        var js = new RecordingJsRef();
        var sync = NewRecordingSync(js);
        await Assert.That(await js.WireOf(sync.ResetAsync)).IsEmpty();

        await sync.SyncAsync(WithAnchor(54.5, 11.2, 30));
        await sync.SyncAsync(new NavigationData());
        await Assert.That(await js.WireOf(sync.ResetAsync)).IsEmpty();
    }

    [Test]
    public async Task RingFor_Is_The_Circle_The_Anchor_State_Asks_For_With_Its_States()
    {
        // What the relative plot shows while the chart is down.
        var (sync, _, _, _) = NewSync();
        await Assert.That(sync.RingFor(new NavigationData())).IsNull();

        var incomplete = new NavigationData();
        incomplete.ApplyAnchorPosition(54.5, 11.2);
        await Assert.That(sync.RingFor(incomplete)).IsEqualTo(
            new AnchorRing(54.5, 11.2, ServerAnchorController.PlaceholderRadiusMeters, Incomplete: true, Raising: false));

        sync.MarkRaisePending();
        await Assert.That(sync.RaisePending).IsTrue();
        await Assert.That(sync.RingFor(WithAnchor(54.5001, 11.2, 45))).IsEqualTo(
            new AnchorRing(54.5001, 11.2, 45, Incomplete: false, Raising: true));
        sync.CancelRaisePending();
        await Assert.That(sync.RingFor(WithAnchor(54.5001, 11.2, 45))!.Value.Raising).IsFalse();
        await Assert.That(() => sync.RingFor(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task RingFor_Shows_An_Anchor_The_Chart_Never_Took()
    {
        // Anchor dropped while the chart's JS throws (its map is gone): the
        // chart draws nothing, the anchor watch must still reach the plot.
        var js = new RecordingJsRef();
        var sync = NewRecordingSync(js);
        var data = WithAnchor(54.5, 11.2, 40);
        js.ThrowJsExceptionNext = true;

        await Assert.That(() => sync.SyncAsync(data)).Throws<Microsoft.JSInterop.JSException>();

        await Assert.That(sync.ServerAnchorDrawn).IsFalse();
        await Assert.That(sync.RingFor(data)).IsEqualTo(new AnchorRing(54.5, 11.2, 40, Incomplete: false, Raising: false));
    }

    // --- Page previews and redraws -----------------------------------

    private static NavigationData Incomplete(double lat, double lon)
    {
        var data = new NavigationData();
        data.ApplyAnchorPosition(lat, lon);
        return data;
    }

    private static readonly double Placeholder = ServerAnchorController.PlaceholderRadiusMeters;

    [Test]
    public async Task Preview_On_A_Drawn_Anchor_Resizes_The_Ring_At_Once()
    {
        var (sync, js, _, _) = NewSync();
        await sync.SyncAsync(WithAnchor(54.5, 11.2, 40));

        await sync.PreviewRadiusAsync(75);

        await Assert.That(js.RadiusUpdates).IsEquivalentTo([75.0]);
    }

    [Test]
    public async Task Preview_Before_The_Anchor_Is_Drawn_Lands_With_The_Draw()
    {
        // The Set-radius panel's Auto preview can reach the page before
        // the throttled tick has drawn the just-dropped anchor. It is
        // held and shown once the anchor is on the chart.
        var (sync, js, _, _) = NewSync();
        await sync.PreviewRadiusAsync(42);
        await Assert.That(js.RadiusUpdates).IsEmpty();

        await sync.SyncAsync(Incomplete(54.5, 11.2));

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo($"draw:{Placeholder}:True,radius:42");
    }

    [Test]
    public async Task Preview_Is_Shown_Once_Not_On_Every_Tick()
    {
        var (sync, js, _, _) = NewSync();
        await sync.PreviewRadiusAsync(42);
        var data = Incomplete(54.5, 11.2);
        await sync.SyncAsync(data);
        await sync.SyncAsync(data);

        await Assert.That(js.RadiusUpdates).IsEquivalentTo([42.0]);
    }

    [Test]
    public async Task Raise_Drops_The_Preview()
    {
        // A preview belongs to the pin it was picked for: the next drop
        // must not show it.
        var (sync, js, _, _) = NewSync();
        await sync.SyncAsync(Incomplete(54.5, 11.2));
        await sync.PreviewRadiusAsync(42);
        await sync.SyncAsync(new NavigationData());

        js.Ordered.Clear();
        await sync.SyncAsync(Incomplete(54.6, 11.3));

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo($"draw:{Placeholder}:True");
    }

    [Test]
    public async Task End_Preview_Redraws_The_Server_Radius_Even_When_It_Did_Not_Change()
    {
        // Helm previews 75 m and taps Set, but the server keeps 40 m (it
        // answered with the radius it already had). Nothing changed
        // server-side, so a plain diff would push nothing and leave the
        // 75 m preview on the chart while the server watches 40 m.
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 40);
        await sync.SyncAsync(data);
        await sync.PreviewRadiusAsync(75);

        js.Ordered.Clear();
        await sync.EndPreviewAsync(data);

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo("position:54.5:11.2,radius:40");

        // Ended: a later redraw doesn't bring it back.
        js.Ordered.Clear();
        sync.InvalidateDrawn();
        await sync.SyncAsync(data);
        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo("position:54.5:11.2,radius:40");
    }

    [Test]
    public async Task End_Preview_On_An_Incomplete_Anchor_Hides_The_Ring_Again()
    {
        // No radius on the server: the amber preview ring goes and the
        // pin keeps the "Radius not set" look.
        var (sync, js, _, _) = NewSync();
        var data = Incomplete(54.5, 11.2);
        await sync.SyncAsync(data);
        await sync.PreviewRadiusAsync(42);

        js.Ordered.Clear();
        await sync.EndPreviewAsync(data);

        await Assert.That(string.Join(",", js.Ordered))
            .IsEqualTo($"position:54.5:11.2,radius:{Placeholder},incomplete:True");
    }

    [Test]
    public async Task End_Preview_Without_A_Preview_Pushes_Nothing()
    {
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 40);
        await sync.SyncAsync(data);

        js.Ordered.Clear();
        await sync.EndPreviewAsync(data);

        await Assert.That(js.Ordered).IsEmpty();
    }

    [Test]
    public async Task End_Preview_Of_A_Never_Drawn_Anchor_Pushes_Nothing()
    {
        // Preview held for an anchor that never arrived; the panel closes.
        var (sync, js, _, _) = NewSync();
        await sync.PreviewRadiusAsync(42);

        await sync.EndPreviewAsync(new NavigationData());
        await Assert.That(js.Ordered).IsEmpty();

        // Ended: the anchor's first draw shows no preview.
        await sync.SyncAsync(Incomplete(54.5, 11.2));
        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo($"draw:{Placeholder}:True");
    }

    [Test]
    public async Task Invalidate_Redraws_The_Server_Position_On_The_Next_Sync()
    {
        // The helm dragged the pin and the move PUT went through, but
        // the server kept the old position. The pin must go back to
        // where the server watches, although no position changed.
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 40);
        await sync.SyncAsync(data);

        js.Ordered.Clear();
        sync.InvalidateDrawn();
        await sync.SyncAsync(data);

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo("position:54.5:11.2,radius:40");
    }

    [Test]
    public async Task Invalidate_Redraws_Once()
    {
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 40);
        await sync.SyncAsync(data);
        sync.InvalidateDrawn();
        await sync.SyncAsync(data);

        js.Ordered.Clear();
        await sync.SyncAsync(data);

        await Assert.That(js.Ordered).IsEmpty();
    }

    [Test]
    public async Task Redraw_Keeps_A_Live_Preview_On_Top()
    {
        // Move committed, radius PUT failed: the panel stays open with
        // its pick. The redraw puts the server state back, then the
        // helm's preview over it.
        var (sync, js, _, _) = NewSync();
        var data = Incomplete(54.5, 11.2);
        await sync.SyncAsync(data);
        await sync.PreviewRadiusAsync(42);

        js.Ordered.Clear();
        sync.InvalidateDrawn();
        await sync.SyncAsync(data);

        await Assert.That(string.Join(",", js.Ordered))
            .IsEqualTo($"position:54.5:11.2,radius:{Placeholder},incomplete:True,radius:42");
    }

    [Test]
    public async Task Redraw_Of_An_Armed_Anchor_Leaves_The_Raising_Look_Alone()
    {
        // Re-pushing "armed" would restyle the ring and undo the dimmed
        // look of a raise still waiting for the server.
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 40);
        await sync.SyncAsync(data);
        sync.MarkRaisePending();

        sync.InvalidateDrawn();
        await sync.SyncAsync(data);

        await Assert.That(js.Incompletes).IsEmpty();
        await Assert.That(js.Raisings).IsEmpty();
    }

    [Test]
    public async Task Invalidate_Before_The_Anchor_Is_Drawn_Only_Draws_It()
    {
        var (sync, js, _, _) = NewSync();
        sync.InvalidateDrawn();

        await sync.SyncAsync(WithAnchor(54.5, 11.2, 40));

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo("draw:40:False");
    }

    [Test]
    public async Task Server_Radius_Change_On_An_Armed_Anchor_Keeps_The_Preview_On_Top()
    {
        // An Adjust panel is previewing 75 m when another plotter changes
        // the radius from 40 to 50 m. The panel stays open with 75 m
        // picked, so the ring keeps showing the 75 m its Set would send
        // (the page tells the helm about the change).
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 40);
        await sync.SyncAsync(data);
        await sync.PreviewRadiusAsync(75);

        js.Ordered.Clear();
        data.Apply("navigation.anchor.maxRadius", 50.0);
        await sync.SyncAsync(data);

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo("radius:50,radius:75");
    }

    [Test]
    public async Task Radius_Cleared_While_Previewing_Hides_The_Ring()
    {
        // Re-dropped elsewhere (one delta, the radius goes): the pin is
        // "Radius not set" and no preview is drawn; the page closes the
        // panel.
        var (sync, js, _, _) = NewSync();
        var data = WithAnchor(54.5, 11.2, 40);
        await sync.SyncAsync(data);
        await sync.PreviewRadiusAsync(75);

        js.Ordered.Clear();
        data.ClearAnchorRadius();
        await sync.SyncAsync(data);

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo($"radius:{Placeholder},incomplete:True");
    }

    [Test]
    public async Task Armed_Elsewhere_While_Previewing_Shows_The_Server_Radius()
    {
        // Another plotter arms the anchor while this one previews: the
        // ring shows what the server now watches, and the armed look is
        // pushed after the radius so no preview stays drawn as armed.
        var (sync, js, _, _) = NewSync();
        var data = Incomplete(54.5, 11.2);
        await sync.SyncAsync(data);
        await sync.PreviewRadiusAsync(42);

        js.Ordered.Clear();
        data.Apply("navigation.anchor.maxRadius", 50.0);
        await sync.SyncAsync(data);

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo("radius:50,incomplete:False");
    }

    [Test]
    public async Task Armed_Elsewhere_At_The_Placeholder_Radius_Still_Replaces_The_Preview()
    {
        // The preview ring is drawn over the 30 m placeholder. Armed
        // elsewhere at exactly 30 m: no radius changed, but the ring must
        // be put back to 30 m before it takes the armed look.
        var (sync, js, _, _) = NewSync();
        var data = Incomplete(54.5, 11.2);
        await sync.SyncAsync(data);
        await sync.PreviewRadiusAsync(42);

        js.Ordered.Clear();
        data.Apply("navigation.anchor.maxRadius", Placeholder);
        await sync.SyncAsync(data);

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo($"radius:{Placeholder},incomplete:False");
    }

    [Test]
    public async Task Armed_Elsewhere_Drops_The_Preview_For_Good()
    {
        // While our own panel can't close (a PUT in flight), the anchor
        // is armed elsewhere and then changed again: the stale preview
        // must not come back over the armed ring.
        var (sync, js, _, _) = NewSync();
        var data = Incomplete(54.5, 11.2);
        await sync.SyncAsync(data);
        await sync.PreviewRadiusAsync(42);
        data.Apply("navigation.anchor.maxRadius", 50.0);
        await sync.SyncAsync(data);

        js.Ordered.Clear();
        data.Apply("navigation.anchor.maxRadius", 60.0);
        await sync.SyncAsync(data);
        sync.InvalidateDrawn();
        await sync.SyncAsync(data);

        await Assert.That(string.Join(",", js.Ordered)).IsEqualTo("radius:60,position:54.5:11.2,radius:60");
    }
}

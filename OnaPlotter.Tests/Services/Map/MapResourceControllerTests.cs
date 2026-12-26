using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins how waypoints, notes and regions are drawn, shown and hidden.
/// </summary>
public class MapResourceControllerTests
{
    /// <summary>What was drawn and taken off, in both layers.</summary>
    private sealed class FakeLayers : IWaypointLayer, INotesRegionsLayer
    {
        public List<(string id, string? createdAtIso, bool isMob, bool isActive)> Waypoints { get; } = [];
        public List<string> WaypointRemoves { get; } = [];
        public List<string> Notes { get; } = [];
        public List<string> NoteRemoves { get; } = [];
        public int NoteClears { get; private set; }
        public List<string> Regions { get; } = [];
        public List<string> RegionRemoves { get; } = [];
        public int RegionClears { get; private set; }

        public void AddWaypointMarker(string id, double lat, double lon, string? name, string? createdAtIso,
            bool isMob, bool isActive)
        {
            FailIfBroken(id);
            Waypoints.Add((id, createdAtIso, isMob, isActive));
        }

        public void SetPositionFormat(CoordinateFormat format) { }
        public void SetUnits(UnitSystem units) { }
        public void RemoveWaypointMarker(string id) => WaypointRemoves.Add(id);

        public void AddNoteMarker(string id, double lat, double lon, string? title, string? description,
            string? createdAtIso)
        {
            FailIfBroken(id);
            Notes.Add(id);
        }

        public void RemoveNoteMarker(string id) => NoteRemoves.Add(id);
        public void ClearNotes() => NoteClears++;
        public void OpenNotePopup(string id) { }

        /// <summary>The resource that cannot be drawn.</summary>
        public string? Broken { get; init; }

        public void AddRegion(RegionSpec region)
        {
            FailIfBroken(region.Id);
            Regions.Add(region.Id);
        }

        private void FailIfBroken(string id)
        {
            if (id == Broken) throw new InvalidOperationException("chart broke");
        }

        public void RemoveRegion(string id) => RegionRemoves.Add(id);
        public void ClearRegions() => RegionClears++;
        public void FocusRegion(string id, OnaPlotter.Engine.FitInsets insets) { }

        public void SetCirclePreview(double lat, double lon, double radiusMeters) { }
        public void ClearCirclePreview() { }
    }

    private static SignalkRegion Region(string id) =>
        new() { Id = id, OuterRings = [[[47.4, 8.5], [47.5, 8.5], [47.5, 8.6]]] };

    [Test]
    public async Task RedrawRegion_WithoutAValidOutline_TakesItOffTheChart()
    {
        var layers = new FakeLayers();
        var ctrl = NewController(layers);

        ctrl.RedrawRegion(Region("r1"));
        ctrl.RedrawRegion(new SignalkRegion { Id = "r2" });

        await Assert.That(layers.RegionRemoves).IsEquivalentTo(new[] { "r1", "r2" });
        await Assert.That(layers.Regions).IsEquivalentTo(new[] { "r1" });
    }

    [Test]
    [Arguments("w1", "Show waypoint w1")]
    [Arguments("n1", "Show note n1")]
    [Arguments("r1", "Show region r1")]
    public async Task DrawAll_Draws_The_Rest_When_One_Cannot_Be_Drawn(string broken, string told)
    {
        var layers = new FakeLayers { Broken = broken };
        List<string> failures = [];
        var ctrl = NewController(layers, failures: failures);

        ctrl.DrawAll(
            [new() { Id = "w1", Latitude = 47, Longitude = 8 }, ActiveMob("mob", createdAt: null)],
            [Note("n1"), Note("n2")],
            [Region("r1"), Region("r2")]);

        string[] all = ["w1", "mob", "n1", "n2", "r1", "r2"];
        await Assert.That(layers.Waypoints.Select(w => w.id).Concat(layers.Notes).Concat(layers.Regions))
            .IsEquivalentTo(all.Where(id => id != broken));
        await Assert.That(failures).IsEquivalentTo([told]);
    }

    private static SignalkNote Note(string id) =>
        new() { Id = id, Position = new() { Latitude = 47, Longitude = 8 } };

    [Test]
    public async Task DrawAll_Pushes_Each_Resource_Type()
    {
        var layers = new FakeLayers();
        var ctrl = NewController(layers);
        var waypoints = new[]
        {
            new SignalkWaypoint { Id = "w1", Name = "WP1", Latitude = 47.0, Longitude = 8.0 },
        };
        var notes = new[]
        {
            new SignalkNote { Id = "n1", Title = "Note", Position = new NotePosition { Latitude = 47.5, Longitude = 8.5 } },
        };
        var regions = new[]
        {
            Region("r1"),
        };

        ctrl.DrawAll(waypoints, notes, regions);

        await Assert.That(layers.Waypoints.Count).IsEqualTo(1);
        await Assert.That(layers.Notes.Count).IsEqualTo(1);
        await Assert.That(layers.Regions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task DrawAll_Skips_Waypoints_Without_Position()
    {
        // Defensive: GetAllAsync usually filters but we re-check.
        var layers = new FakeLayers();
        var ctrl = NewController(layers);
        var waypoints = new[]
        {
            new SignalkWaypoint { Id = "w1", Name = "no pos" },
            new SignalkWaypoint { Id = "w2", Latitude = 47.0, Longitude = 8.0 },
        };

        ctrl.DrawAll(waypoints, [], []);

        await Assert.That(layers.Waypoints.Count).IsEqualTo(1);
        await Assert.That(layers.Waypoints[0].id).IsEqualTo("w2");
    }

    [Test]
    public async Task SetNotesVisible_True_Pushes_Markers()
    {
        var layers = new FakeLayers();
        var ctrl = NewController(layers);
        var notes = new[]
        {
            new SignalkNote { Id = "n1", Title = "A", Position = new NotePosition { Latitude = 1, Longitude = 2 } },
            new SignalkNote { Id = "n2", Title = "B", Position = new NotePosition { Latitude = 3, Longitude = 4 } },
        };

        ctrl.SetNotesVisible(true, notes);

        await Assert.That(layers.Notes.Count).IsEqualTo(2);
        await Assert.That(ctrl.NotesVisible).IsTrue();
    }

    [Test]
    public async Task SetNotesVisible_False_Calls_Clear()
    {
        var layers = new FakeLayers();
        var ctrl = NewController(layers);

        ctrl.SetNotesVisible(false, []);

        await Assert.That(layers.NoteClears).IsEqualTo(1);
        await Assert.That(ctrl.NotesVisible).IsFalse();
    }

    [Test]
    public async Task SetRegionsVisible_True_Pushes_Polygons()
    {
        var layers = new FakeLayers();
        var ctrl = NewController(layers);
        var regions = new[]
        {
            Region("r1"),
            Region("r2"),
        };

        ctrl.SetRegionsVisible(true, regions);

        await Assert.That(layers.Regions.Count).IsEqualTo(2);
        await Assert.That(ctrl.RegionsVisible).IsTrue();
    }

    [Test]
    public async Task SetRegionsVisible_False_Calls_Clear()
    {
        var layers = new FakeLayers();
        var ctrl = NewController(layers);

        ctrl.SetRegionsVisible(false, []);

        await Assert.That(layers.RegionClears).IsEqualTo(1);
        await Assert.That(ctrl.RegionsVisible).IsFalse();
    }

    // - Per-resource redraw (CRUD + delta path) --------------------

    [Test]
    public async Task RedrawWaypoint_RemovesThenAdds_ForwardingMobFlags()
    {
        // A rename of an active MOB waypoint must keep the pulsing MOB
        // icon: the redraw forwards isMob / isActive.
        var layers = new FakeLayers();
        var ctrl = NewController(layers);
        var wp = new SignalkWaypoint
        {
            Id = "w1", Name = "MOB 12:00", Latitude = 54.0, Longitude = 10.0,
            CreatedAt = new DateTime(2024, 12, 31, 12, 0, 0, DateTimeKind.Utc),
            IsMob = true, IsMobActive = true,
        };

        ctrl.RedrawWaypoint(wp);

        await Assert.That(layers.WaypointRemoves).IsEquivalentTo(new[] { "w1" });
        await Assert.That(layers.Waypoints.Count).IsEqualTo(1);
        var added = layers.Waypoints[0];
        await Assert.That(added.isMob).IsTrue();
        await Assert.That(added.isActive).IsTrue();
        await Assert.That(added.createdAtIso).IsEqualTo("2024-12-31T12:00:00.0000000Z");
    }

    [Test]
    public async Task RedrawWaypoint_WithoutPosition_DoesNothing()
    {
        var layers = new FakeLayers();
        var ctrl = NewController(layers);

        ctrl.RedrawWaypoint(new SignalkWaypoint { Id = "w1" });

        await Assert.That(layers.WaypointRemoves.Count).IsEqualTo(0);
        await Assert.That(layers.Waypoints.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RedrawNote_HiddenLayer_IsSkipped()
    {
        // An edit while notes are hidden must not pop the marker back.
        var layers = new FakeLayers();
        var ctrl = NewController(layers);
        ctrl.SetNotesVisible(false, []);

        ctrl.RedrawNote(new SignalkNote
        {
            Id = "n1", Title = "T", Position = new NotePosition { Latitude = 1, Longitude = 2 },
        });

        await Assert.That(layers.Notes.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Drop_ForwardsToRemove()
    {
        var layers = new FakeLayers();
        var ctrl = NewController(layers);

        ctrl.DropWaypoint("w1");
        ctrl.DropNote("n1");
        ctrl.DropRegion("r1");

        await Assert.That(layers.WaypointRemoves).IsEquivalentTo(new[] { "w1" });
        await Assert.That(layers.NoteRemoves).IsEquivalentTo(new[] { "n1" });
        await Assert.That(layers.RegionRemoves).IsEquivalentTo(new[] { "r1" });
    }

    // --- MOB raise time --------------------------------------------
    //
    // An active MOB pin's time is what its pin label and popup print as "MOB
    // HH:MM:SS" and count T+ from.

    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static string Iso(DateTime utc) =>
        utc.ToString("o", System.Globalization.CultureInfo.InvariantCulture);

    private static MapResourceController NewController(FakeLayers layers,
        TimeProvider? clock = null, ServerNotificationStore? notifications = null,
        List<string>? failures = null)
    {
        clock ??= new FakeTimeProvider(new DateTimeOffset(Now));
        return new MapResourceController(
            new FakeMapLayers(MapLayers.Silent with { Waypoints = layers, NotesRegions = layers }),
            new MobRaiseTime(clock, notifications ?? new ServerNotificationStore(clock)),
            (_, what) => failures?.Add(what));
    }

    private static SignalkWaypoint ActiveMob(string id, DateTime? createdAt) => new()
    {
        Id = id, Name = "MOB", Latitude = 43.2, Longitude = -7.6, CreatedAt = createdAt,
        IsMob = true, IsMobActive = true, MobAlarmId = "srv-" + id,
    };

    [Test]
    public async Task ActiveMob_FromAnotherClient_ShowsTheElapsedTimeFromItsRaise()
    {
        // Real use case: a MOB pin raised 12 minutes ago by another
        // client, which keeps createdAt in feature.properties, reaches
        // this plotter through the resource API and is drawn now. The
        // chart must count T+12m from that raise, not T+0s from now.
        var raisedUtc = Now.AddMinutes(-12);
        var wire = JsonSerializer.Deserialize<SignalkWaypoint>($$"""
            { "name": "MOB", "feature": { "type": "Feature",
                "geometry": { "type": "Point", "coordinates": [-7.6, 43.2] },
                "properties": { "isMob": true, "isActive": true, "mobAlarmId": "srv-1",
                                "createdAt": "{{Iso(raisedUtc)}}" } } }
            """)!;
        var layers = new FakeLayers();

        NewController(layers).DrawAll([ResourceNormalizer.Waypoint("wp1", wire)], [], []);

        var pushed = DateTime.Parse(layers.Waypoints.Single().createdAtIso!, null,
            System.Globalization.DateTimeStyles.RoundtripKind);
        await Assert.That(pushed).IsEqualTo(raisedUtc);
        await Assert.That(Now - pushed).IsEqualTo(TimeSpan.FromMinutes(12));
    }

    [Test]
    public async Task ActiveMob_WithoutStamp_ShowsFirstSeen_ARedrawKeepsIt_PlainPinStaysBlank()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var layers = new FakeLayers();
        var ctrl = NewController(layers, clock);
        var mob = ActiveMob("m1", createdAt: null);
        var plain = new SignalkWaypoint { Id = "w1", Latitude = 43.0, Longitude = -7.0 };
        var cleared = new SignalkWaypoint { Id = "old", Latitude = 43.0, Longitude = -7.0, IsMob = true };

        ctrl.DrawAll([mob, plain, cleared], [], []);
        clock.Advance(TimeSpan.FromMinutes(5));
        // A redraw (rename, alarm-id rewrite) must not restart the counter.
        ctrl.RedrawWaypoint(mob);

        await Assert.That(layers.Waypoints[0].createdAtIso).IsEqualTo(Iso(Now));
        await Assert.That(layers.Waypoints[3].createdAtIso).IsEqualTo(Iso(Now));
        // Only an active MOB gets a raise time; other pins show a dash.
        await Assert.That(layers.Waypoints[1].createdAtIso).IsNull();
        await Assert.That(layers.Waypoints[2].createdAtIso).IsNull();
    }

    [Test]
    public async Task ActiveMob_WithoutStamp_ShowsTheServerNotificationRaiseTime()
    {
        // signalk-server stamps createdAt on the MOB notification it
        // raises; a pin paired with it by mobAlarmId takes that time.
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var store = new ServerNotificationStore(clock);
        store.Apply("notifications.mob.srv-m1", "emergency", "Person Overboard!", id: "srv-m1",
            status: new NotificationStatus(false, false, false, true),
            createdAt: Now.AddMinutes(-4));
        var layers = new FakeLayers();

        NewController(layers, clock, store).DrawAll([ActiveMob("m1", createdAt: null)], [], []);

        await Assert.That(layers.Waypoints.Single().createdAtIso).IsEqualTo(Iso(Now.AddMinutes(-4)));
    }

    [Test]
    public async Task ActiveMob_StampFromAFastClock_IsClampedToNow()
    {
        // A raising client whose clock runs 10 minutes fast: believing
        // it would hold the counter at T+0s for 10 minutes.
        var layers = new FakeLayers();
        var ctrl = NewController(layers);

        ctrl.DrawAll([ActiveMob("fast", Now.AddMinutes(10))], [], []);

        await Assert.That(layers.Waypoints.Single().createdAtIso).IsEqualTo(Iso(Now));
    }

    [Test]
    public async Task ClearedOrDroppedMob_IsForgotten_SoALaterServerStampAsksForNoRedraw()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var store = new ServerNotificationStore(clock);
        var raise = new MobRaiseTime(clock, store);
        var ctrl = new MapResourceController(new FakeMapLayers(MapLayers.Silent), raise, (_, _) => { });
        var redraws = new List<string>();
        raise.RaiseTimeChanged += redraws.Add;
        var cleared = ActiveMob("m1", createdAt: null);
        var dropped = ActiveMob("m2", createdAt: null);
        ctrl.DrawAll([cleared, dropped], [], []);

        cleared.IsMobActive = false;
        ctrl.RedrawWaypoint(cleared);
        ctrl.DropWaypoint("m2");
        foreach (var id in new[] { "srv-m1", "srv-m2" })
        {
            store.Apply("notifications.mob." + id, "emergency", "MOB", id: id,
                status: new NotificationStatus(false, false, false, true),
                createdAt: Now.AddMinutes(-4));
        }

        await Assert.That(redraws).IsEmpty();
    }
}

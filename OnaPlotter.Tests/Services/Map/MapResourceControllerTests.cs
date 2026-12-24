using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the marker batch + visibility toggle facade for waypoints,
/// notes, and regions.
/// </summary>
public class MapResourceControllerTests
{
    private sealed class FakeResourceJs : IMapResourceJs
    {
        public List<(string id, double? lat, double? lon, string? name, string? createdAtIso, bool isMob, bool isActive)> Waypoints { get; } = [];
        public List<string> WaypointRemoves { get; } = [];
        public List<(string id, double lat, double lon, string? title, string? desc, string? createdAtIso)> Notes { get; } = [];
        public List<string> NoteRemoves { get; } = [];
        public int NoteClears { get; private set; }
        public List<string> NoteOpens { get; } = [];
        public List<(string id, IReadOnlyList<double[][]> rings, string? title, string? desc,
                     bool isHazard, double areaSqM,
                     double? centerLat, double? centerLon, double? radiusMeters,
                     string? createdAtIso)> Regions { get; } = [];
        public List<string> RegionRemoves { get; } = [];
        public int RegionClears { get; private set; }
        public List<(string id, double[][] ring)> RegionFocus { get; } = [];
        public List<(double lat, double lon, double r)> CirclePreviews { get; } = [];
        public int CirclePreviewClears { get; private set; }
        /// <summary>Runs after every Add*Async: stands in for a store drain
        /// that lands in the interop await and mutates the caller's list.</summary>
        public Action? AfterAdd { get; set; }
        public Action? AfterWaypointRemove { get; set; }

        public Task AddWaypointMarkerAsync(string id, double? lat, double? lon, string? name,
            string? createdAtIso, bool isMob, bool isActive)
        {
            Waypoints.Add((id, lat, lon, name, createdAtIso, isMob, isActive));
            AfterAdd?.Invoke();
            return Task.CompletedTask;
        }

        public Task RemoveWaypointMarkerAsync(string id)
        {
            WaypointRemoves.Add(id);
            AfterWaypointRemove?.Invoke();
            return Task.CompletedTask;
        }

        public Task AddNoteMarkerAsync(string id, double lat, double lon, string? title, string? description, string? createdAtIso)
        {
            Notes.Add((id, lat, lon, title, description, createdAtIso));
            AfterAdd?.Invoke();
            return Task.CompletedTask;
        }

        public Task RemoveNoteMarkerAsync(string id)
        {
            NoteRemoves.Add(id);
            return Task.CompletedTask;
        }

        public Task ClearNotesAsync() { NoteClears++; return Task.CompletedTask; }
        public Task OpenNotePopupAsync(string id) { NoteOpens.Add(id); return Task.CompletedTask; }

        public Task AddRegionAsync(string id, IReadOnlyList<double[][]> rings,
            string? title, string? description, bool isHazard,
            double areaSqM,
            double? centerLat, double? centerLon, double? radiusMeters,
            string? createdAtIso)
        {
            Regions.Add((id, rings, title, description, isHazard, areaSqM,
                         centerLat, centerLon, radiusMeters, createdAtIso));
            AfterAdd?.Invoke();
            return Task.CompletedTask;
        }

        public Task RemoveRegionAsync(string id)
        {
            RegionRemoves.Add(id);
            return Task.CompletedTask;
        }

        public Task ClearRegionsAsync() { RegionClears++; return Task.CompletedTask; }

        public Task FocusRegionAsync(string id, double[][] firstRing, OnaPlotter.Engine.FitInsets insets)
        {
            RegionFocus.Add((id, firstRing));
            return Task.CompletedTask;
        }

        public Task SetCirclePreviewAsync(double lat, double lon, double radiusMeters)
        {
            CirclePreviews.Add((lat, lon, radiusMeters));
            return Task.CompletedTask;
        }

        public Task ClearCirclePreviewAsync() { CirclePreviewClears++; return Task.CompletedTask; }
    }

    private static SignalkRegion Region(string id) =>
        new() { Id = id, OuterRings = [[[47.4, 8.5], [47.5, 8.5], [47.5, 8.6]]] };

    [Test]
    public async Task RedrawRegion_WithoutAValidOutline_TakesItOffTheChart()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);

        await ctrl.RedrawRegionAsync(Region("r1"));
        await ctrl.RedrawRegionAsync(new SignalkRegion { Id = "r2" });

        await Assert.That(js.RegionRemoves).IsEquivalentTo(new[] { "r1", "r2" });
        await Assert.That(js.Regions.Select(r => r.id).ToArray()).IsEquivalentTo(new[] { "r1" });
    }

    [Test]
    public async Task DrawAll_Pushes_Each_Resource_Type()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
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

        await ctrl.DrawAllAsync(waypoints, notes, regions);

        await Assert.That(js.Waypoints.Count).IsEqualTo(1);
        await Assert.That(js.Notes.Count).IsEqualTo(1);
        await Assert.That(js.Regions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task DrawAll_Skips_Waypoints_Without_Position()
    {
        // Defensive: GetAllAsync usually filters but we re-check.
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        var waypoints = new[]
        {
            new SignalkWaypoint { Id = "w1", Name = "no pos" },
            new SignalkWaypoint { Id = "w2", Latitude = 47.0, Longitude = 8.0 },
        };

        await ctrl.DrawAllAsync(waypoints, [], []);

        await Assert.That(js.Waypoints.Count).IsEqualTo(1);
        await Assert.That(js.Waypoints[0].id).IsEqualTo("w2");
    }

    [Test]
    public async Task SetNotesVisible_True_Pushes_Markers()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        var notes = new[]
        {
            new SignalkNote { Id = "n1", Title = "A", Position = new NotePosition { Latitude = 1, Longitude = 2 } },
            new SignalkNote { Id = "n2", Title = "B", Position = new NotePosition { Latitude = 3, Longitude = 4 } },
        };

        await ctrl.SetNotesVisibleAsync(true, notes);

        await Assert.That(js.Notes.Count).IsEqualTo(2);
        await Assert.That(ctrl.NotesVisible).IsTrue();
    }

    [Test]
    public async Task SetNotesVisible_False_Calls_Clear()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);

        await ctrl.SetNotesVisibleAsync(false, []);

        await Assert.That(js.NoteClears).IsEqualTo(1);
        await Assert.That(ctrl.NotesVisible).IsFalse();
    }

    [Test]
    public async Task SetRegionsVisible_True_Pushes_Polygons()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        var regions = new[]
        {
            Region("r1"),
            Region("r2"),
        };

        await ctrl.SetRegionsVisibleAsync(true, regions);

        await Assert.That(js.Regions.Count).IsEqualTo(2);
        await Assert.That(ctrl.RegionsVisible).IsTrue();
    }

    [Test]
    public async Task SetRegionsVisible_False_Calls_Clear()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);

        await ctrl.SetRegionsVisibleAsync(false, []);

        await Assert.That(js.RegionClears).IsEqualTo(1);
        await Assert.That(ctrl.RegionsVisible).IsFalse();
    }

    // - Per-resource redraw (CRUD + delta path) --------------------

    [Test]
    public async Task RedrawWaypoint_RemovesThenAdds_ForwardingMobFlags()
    {
        // A rename of an active MOB waypoint must keep the pulsing MOB
        // icon: the redraw forwards isMob / isActive.
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        var wp = new SignalkWaypoint
        {
            Id = "w1", Name = "MOB 12:00", Latitude = 54.0, Longitude = 10.0,
            CreatedAt = new DateTime(2024, 12, 31, 12, 0, 0, DateTimeKind.Utc),
            IsMob = true, IsMobActive = true,
        };

        await ctrl.RedrawWaypointAsync(wp);

        await Assert.That(js.WaypointRemoves).IsEquivalentTo(new[] { "w1" });
        await Assert.That(js.Waypoints.Count).IsEqualTo(1);
        var added = js.Waypoints[0];
        await Assert.That(added.isMob).IsTrue();
        await Assert.That(added.isActive).IsTrue();
        await Assert.That(added.createdAtIso).IsEqualTo("2024-12-31T12:00:00.0000000Z");
    }

    [Test]
    public async Task RedrawWaypoint_WithoutPosition_DoesNothing()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);

        await ctrl.RedrawWaypointAsync(new SignalkWaypoint { Id = "w1" });

        await Assert.That(js.WaypointRemoves.Count).IsEqualTo(0);
        await Assert.That(js.Waypoints.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RedrawNote_HiddenLayer_IsSkipped()
    {
        // An edit while notes are hidden must not pop the marker back.
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        await ctrl.SetNotesVisibleAsync(false, []);

        await ctrl.RedrawNoteAsync(new SignalkNote
        {
            Id = "n1", Title = "T", Position = new NotePosition { Latitude = 1, Longitude = 2 },
        });

        await Assert.That(js.Notes.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Drop_ForwardsToRemove()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);

        await ctrl.DropWaypointAsync("w1");
        await ctrl.DropNoteAsync("n1");
        await ctrl.DropRegionAsync("r1");

        await Assert.That(js.WaypointRemoves).IsEquivalentTo(new[] { "w1" });
        await Assert.That(js.NoteRemoves).IsEquivalentTo(new[] { "n1" });
        await Assert.That(js.RegionRemoves).IsEquivalentTo(new[] { "r1" });
    }

    // Use case: the Map page passes its live loadedWaypoints / loadedNotes /
    // loadedRegions, and its store-delta drains upsert into those lists
    // while the walk awaits JS interop. The walk must cover the items it
    // was given and not fault on the mutation.
    private static List<SignalkWaypoint> Waypoints(int n) =>
        [.. Enumerable.Range(0, n).Select(i => new SignalkWaypoint { Id = $"w{i}", Latitude = 47.0, Longitude = 8.0 + i })];
    private static List<SignalkNote> NoteList(int n) =>
        [.. Enumerable.Range(0, n).Select(i => new SignalkNote { Id = $"n{i}", Position = new NotePosition { Latitude = 47.0, Longitude = 8.0 + i } })];
    private static List<SignalkRegion> RegionList(int n) =>
        [.. Enumerable.Range(0, n).Select(i => Region($"r{i}"))];

    [Test]
    public async Task DrawAll_SourceListsMutatedMidWalk_DrawsTheSnapshot()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        var waypoints = Waypoints(3);
        var notes = NoteList(3);
        var regions = RegionList(3);
        int added = 0;
        js.AfterAdd = () =>
        {
            added++;
            // Upsert of an existing id (indexer set) and an insert both
            // bump List<T>'s version.
            waypoints[0] = new SignalkWaypoint { Id = "w0", Latitude = 1, Longitude = 1 };
            waypoints.Add(new SignalkWaypoint { Id = $"late-w{added}", Latitude = 1, Longitude = 1 });
            notes.Add(new SignalkNote { Id = $"late-n{added}", Position = new NotePosition { Latitude = 1, Longitude = 1 } });
            if (regions.Count > 0) regions.RemoveAt(regions.Count - 1);
        };

        await ctrl.DrawAllAsync(waypoints, notes, regions);

        await Assert.That(js.Waypoints.Select(w => w.id).ToArray()).IsEquivalentTo(new[] { "w0", "w1", "w2" });
        await Assert.That(js.Notes.Select(n => n.id).ToArray()).IsEquivalentTo(new[] { "n0", "n1", "n2" });
        await Assert.That(js.Regions.Select(r => r.id).ToArray()).IsEquivalentTo(new[] { "r0", "r1", "r2" });
    }

    [Test]
    public async Task SetNotesVisible_SourceListMutatedMidWalk_DrawsTheSnapshot()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        var notes = NoteList(3);
        js.AfterAdd = () => notes.Add(new SignalkNote { Id = "late", Position = new NotePosition { Latitude = 1, Longitude = 1 } });

        await ctrl.SetNotesVisibleAsync(true, notes);

        await Assert.That(js.Notes.Select(n => n.id).ToArray()).IsEquivalentTo(new[] { "n0", "n1", "n2" });
    }

    [Test]
    public async Task SetRegionsVisible_SourceListMutatedMidWalk_DrawsTheSnapshot()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        var regions = RegionList(3);
        js.AfterAdd = () => regions.Add(Region("late"));

        await ctrl.SetRegionsVisibleAsync(true, regions);

        await Assert.That(js.Regions.Select(r => r.id).ToArray()).IsEquivalentTo(new[] { "r0", "r1", "r2" });
    }

    [Test]
    public async Task What_Is_Dropped_While_A_Batch_Is_Drawn_Stays_Off_The_Chart()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        js.AfterAdd = () =>
        {
            js.AfterAdd = null;
            ctrl.DropWaypointAsync("w1");
            ctrl.DropNoteAsync("n1");
            ctrl.DropRegionAsync("r1");
        };

        await ctrl.DrawAllAsync(Waypoints(3), NoteList(3), RegionList(3));

        await Assert.That(js.Waypoints.Select(w => w.id)).IsEquivalentTo(["w0", "w2"]);
        await Assert.That(js.Notes.Select(n => n.id)).IsEquivalentTo(["n0", "n2"]);
        await Assert.That(js.Regions.Select(r => r.id)).IsEquivalentTo(["r0", "r2"]);
    }

    [Test]
    public async Task What_Changes_While_A_Batch_Is_Drawn_Is_Not_Drawn_As_It_Was()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        js.AfterAdd = () =>
        {
            js.AfterAdd = null;
            ctrl.RedrawNoteAsync(NoteList(2)[1]);
            ctrl.RedrawRegionAsync(new() { Id = "r1" });
        };

        await ctrl.DrawAllAsync([], NoteList(3), RegionList(3));

        await Assert.That(js.Notes.Select(n => n.id)).IsEquivalentTo(["n0", "n1", "n2"]);
        await Assert.That(js.Regions.Select(r => r.id)).IsEquivalentTo(["r0", "r2"]);
    }

    [Test]
    public async Task What_Was_Dropped_Before_A_Batch_Is_Drawn_With_It()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        await ctrl.DropNoteAsync("n1");

        await ctrl.SetNotesVisibleAsync(true, NoteList(3));

        await Assert.That(js.Notes.Select(n => n.id)).IsEquivalentTo(["n0", "n1", "n2"]);
    }

    [Test]
    public async Task A_Layer_Hidden_While_It_Is_Drawn_Gets_Nothing_More()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        js.AfterAdd = () =>
        {
            js.AfterAdd = null;
            ctrl.SetNotesVisibleAsync(false, []);
            ctrl.SetRegionsVisibleAsync(false, []);
        };

        await ctrl.DrawAllAsync([], NoteList(3), RegionList(3));

        await Assert.That(js.Notes.Select(n => n.id)).IsEquivalentTo(["n0"]);
        await Assert.That(js.Regions).IsEmpty();
    }

    [Test]
    public async Task A_Mob_Deleted_While_The_Chart_Is_Reset_Stays_Off_It()
    {
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        js.AfterWaypointRemove = () =>
        {
            js.AfterWaypointRemove = null;
            ctrl.DropWaypointAsync("m1");
        };

        await ctrl.ResetActiveMobsAsync([ActiveMob("m1", Now), ActiveMob("m2", Now)]);

        await Assert.That(js.Waypoints.Select(w => w.id)).IsEquivalentTo(["m2"]);
    }

    // --- MOB raise time --------------------------------------------
    //
    // An active MOB pin's time is what waypointLayer.js's pin label and
    // popup print as "MOB HH:MM:SS" and count T+ from (format.js
    // mobElapsed over Date.now() minus this instant).

    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static string Iso(DateTime utc) =>
        utc.ToString("o", System.Globalization.CultureInfo.InvariantCulture);

    private static MapResourceController NewController(IMapResourceJs js,
        TimeProvider? clock = null, ServerNotificationStore? notifications = null)
    {
        clock ??= new FakeTimeProvider(new DateTimeOffset(Now));
        return new MapResourceController(js,
            new MobRaiseTime(clock, notifications ?? new ServerNotificationStore(clock)));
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
        var js = new FakeResourceJs();

        await NewController(js).DrawAllAsync([ResourceNormalizer.Waypoint("wp1", wire)], [], []);

        var pushed = DateTime.Parse(js.Waypoints.Single().createdAtIso!, null,
            System.Globalization.DateTimeStyles.RoundtripKind);
        await Assert.That(pushed).IsEqualTo(raisedUtc);
        await Assert.That(Now - pushed).IsEqualTo(TimeSpan.FromMinutes(12));
    }

    [Test]
    public async Task ActiveMob_WithoutStamp_ShowsFirstSeen_ARedrawKeepsIt_PlainPinStaysBlank()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var js = new FakeResourceJs();
        var ctrl = NewController(js, clock);
        var mob = ActiveMob("m1", createdAt: null);
        var plain = new SignalkWaypoint { Id = "w1", Latitude = 43.0, Longitude = -7.0 };
        var cleared = new SignalkWaypoint { Id = "old", Latitude = 43.0, Longitude = -7.0, IsMob = true };

        await ctrl.DrawAllAsync([mob, plain, cleared], [], []);
        clock.Advance(TimeSpan.FromMinutes(5));
        // A redraw (rename, alarm-id rewrite) must not restart the counter.
        await ctrl.RedrawWaypointAsync(mob);

        await Assert.That(js.Waypoints[0].createdAtIso).IsEqualTo(Iso(Now));
        await Assert.That(js.Waypoints[3].createdAtIso).IsEqualTo(Iso(Now));
        // Only an active MOB gets a raise time; other pins show a dash.
        await Assert.That(js.Waypoints[1].createdAtIso).IsNull();
        await Assert.That(js.Waypoints[2].createdAtIso).IsNull();
    }

    [Test]
    public async Task ActiveMob_WithoutStamp_ShowsTheServerNotificationRaiseTime()
    {
        // signalk-server stamps createdAt on the MOB notification it
        // raises; a pin paired with it by mobAlarmId takes that time.
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var store = new ServerNotificationStore(clock);
        store.Apply("notifications.mob.srv-m1", "emergency", "Person Overboard!", id: "srv-m1",
            status: new NotificationStatus(false, false, false, true, true),
            createdAt: Now.AddMinutes(-4));
        var js = new FakeResourceJs();

        await NewController(js, clock, store).DrawAllAsync([ActiveMob("m1", createdAt: null)], [], []);

        await Assert.That(js.Waypoints.Single().createdAtIso).IsEqualTo(Iso(Now.AddMinutes(-4)));
    }

    [Test]
    public async Task ActiveMob_StampFromAFastClock_IsClampedToNow()
    {
        // A raising client whose clock runs 10 minutes fast: believing
        // it would hold the counter at T+0s for 10 minutes.
        var js = new FakeResourceJs();
        var ctrl = NewController(js);

        await ctrl.DrawAllAsync([ActiveMob("fast", Now.AddMinutes(10))], [], []);

        await Assert.That(js.Waypoints.Single().createdAtIso).IsEqualTo(Iso(Now));
    }

    [Test]
    public async Task ClearedOrDroppedMob_IsForgotten_SoALaterServerStampAsksForNoRedraw()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var store = new ServerNotificationStore(clock);
        var raise = new MobRaiseTime(clock, store);
        var ctrl = new MapResourceController(new FakeResourceJs(), raise);
        var redraws = new List<string>();
        raise.RaiseTimeChanged += redraws.Add;
        var cleared = ActiveMob("m1", createdAt: null);
        var dropped = ActiveMob("m2", createdAt: null);
        await ctrl.DrawAllAsync([cleared, dropped], [], []);

        cleared.IsMobActive = false;
        await ctrl.RedrawWaypointAsync(cleared);
        await ctrl.DropWaypointAsync("m2");
        foreach (var id in new[] { "srv-m1", "srv-m2" })
        {
            store.Apply("notifications.mob." + id, "emergency", "MOB", id: id,
                status: new NotificationStatus(false, false, false, true, true),
                createdAt: Now.AddMinutes(-4));
        }

        await Assert.That(redraws).IsEmpty();
    }

    [Test]
    public async Task Reset_Re_Draws_Every_Resource_With_The_Active_Mob_First()
    {
        // A person in the water while the GL context is lost: their MOB
        // pin is the first marker the restored chart gets, then the other
        // waypoints (a cleared MOB among them), notes and regions; a
        // second reset sends the same.
        var js = new ChartCallRecorder();
        var created = new DateTime(2026, 7, 1, 14, 32, 7, DateTimeKind.Utc);
        var clock = new FakeTimeProvider(new DateTimeOffset(created.AddMinutes(3)));
        var ctrl = new MapResourceController(js.Surface<IMapResourceJs>(),
            new MobRaiseTime(clock, new ServerNotificationStore(clock)));
        SignalkWaypoint[] waypoints =
        [
            new() { Id = "w1", Name = "Harbour", Latitude = 47.0, Longitude = 8.0 },
            new() { Id = "old", Name = "MOB: 09:12:00", Latitude = 47.1, Longitude = 8.1, IsMob = true },
            new() { Id = "mob", Name = "MOB: 14:32:07", Latitude = 47.2, Longitude = 8.2, IsMob = true, IsMobActive = true, CreatedAt = created },
            new() { Id = "nopos", Name = "No fix" },
        ];
        SignalkNote[] notes = [new() { Id = "n1", Title = "Fuel", Position = new NotePosition { Latitude = 47.5, Longitude = 8.5 } }];
        var rocks = Region("r1");
        (rocks.Name, rocks.IsHazard) = ("Rocks", true);
        SignalkRegion[] regions = [rocks];

        var first = await js.CallsOf(() => Reset(ctrl, waypoints, notes, regions));
        var second = await js.CallsOf(() => Reset(ctrl, waypoints, notes, regions));

        await Assert.That(first.Select(w => w[..w.IndexOf('[')])).IsEquivalentTo(
            ["RemoveWaypointMarker", "AddWaypointMarker", "AddWaypointMarker", "AddWaypointMarker", "AddNoteMarker", "AddRegion"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Remove-then-add: drawn even by a layer that still holds the id.
        await Assert.That(first[0]).IsEqualTo("RemoveWaypointMarker[\"mob\"]");
        await Assert.That(first[1]).IsEqualTo(
            "AddWaypointMarker[\"mob\",47.2,8.2,\"MOB: 14:32:07\",\"2026-07-01T14:32:07.0000000Z\",true,true]");
        await Assert.That(first[2]).StartsWith("AddWaypointMarker[\"w1\"");
        await Assert.That(first[3]).StartsWith("AddWaypointMarker[\"old\"");
        await Assert.That(second).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The same markers a first draw sends, in a safety-first order.
        await Assert.That(first.Skip(1).Order()).IsEquivalentTo(
            (await js.CallsOf(() => ctrl.DrawAllAsync(waypoints, notes, regions))).Order(),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Reset_Leaves_Hidden_Notes_And_Regions_Hidden()
    {
        var js = new ChartCallRecorder();
        var ctrl = NewController(js.Surface<IMapResourceJs>());
        SignalkNote[] notes = [new() { Id = "n1", Position = new NotePosition { Latitude = 47.5, Longitude = 8.5 } }];
        SignalkRegion[] regions = [Region("r1")];
        SignalkWaypoint[] waypoints = [new() { Id = "w1", Latitude = 47.0, Longitude = 8.0 }];
        await ctrl.SetNotesVisibleAsync(false, notes);
        await ctrl.SetRegionsVisibleAsync(false, regions);

        var wire = await js.CallsOf(() => Reset(ctrl, waypoints, notes, regions));

        await Assert.That(wire.Length).IsEqualTo(1);
        await Assert.That(wire[0]).StartsWith("AddWaypointMarker[\"w1\"");
    }

    [Test]
    public async Task Reset_Walks_A_Snapshot_Of_The_Live_Lists()
    {
        // Same use case as DrawAll: a store delta upserts into the page's
        // list while the reset awaits interop.
        var js = new FakeResourceJs();
        var ctrl = NewController(js);
        var waypoints = Waypoints(3);
        js.AfterAdd = () => waypoints.Add(new SignalkWaypoint { Id = "late", Latitude = 1, Longitude = 1 });

        await ctrl.ResetRestAsync(waypoints, NoteList(1), RegionList(1));

        await Assert.That(js.Waypoints.Select(w => w.id)).IsEquivalentTo(["w0", "w1", "w2"]);
    }

    // Both steps of the page's reset, in its order.
    private static async Task Reset(MapResourceController ctrl, IEnumerable<SignalkWaypoint> waypoints,
        IEnumerable<SignalkNote> notes, IEnumerable<SignalkRegion> regions)
    {
        await ctrl.ResetActiveMobsAsync(waypoints);
        await ctrl.ResetRestAsync(waypoints, notes, regions);
    }
}

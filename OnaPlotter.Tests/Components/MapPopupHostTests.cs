using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Components.Map;
using OnaPlotter.Components.Map.Popups;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// <see cref="MapPopupHost"/>, the chart's popups: each popup kind renders
/// its content in a box marked with its <c>data-ona-popup</c> kind and the id
/// the engine places it by; its actions reach the page's callbacks, a
/// destructive one after a confirming second tap; the close button, Escape
/// and the actions that close it tell the engine; the waypoint tooltip; a box
/// the engine hides goes, and nothing shows after the engine detached or the
/// page left.
/// </summary>
public class MapPopupHostTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Control : IMapPopupControl
    {
        public List<int> Closes { get; } = [];
        public Action<int>? OnClosed { get; set; }
        public List<(double Lat, double Lon, double MinZoom)> Positions { get; } = [];

        public void Closed(int id)
        {
            Closes.Add(id);
            OnClosed?.Invoke(id);
        }

        public void ShowPosition(double lat, double lon, double minZoom) => Positions.Add((lat, lon, minZoom));
    }

    /// <summary>A clock that counts the timers not yet disposed.</summary>
    private sealed class CountingTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public int LiveTimers { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            LiveTimers++;
            return new Counted(this, base.CreateTimer(callback, state, dueTime, period));
        }

        private sealed class Counted(CountingTimeProvider clock, ITimer timer) : ITimer
        {
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);

            public void Dispose()
            {
                if (!_disposed) clock.LiveTimers--;
                _disposed = true;
                timer.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Rig : IDisposable
    {
        public Rig(UnitSystem? units = null)
        {
            Units = Ctx.ShowIn(units ?? UnitSystem.NauticalMetric);
            Ctx.Services.AddSingleton<TimeProvider>(Time);
            Ctx.Services.AddSingleton<ILogger<MapPopupHost>>(Log);
            Cut = Ctx.Render<MapPopupHost>(p => p.Add(x => x.Callbacks, Page));
            Host.Attach(Control);
        }

        public BunitContext Ctx { get; } = new();
        public FakeUnitPreferences Units { get; }
        public CountingTimeProvider Time { get; } = new(Now);
        public FakeMapPageCallbacks Page { get; } = new();
        public RecordingLogger<MapPopupHost> Log { get; } = new();
        public Control Control { get; } = new();
        public IRenderedComponent<MapPopupHost> Cut { get; }
        public MapPopupHost Host => Cut.Instance;

        public AngleSharp.Dom.IElement Show(MapAnchored content, int id = 7)
        {
            Host.Show(id, content);
            return Cut.Find($"[data-ona-anchor=\"{id}\"]");
        }

        public string Text(string selector) => Cut.Find(selector).TextContent.Trim();

        public void Dispose() => Ctx.Dispose();
    }

    private static AisVesselPayload Vessel(Func<AisVesselPayload, AisVesselPayload>? with = null)
    {
        var v = new AisVesselPayload
        {
            Context = "vessels.urn:mrn:imo:mmsi:211000001",
            Sog = new(5.2, Unit.Knots, 1),
            CogText = "212°M",
            HeadingText = "210°M",
            Range = new(1.23, Unit.NauticalMiles, 2),
            BearingText = "45°M",
            LastAisSeen = new DateTime(2026, 12, 21, 11, 58, 0, DateTimeKind.Utc),
        };
        return with is null ? v : with(v);
    }

    private static AisVesselStatic Identity(bool buddy = false, string? mmsi = "211000001", string? name = "Freya") => new()
    {
        Name = name,
        Mmsi = mmsi,
        Buddy = buddy,
        Title = name ?? mmsi ?? "?",
        Subtitle = "MMSI 211000001 · Sailing",
    };

    // --- AIS ------------------------------------------------------------------------------------

    [Test]
    public async Task The_Ais_Popup_Shows_The_Vessels_Numbers()
    {
        using var rig = new Rig();
        var box = rig.Show(new AisPopup(Vessel(v => v with { Cpa = new(0.42, Unit.NauticalMiles, 2), TcpaMin = 7.4, CpaThreat = Cpa.Threat.Alarm }),
            Identity(), "http://sk:3000/"));

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("ais");
        await Assert.That(box.ClassList).Contains("ona-popup");
        await Assert.That(box.ClassList).Contains("ais-popup");
        await Assert.That(box.QuerySelector(".ona-popup-close-button")).IsNull();
        await Assert.That(rig.Text(".ais-popup-title")).IsEqualTo("Freya");
        await Assert.That(box.QuerySelector(".ais-popup-flag")!.GetAttribute("src"))
            .IsEqualTo("http://sk:3000/signalk/v2/api/resources/flags/mmsi/211000001");
        await Assert.That(rig.Text(".ais-popup-subtitle")).IsEqualTo("MMSI 211000001 · Sailing");
        await Assert.That(box.QuerySelector(".ais-popup-cpa-danger")!.TextContent).IsEqualTo("0.42nm in 7min");
        var rows = box.QuerySelectorAll(".popup-table tr").Select(r => r.TextContent.Trim()).ToArray();
        await Assert.That(rows).IsEquivalentTo(new[]
        {
            "CPA0.42nm in 7min", "SOG5.2 kn", "COG212°M", "HDG210°M", "Dist1.23 nm", "BRG45°M", "Last11:58 (2 min ago)",
        }, CollectionOrdering.Matching);
        await Assert.That(box.QuerySelectorAll(".ais-popup-extern").Select(a => a.GetAttribute("href") ?? "").ToArray())
            .IsEquivalentTo(new[]
            {
                "https://www.marinetraffic.com/en/ais/details/ships/mmsi:211000001",
                "https://www.vesselfinder.com/vessels?name=211000001",
            }, CollectionOrdering.Matching);
        await Assert.That(rig.Text(".ais-popup-buddy")).IsEqualTo("☆ Add buddy");
    }

    [Test]
    public async Task The_Age_In_The_Ais_Popup_Goes_On_Without_A_Push()
    {
        using var rig = new Rig();
        rig.Show(new AisPopup(Vessel(), Identity(), null));
        string Last() => rig.Cut.FindAll(".popup-table tr")[^1].TextContent.Trim();
        await Assert.That(Last()).IsEqualTo("Last11:58 (2 min ago)");

        rig.Time.Advance(TimeSpan.FromMinutes(1));

        rig.Cut.WaitForAssertion(() =>
        {
            if (Last() != "Last11:58 (3 min ago)") throw new InvalidOperationException(Last());
        });
    }

    [Test]
    public async Task Only_A_Shown_Age_Keeps_A_Timer_And_It_Stops_With_The_Popup()
    {
        using var rig = new Rig();
        rig.Show(new AisPopup(Vessel(v => v with { LastAisSeen = null }), Identity(), null));
        await Assert.That(rig.Time.LiveTimers).IsEqualTo(0);

        // The same box: its target is heard, then the popup goes.
        rig.Host.Show(7, new AisPopup(Vessel(), Identity(), null));
        await Assert.That(rig.Time.LiveTimers).IsEqualTo(1);

        rig.Host.Show(7, new AisPopup(Vessel(v => v with { LastAisSeen = null }), Identity(), null));
        await Assert.That(rig.Time.LiveTimers).IsEqualTo(0);

        rig.Host.Show(7, new AisPopup(Vessel(), Identity(), null));
        rig.Host.Hide(7);
        await Assert.That(rig.Time.LiveTimers).IsEqualTo(0);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(rig.Log.Entries).IsEmpty();
    }

    [Test]
    public async Task The_Ais_Popup_Without_Fix_Or_Mmsi_Prints_Dashes_And_Offers_No_Lookups()
    {
        using var rig = new Rig();
        var box = rig.Show(new AisPopup(Vessel(v => v with { Sog = null, Range = null, BearingText = null, LastAisSeen = null }),
            Identity(mmsi: null, name: null) with { Title = "Radar 3", Subtitle = null }, null));

        var rows = box.QuerySelectorAll(".popup-table tr").Select(r => r.TextContent.Trim()).ToArray();
        await Assert.That(rows).IsEquivalentTo(new[] { "SOG-- kn", "COG212°M", "HDG210°M", "Dist-- nm", "BRG--°" }, CollectionOrdering.Matching);
        await Assert.That(box.QuerySelector(".ais-popup-buddy")).IsNull();
        await Assert.That(box.QuerySelector(".ais-popup-flag")).IsNull();
        await Assert.That(box.QuerySelector(".ais-popup-footer")).IsNull();
        await Assert.That(box.QuerySelector(".ais-popup-subtitle")).IsNull();
    }

    [Test]
    public async Task The_Ais_Popups_Links_Reach_The_Page()
    {
        using var rig = new Rig();
        var box = rig.Show(new AisPopup(Vessel(v => v with
        {
            ColregsLabel = "Crossing", ColregsRole = "Give way", ColregsGiveWay = true, Snoozable = true,
        }), Identity(buddy: true), null));

        await Assert.That(rig.Text(".ais-popup-colregs-role")).IsEqualTo("Give way");
        await Assert.That(box.QuerySelector(".ais-popup-colregs-give-way")).IsNotNull();
        box.QuerySelector(".ais-popup-buddy")!.Click();
        rig.Cut.Find(".ais-popup-snooze").Click();
        rig.Cut.Find(".ais-popup-colregs-help").Click();

        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[]
        {
            "buddy vessels.urn:mrn:imo:mmsi:211000001 211000001 Freya True",
            "snooze vessels.urn:mrn:imo:mmsi:211000001 Freya",
            "colregs",
        }, CollectionOrdering.Matching);
        await Assert.That(rig.Text(".ais-popup-buddy")).IsEqualTo("★ Remove buddy");
        // None of them closes it.
        await Assert.That(rig.Control.Closes).IsEmpty();
    }

    [Test]
    public async Task A_Closest_Approach_Without_Its_Time_Is_No_Row()
    {
        using var rig = new Rig();
        var box = rig.Show(new AisPopup(Vessel(v => v with { Cpa = new(0.42, Unit.NauticalMiles, 2) }), Identity(), null));

        await Assert.That(box.QuerySelectorAll(".popup-table tr").Select(r => r.TextContent)).DoesNotContain(t => t.StartsWith("CPA"));
    }

    [Test]
    public async Task A_Vessel_Without_A_Name_Is_Made_A_Buddy_Without_One()
    {
        using var rig = new Rig();
        rig.Show(new AisPopup(Vessel(), Identity(name: ""), null));

        rig.Cut.Find(".ais-popup-buddy").Click();

        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[] { "buddy vessels.urn:mrn:imo:mmsi:211000001 211000001  False" });
    }

    [Test]
    public async Task A_Flag_Goes_With_The_Mmsi_Of_Its_Box()
    {
        using var rig = new Rig();
        rig.Show(new AisPopup(Vessel(), Identity(), null));
        await Assert.That(rig.Cut.FindAll(".ais-popup-flag").Count).IsEqualTo(1);

        rig.Host.Show(7, new AisPopup(Vessel(), Identity(mmsi: null), null));

        await Assert.That(rig.Cut.FindAll(".ais-popup-flag")).IsEmpty();
    }

    [Test]
    public async Task A_Snoozed_Target_Offers_Unsnooze_With_The_Snoozes_End()
    {
        using var rig = new Rig();
        rig.Show(new AisPopup(Vessel(v => v with { SnoozedUntil = new DateTime(2026, 12, 21, 12, 30, 0, DateTimeKind.Utc) }), Identity(name: null), null));

        await Assert.That(rig.Text(".ais-popup-snoozed")).IsEqualTo("Snoozed until 12:30");
        rig.Cut.Find(".ais-popup-snooze").Click();
        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[] { "unsnooze vessels.urn:mrn:imo:mmsi:211000001 211000001" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Flag_Is_Hidden_Until_It_Loads_Known_The_Next_Time_And_Left_Out_Once_It_Failed()
    {
        using var rig = new Rig();
        AngleSharp.Dom.IElement? Flag(int id, string mmsi) =>
            rig.Show(new AisPopup(Vessel(), Identity(mmsi: mmsi), null), id).QuerySelector(".ais-popup-flag");

        await Assert.That(Flag(1, "211000001")!.GetAttribute("style")).IsEqualTo("visibility:hidden");
        rig.Cut.Find(".ais-popup-flag").TriggerEvent("onload", new Microsoft.AspNetCore.Components.Web.ProgressEventArgs());
        await Assert.That(rig.Cut.Find(".ais-popup-flag").GetAttribute("style")).IsNull();

        // Another vessel's popup starts over; that one has no flag.
        await Assert.That(Flag(2, "999000001")!.GetAttribute("style")).IsEqualTo("visibility:hidden");
        rig.Cut.Find(".ais-popup-flag").TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());
        await Assert.That(rig.Cut.FindAll(".ais-popup-flag")).IsEmpty();

        // Opened again, both are known at once.
        rig.Host.Hide(2);
        await Assert.That(Flag(3, "999000001")).IsNull();
        rig.Host.Hide(3);
        await Assert.That(Flag(4, "211000001")!.GetAttribute("style")).IsNull();
    }

    [Test]
    public async Task The_Flag_Cache_Forgets_The_Least_Recently_Used()
    {
        var cache = new FlagCache();
        for (int i = 0; i < FlagCache.Capacity; i++) cache.Set($"f{i}", loaded: i % 2 == 0);
        await Assert.That(cache.Find("f0")).IsTrue();
        cache.Set("f2", loaded: false);

        cache.Set("new", loaded: true);

        await Assert.That(cache.Find("f1")).IsNull();
        await Assert.That(cache.Find("f0")).IsTrue();
        await Assert.That(cache.Find("f2")).IsFalse();
        await Assert.That(cache.Find("new")).IsTrue();
    }

    [Test]
    public async Task A_Flag_Noted_Again_Counts_Once_And_As_Just_Used()
    {
        var cache = new FlagCache();
        cache.Set("a", loaded: false);
        cache.Set("b", loaded: true);
        cache.Set("a", loaded: true);

        for (int i = 2; i <= FlagCache.Capacity; i++) cache.Set($"f{i}", loaded: true);

        await Assert.That(cache.Find("b")).IsNull();
        await Assert.That(cache.Find("a")).IsTrue();
        // The next one out is the oldest that is left.
        cache.Set("g", loaded: true);
        cache.Set("h", loaded: true);
        await Assert.That(cache.Find("f2")).IsNull();
        await Assert.That(cache.Find("f3")).IsNull();
    }

    // --- Own boat ---------------------------------------------------------------------------------

    [Test]
    public async Task The_Own_Boat_Popup_Shows_The_Fix_And_The_Identity()
    {
        using var rig = new Rig();
        var fix = new FramePos(47.5, -8.25, null, null, 2.5, null, new FrameReadout(
            new DirectionReading(100 * Math.PI / 180, NorthReference.Magnetic), new DirectionReading(95 * Math.PI / 180, NorthReference.True)), PositionStale: true);
        var box = rig.Show(new OwnBoatPopup(fix, "230000000", "OH1234", "http://sk:3000"));

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("own-boat");
        await Assert.That(rig.Text(".ais-popup-title")).IsEqualTo("★ Own boat");
        var rows = box.QuerySelectorAll(".popup-table tr").Select(r => r.TextContent.Trim()).ToArray();
        await Assert.That(rows).IsEquivalentTo(new[]
        {
            "Pos47°30.000'N 008°15.000'W (last fix, not live)", "SOG4.9 kn", "COG95°T", "HDG100°M", "MMSI230000000", "CallOH1234",
        }, CollectionOrdering.Matching);
        await Assert.That(box.QuerySelector(".ais-popup-flag")!.GetAttribute("src"))
            .IsEqualTo("http://sk:3000/signalk/v2/api/resources/flags/mmsi/230000000");

        var bare = rig.Show(new OwnBoatPopup(new FramePos(1, 2, null, null, null, null, default), null, null, null), id: 8);
        var bareRows = bare.QuerySelectorAll(".popup-table tr").Select(r => r.TextContent.Trim()).ToArray();
        await Assert.That(bareRows).IsEquivalentTo(new[] { "Pos01°00.000'N 002°00.000'E", "SOG-- kn", "COG--°", "HDG--°" }, CollectionOrdering.Matching);
    }

    // --- Waypoints and MOBs ---------------------------------------------------------------------

    [Test]
    public async Task The_Waypoint_Popups_Actions_Reach_The_Page_And_Delete_Asks_Twice()
    {
        using var rig = new Rig();
        var box = rig.Show(new WaypointPopup("abcdef123456", "", 47.5, 8.5, "2026-12-20T09:05:00Z", false));

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("waypoint");
        await Assert.That(box.ClassList).Contains("resource-popup");
        await Assert.That(rig.Text(".resource-popup-title")).IsEqualTo("abcdef12");
        await Assert.That(rig.Text(".note-popup-meta code")).IsEqualTo("47°30.000'N 008°30.000'E");
        await Assert.That(rig.Cut.Find(".note-popup-meta").TextContent).Contains("Sun 2026-12-20 09:05");
        rig.Cut.Find(".waypoint-go-btn").Click();
        rig.Cut.Find(".waypoint-edit-btn").Click();
        rig.Cut.Find(".waypoint-share-btn").Click();

        rig.Cut.Find(".resource-delete-btn").Click();
        await Assert.That(rig.Text(".resource-delete-btn")).IsEqualTo("Really?");
        await Assert.That(rig.Cut.Find(".resource-delete-btn").ClassList).Contains("confirming");
        rig.Cut.Find(".resource-delete-btn").Click();

        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[]
        {
            "WaypointGoTo abcdef123456", "WaypointEdit abcdef123456", "WaypointShare abcdef123456",
            "DeleteWaypoint abcdef123456",
        }, CollectionOrdering.Matching);
        await Assert.That(rig.Text(".resource-delete-btn")).IsEqualTo("Delete");
    }

    [Test]
    public async Task A_Delete_Not_Confirmed_Within_Three_Seconds_Starts_Over()
    {
        using var rig = new Rig();
        rig.Show(new NotePopup("n1", "Anchorage", null, 47.5, 8.5, null));

        rig.Cut.Find(".resource-delete-btn").Click();
        rig.Time.Advance(TwoStepConfirm.Window);
        rig.Cut.WaitForState(() => rig.Text(".resource-delete-btn") == "Delete");
        rig.Cut.Find(".resource-delete-btn").Click();

        await Assert.That(rig.Page.Calls).IsEmpty();
        await Assert.That(rig.Text(".resource-delete-btn")).IsEqualTo("Really?");
    }

    [Test]
    public async Task A_Cleared_Mob_Says_So_And_Offers_Go_And_Share_Only()
    {
        using var rig = new Rig();
        var box = rig.Show(new WaypointPopup("mob1", "MOB 11:00", 47.5, 8.5, null, ClearedMob: true));

        await Assert.That(box.TextContent).Contains("cleared MOB");
        await Assert.That(box.TextContent).Contains("Created: —");
        await Assert.That(box.QuerySelectorAll(".note-popup-actions button").Select(b => b.TextContent).ToArray())
            .IsEquivalentTo(new[] { "Go", "Share" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Mob_Popup_Shows_Raise_Elapsed_Position_And_Mmsi_And_Go_Moves_The_Chart()
    {
        using var rig = new Rig();
        var box = rig.Show(new MobPopup("mob2", 47.5, -8.5, Now.AddSeconds(-125), "230000000"));

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("mob");
        await Assert.That(box.QuerySelector(".ona-popup-close-button")).IsNotNull();
        await Assert.That(rig.Text(".mob-popup-title")).IsEqualTo("MOB T+2m");
        var rows = box.QuerySelectorAll(".popup-table tr").Select(r => r.TextContent.Trim()).ToArray();
        await Assert.That(rows).IsEquivalentTo(new[] { "Time11:57:55", "Lat47°30.000'N", "Lon008°30.000'W", "MMSI230000000" }, CollectionOrdering.Matching);

        rig.Cut.Find(".mob-popup-go-btn").Click();
        rig.Cut.Find(".mob-popup-share-btn").Click();
        await Assert.That(rig.Control.Positions).IsEquivalentTo(new[] { (47.5, -8.5, MobPopupView.GoMinZoom) }, CollectionOrdering.Matching);
        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[] { "WaypointShare mob2" }, CollectionOrdering.Matching);
    }

    // --- Routes ---------------------------------------------------------------------------------

    [Test]
    public async Task A_Saved_Routes_Popup_Activates_Then_Closes_And_Edits_After_Closing()
    {
        using var rig = new Rig();
        rig.Control.OnClosed = id => rig.Page.Calls.Enqueue($"closed {id}");
        var box = rig.Show(new RoutePopup("abcdef123", null, 5, 22_863, false), id: 11);

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("route");
        await Assert.That(rig.Text(".route-popup-title")).IsEqualTo("Route abcdef12");
        await Assert.That(rig.Text(".route-popup-meta")).IsEqualTo("5 WP · 12.3 nm");
        rig.Cut.Find(".route-activate-btn").Click();
        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[] { "ActivateRouteById abcdef123", "closed 11" }, CollectionOrdering.Matching);
        await Assert.That(rig.Control.Closes).IsEquivalentTo(new[] { 11 }, CollectionOrdering.Matching);
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]")).IsEmpty();

        rig.Show(new RoutePopup("abcdef123", "Bermuda", 5, 22_863, false), id: 12);
        rig.Cut.Find(".route-edit-btn").Click();
        await Assert.That(rig.Control.Closes).IsEquivalentTo(new[] { 11, 12 }, CollectionOrdering.Matching);
        await Assert.That(rig.Page.Calls.TakeLast(2)).IsEquivalentTo(new[] { "closed 12", "EditRouteById abcdef123" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Saved_Route_Starts_At_The_Waypoint_The_Button_Named_When_It_Opened()
    {
        using var rig = new Rig();
        rig.Page.Nearest = 2;
        rig.Show(new RoutePopup("r1", "A", 5, 12, false), 1);
        // The boat sails on.
        rig.Page.Nearest = 3;

        var button = rig.Cut.FindAll(".route-activate-btn")[1];
        await Assert.That(button.TextContent.Trim()).IsEqualTo("From WP 3");
        button.Click();

        await Assert.That(rig.Page.Calls).Contains("StartRouteAt r1 2");
        await Assert.That(rig.Control.Closes).IsEquivalentTo(new[] { 1 });
    }

    [Test]
    public async Task Without_A_Position_A_Saved_Route_Starts_At_Its_Beginning_Only()
    {
        using var rig = new Rig();
        rig.Show(new RoutePopup("r1", "A", 5, 12, false), 1);

        await Assert.That(rig.Cut.FindAll(".route-activate-btn").Select(b => b.HasAttribute("disabled")))
            .IsEquivalentTo(new[] { false, true }, CollectionOrdering.Matching);

        // A tap the browser lets through starts nothing.
        rig.Cut.FindAll(".route-activate-btn")[1].Click();
        await Assert.That(rig.Page.Calls).DoesNotContain(c => c.StartsWith("Start"));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Points_Closes_The_Popup_And_Lists_Them(bool active)
    {
        using var rig = new Rig();
        rig.Show(new RoutePopup("r1", "A", 5, 12, active), 1);

        rig.Cut.Find(".route-points-btn").Click();

        await Assert.That(rig.Page.Calls).Contains("ShowRoutePoints r1");
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]")).IsEmpty();
    }

    [Test]
    public async Task An_Activation_That_Answers_Late_Closes_Its_Own_Popup_Only()
    {
        using var rig = new Rig();
        var answer = new TaskCompletionSource();
        rig.Page.Gate = answer.Task;
        rig.Show(new RoutePopup("r1", "A", 2, 1, false), 1);
        rig.Cut.Find(".route-activate-btn").Click();

        rig.Show(new RoutePopup("r2", "B", 2, 1, false), 2);
        await rig.Cut.InvokeAsync(answer.SetResult);

        await Assert.That(rig.Text(".route-popup-title")).IsEqualTo("B");
        await Assert.That(rig.Control.Closes).IsEmpty();
    }

    [Test]
    public async Task Only_A_Route_That_Is_Not_Followed_Is_Deleted_After_Confirming()
    {
        using var rig = new Rig();
        rig.Control.OnClosed = id => rig.Page.Calls.Enqueue($"closed {id}");
        rig.Show(new RoutePopup("r1", "Bermuda", 3, 2_000, true));

        await Assert.That(rig.Text(".route-popup-meta")).IsEqualTo("3 WP · 1.1 nm · active");
        rig.Page.TemporaryRoutes.Add("r1");
        rig.Show(new RoutePopup("r1", "Bermuda", 3, 2_000, true));
        await Assert.That(rig.Text(".route-popup-meta")).IsEqualTo("3 WP · 1.1 nm · active · temporary");
        await Assert.That(rig.Cut.FindAll(".route-activate-btn")).IsEmpty();
        await Assert.That(rig.Cut.FindAll(".route-delete-btn")).IsEmpty();
        await Assert.That(rig.Cut.FindAll(".route-popup-actions button").Select(b => b.TextContent.Trim()))
            .IsEquivalentTo(new[] { "Deactivate", "Points", "Edit" }, CollectionOrdering.Matching);
        rig.Cut.Find(".route-deactivate-btn").Click();
        rig.Show(new RoutePopup("r1", "Bermuda", 3, 2_000, false), 8);
        rig.Cut.Find(".route-delete-btn").Click();
        rig.Cut.Find(".route-delete-btn").Click();

        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[] { "closed 7", "DeactivateActiveRoute", "DeleteRouteById r1 temporary" }, CollectionOrdering.Matching);
        await Assert.That(rig.Control.Closes).IsEquivalentTo(new[] { 7 }, CollectionOrdering.Matching);
    }

    // --- Notes and regions ----------------------------------------------------------------------

    [Test]
    public async Task The_Note_Popup_Keeps_The_Descriptions_Lines_As_Text()
    {
        using var rig = new Rig();
        var box = rig.Show(new NotePopup("n1", null, "Holding <b>good</b>\nSand", 47.5, 8.5, "2026-12-20T09:05:00Z"));

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("note");
        await Assert.That(rig.Text(".resource-popup-title")).IsEqualTo("(untitled)");
        var body = rig.Cut.Find(".resource-popup-body");
        await Assert.That(body.InnerHtml).IsEqualTo("Holding &lt;b&gt;good&lt;/b&gt;<br>Sand");
        rig.Cut.Find(".note-go-btn").Click();
        rig.Cut.Find(".note-edit-btn").Click();
        rig.Cut.Find(".note-share-btn").Click();
        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[] { "NoteGoTo n1", "NoteEdit n1", "NoteShare n1" }, CollectionOrdering.Matching);
        rig.Cut.Find(".resource-delete-btn").Click();
        rig.Cut.Find(".resource-delete-btn").Click();
        await Assert.That(rig.Page.Calls).Contains("DeleteNote n1");
    }

    [Test]
    public async Task A_Description_That_Starts_With_A_Line_Break_Keeps_It()
    {
        using var rig = new Rig();

        rig.Show(new NotePopup("n1", null, "\nSand", 47.5, 8.5, null));

        await Assert.That(rig.Cut.Find(".resource-popup-body").InnerHtml).IsEqualTo("<br>Sand");
    }

    [Test]
    public async Task An_Open_Popup_Takes_Another_Position_Format()
    {
        using var rig = new Rig();
        rig.Cut.Render(p => p.Add(x => x.PositionFormat, CoordinateFormat.Dd));
        rig.Show(new WaypointTooltip("w", "W", 47.5, 8.5), 1);
        await Assert.That(rig.Cut.Markup).Contains("47.50000°N");

        rig.Cut.Render(p => p.Add(x => x.PositionFormat, CoordinateFormat.Ddm));

        await Assert.That(rig.Cut.Markup).Contains("47°30.000'N");
    }

    [Test]
    public async Task The_Region_Popup_Shows_Hazard_Area_Place_And_Creation_And_Edit_Closes_First()
    {
        using var rig = new Rig();
        rig.Control.OnClosed = id => rig.Page.Calls.Enqueue($"closed {id}");
        rig.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(2), "t", "t"));
        var box = rig.Show(new RegionPopup("g1", "Shoal", null, true, 24_000, 47.4, 8.55, 250.4, 47.4, 8.55, 32,
            "2026-04-01T14:32:00Z"));

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("region");
        await Assert.That(box.QuerySelector(".region-popup-hazard-bg")).IsNotNull();
        var meta = box.QuerySelectorAll(".region-popup-meta").Select(m => m.TextContent.Trim()).ToArray();
        await Assert.That(meta).IsEquivalentTo(new[]
        {
            "⚠ Hazard area", "Area: 2.4 ha", "Coords: 47°24.000'N 008°33.000'E, r 250 m", "Created: Wed 2026-04-01 16:32",
        }, CollectionOrdering.Matching);

        rig.Cut.Find(".region-edit-btn").Click();
        await Assert.That(rig.Control.Closes).IsEquivalentTo(new[] { 7 }, CollectionOrdering.Matching);
        await Assert.That(rig.Page.Calls).IsEquivalentTo(new[] { "closed 7", "EditRegion g1" }, CollectionOrdering.Matching);

        var polygon = rig.Show(new RegionPopup("g2", null, "Keep out", false, 500.5, null, null, null, 47.4, 8.55, 5, null), 9);
        await Assert.That(polygon.QuerySelectorAll(".region-popup-meta").Select(m => m.TextContent.Trim()).ToArray())
            .IsEquivalentTo(new[] { "Area: 501 m²", "Coords: 47°24.000'N 008°33.000'E, 5 vertices" }, CollectionOrdering.Matching);
        await Assert.That(rig.Text(".resource-popup-title")).IsEqualTo("(untitled)");
        polygon.QuerySelector(".resource-delete-btn")!.Click();
        rig.Cut.Find(".resource-delete-btn").Click();
        await Assert.That(rig.Page.Calls.Last()).IsEqualTo("DeleteRegion g2");
    }

    // --- Marks ----------------------------------------------------------------------------------

    [Test]
    public async Task A_Chart_Marks_Popup_Is_Laid_Out_As_An_Atons_And_Its_Texts_Are_Text()
    {
        using var rig = new Rig(UnitSystem.NauticalImperialUs);
        var box = rig.Show(new ChartMarkPopup(
            [new(S57Shape.WreckDanger, S57Class.Wrecks) { Name = "<b>Old</b>", DepthM = 1.8, Note = "<script>x</script>" }]));

        await Assert.That(rig.Text(".aton-popup strong")).IsEqualTo("<b>Old</b>");
        await Assert.That(rig.Text(".aton-popup-sub")).IsEqualTo("Wreck");
        await Assert.That(box.QuerySelectorAll(".popup-table tr").Select(r => r.TextContent.Trim()))
            .IsEquivalentTo(["Depth5.9 ft", "Note<script>x</script>"]);
        await Assert.That(box.QuerySelectorAll("b, script")).IsEmpty();
        await Assert.That(box.QuerySelector(".ona-popup-close-button")).IsNotNull();
    }

    [Test]
    public async Task The_Aton_Popup_Shows_The_Controllers_Text()
    {
        using var rig = new Rig();
        var box = rig.Show(new AtonPopup(new AtonPayload("atons.a", 54, 10, AtonSymbol.Cardinal, AtonSide.North, false, "Kiel N",
            "North cardinal", "MMSI 992111111")));

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("aton");
        await Assert.That(rig.Text(".aton-popup strong")).IsEqualTo("Kiel N");
        await Assert.That(rig.Text(".aton-popup-sub")).IsEqualTo("North cardinal");
        await Assert.That(rig.Text(".aton-popup-mmsi")).IsEqualTo("MMSI 992111111");
        await Assert.That(box.QuerySelector(".ona-popup-close-button")).IsNotNull();
    }

    [Test]
    public async Task The_Marine_Poi_Popup_Lists_Its_Tags_And_Links_Only_Web_Urls()
    {
        using var rig = new Rig();
        var tags = new Dictionary<string, string>
        {
            ["phone"] = "+49 431", ["operator"] = "Port of Kiel", ["fee"] = "", ["website"] = "javascript:alert(1)",
            ["contact:website"] = "https://kiel.de",
        };
        var box = rig.Show(new MarinePoiPopup(new MarinePoiPayload("w77", MarinePoiCategory.Fuel, 54, 10, "Kiel Fuel", tags)));

        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("marine-poi");
        await Assert.That(rig.Text(".marine-poi-popup strong")).IsEqualTo("Kiel Fuel");
        await Assert.That(rig.Text(".marine-poi-popup-sub")).IsEqualTo("Fuel");
        var rows = box.QuerySelectorAll(".marine-poi-popup-row").Select(r => r.TextContent.Trim()).ToArray();
        await Assert.That(rows).IsEquivalentTo(new[] { "Operator: Port of Kiel", "Phone: +49 431", "View on OSM" }, CollectionOrdering.Matching);
        await Assert.That(box.QuerySelector(".marine-poi-popup-source a")!.GetAttribute("href"))
            .IsEqualTo("https://www.openstreetmap.org/way/77");

        var unnamed = rig.Show(new MarinePoiPopup(new MarinePoiPayload("x1", MarinePoiCategory.DrinkingWater, 54, 10, null,
            new Dictionary<string, string> { ["website"] = " https://water.de " })), 9);
        await Assert.That(rig.Text(".marine-poi-popup strong")).IsEqualTo("DrinkingWater");
        await Assert.That(unnamed.QuerySelector(".marine-poi-popup-sub")).IsNull();
        await Assert.That(unnamed.QuerySelector(".marine-poi-popup-row a")!.GetAttribute("href")).IsEqualTo("https://water.de");
        await Assert.That(unnamed.QuerySelector(".marine-poi-popup-source")).IsNull();
    }

    // --- Tooltip and the host -------------------------------------------------------------------

    [Test]
    public async Task The_Waypoint_Tooltip_Shows_Name_And_Position_Beside_A_Popup()
    {
        using var rig = new Rig();
        rig.Show(new AtonPopup(new AtonPayload("atons.a", 54, 10, AtonSymbol.Cardinal, AtonSide.North, false, "Kiel N", null, null)), 1);
        var tip = rig.Show(new WaypointTooltip("wp123456789", "", 47.5, 8.5), 2);

        await Assert.That(tip.ClassList).Contains("ona-tooltip");
        await Assert.That(tip.ClassList).Contains("bearing-tooltip");
        await Assert.That(tip.GetAttribute("role")).IsEqualTo("tooltip");
        await Assert.That(rig.Text(".wp-tooltip-name")).IsEqualTo("wp123456");
        await Assert.That(rig.Text(".wp-tooltip-coords")).IsEqualTo("47°30.000'N 008°30.000'E");
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]").Count).IsEqualTo(1);

        rig.Host.Hide(2);
        await Assert.That(rig.Cut.FindAll(".ona-tooltip")).IsEmpty();
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]").Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_Route_Tooltips_Name_The_Waypoint_And_Mark_Its_Forecast()
    {
        using var rig = new Rig();
        var vertex = rig.Show(new RouteVertexTooltip("Run [3] · <b>Buoy</b>"), 1);
        await Assert.That(vertex.ClassList).Contains("bearing-tooltip");
        await Assert.That(vertex.TextContent.Trim()).IsEqualTo("Run [3] · <b>Buoy</b>");

        // The compact layout hides .route-wx-label (app.css).
        var wp = rig.Show(new RouteWaypointTooltip("r1", 2, "3 · Pier", "15:00 · 9 kn"), 2);
        await Assert.That(wp.ClassList).Contains("route-wp-tooltip");
        await Assert.That(wp.QuerySelector(".route-wx-label")!.TextContent).IsEqualTo(" · 15:00 · 9 kn");
        await Assert.That(System.Text.RegularExpressions.Regex.Replace(wp.TextContent.Trim(), @"\s+", " ")).IsEqualTo("3 · Pier · 15:00 · 9 kn");

        // How far it is as the tooltip opens; the forecast says when.
        rig.Page.Progress[2] = new(12.4 * 1852, 3600);
        await Assert.That(rig.Show(new RouteWaypointTooltip("r1", 2, "3 · Pier", "15:00 · 9 kn"), 4).TextContent.Trim())
            .StartsWith("3 · Pier · 12.4 nm").And.EndsWith("15:00 · 9 kn").And.DoesNotContain("ETA");
        string eta = rig.Time.GetLocalNow().AddHours(1).ToString("HH:mm");
        await Assert.That(rig.Show(new RouteWaypointTooltip("r1", 2, "3 · Pier", null), 5).TextContent.Trim())
            .IsEqualTo($"3 · Pier · 12.4 nm · ETA {eta}");
        // The next waypoint's text has the forecast in it.
        await Assert.That(rig.Show(new RouteWaypointTooltip("r1", 2, "Pier · 15:00 · 9 kn", null, TellsForecast: true), 6).TextContent.Trim())
            .IsEqualTo("Pier · 15:00 · 9 kn · 12.4 nm");
        rig.Page.Progress.Clear();

        var bare = rig.Show(new RouteWaypointTooltip("r1", 2, "3", null), 3);
        await Assert.That(bare.QuerySelector(".route-wx-label")).IsNull();
    }

    [Test]
    [Arguments("Rock <b>", "Rock <b>")]
    [Arguments("", "(untitled)")]
    [Arguments(null, "(untitled)")]
    public async Task The_Note_Tooltip_Shows_The_Title_As_Text(string? title, string expected)
    {
        using var rig = new Rig();
        var tip = rig.Show(new NoteTooltip(title), 1);
        await Assert.That(tip.ClassList.ToArray()).IsEquivalentTo(new[] { "ona-tooltip" });
        await Assert.That(tip.TextContent.Trim()).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("  ")]
    public async Task What_Has_No_Name_Is_Called_The_Same_In_Its_Popup_Dialog_And_Tooltip(string? blank)
    {
        using var rig = new Rig();
        (MapPopup Popup, string Title, string Label)[] all =
        [
            (new WaypointPopup("abcdef123456", blank ?? "", 0, 0, null, false), "abcdef12", "abcdef12"),
            (new RoutePopup("abcdef123456", blank, 2, 1, false), "Route abcdef12", "Route abcdef12"),
            (new NotePopup("n", blank, null, 0, 0, null), "(untitled)", "Note"),
            (new RegionPopup("g", blank, null, false, null, null, null, null, null, null, 0, null), "(untitled)", "Region"),
        ];
        foreach (var (popup, title, label) in all)
        {
            var box = rig.Show(popup);
            await Assert.That(rig.Text(".resource-popup-title, .route-popup-title")).IsEqualTo(title);
            await Assert.That(box.GetAttribute("aria-label")).IsEqualTo(label);
        }

        rig.Show(new WaypointTooltip("abcdef123456", blank ?? "", 0, 0), 2);
        await Assert.That(rig.Text(".wp-tooltip-name")).IsEqualTo("abcdef12");
        await Assert.That(rig.Show(new NoteTooltip(blank), 3).TextContent.Trim()).IsEqualTo("(untitled)");
    }

    [Test]
    [Arguments("Anchorage", "Anchorage")]
    [Arguments(null, "(untitled)")]
    [Arguments("", "(untitled)")]
    [Arguments("  ", "(untitled)")]
    public async Task A_Title_Of_A_Note_Or_Region_Is_Its_Own_Unless_Blank(string? title, string shown) =>
        await Assert.That(PopupText.Title(title)).IsEqualTo(shown);

    [Test]
    public async Task A_New_Popup_Replaces_The_Shown_One_And_A_Hide_Takes_Only_Its_Own_Id()
    {
        using var rig = new Rig();
        rig.Show(new RoutePopup("r1", "A", 2, 1, false), 1);
        rig.Show(new RoutePopup("r2", "B", 2, 1, false), 2);

        await Assert.That(rig.Cut.FindAll("[data-ona-popup]").Count).IsEqualTo(1);
        await Assert.That(rig.Text(".route-popup-title")).IsEqualTo("B");
        rig.Host.Hide(1);
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]").Count).IsEqualTo(1);
        rig.Host.Hide(2);
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]")).IsEmpty();
        await Assert.That(rig.Control.Closes).IsEmpty();
    }

    [Test]
    public async Task The_Close_Button_And_Escape_Close_The_Popup_And_Tell_The_Engine()
    {
        using var rig = new Rig();
        var box = rig.Show(new NotePopup("n1", "A", null, 1, 2, null), 3);
        var close = box.QuerySelector(".ona-popup-close-button")!;
        await Assert.That(close.GetAttribute("aria-label")).IsEqualTo("Close popup");
        await Assert.That(box.GetAttribute("role")).IsEqualTo("dialog");
        close.Click();

        rig.Show(new NotePopup("n2", "B", null, 1, 2, null), 4).KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        rig.Show(new NotePopup("n3", "C", null, 1, 2, null), 5).KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });

        // With a modifier it is the browser's, not the popup's.
        foreach (var e in new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs[]
                 {
                     new() { Key = "Escape", CtrlKey = true }, new() { Key = "Escape", AltKey = true },
                     new() { Key = "Escape", MetaKey = true },
                 })
            rig.Cut.Find("[data-ona-popup]").KeyDown(e);

        await Assert.That(rig.Control.Closes).IsEquivalentTo(new[] { 3, 4 }, CollectionOrdering.Matching);
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]").Count).IsEqualTo(1);
        await rig.Cut.InvokeAsync(rig.Host.ClosePopup);
        await Assert.That(rig.Control.Closes).IsEquivalentTo(new[] { 3, 4, 5 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Failing_Action_Is_Logged_And_Never_Thrown()
    {
        using var rig = new Rig();
        rig.Show(new AisPopup(Vessel(), Identity(), null));
        rig.Page.Throws = true;

        rig.Cut.Find(".ais-popup-buddy").Click();

        await Assert.That(rig.Log.Entries.Count).IsEqualTo(1);
        await Assert.That(rig.Log.Entries[0].Message).Contains("buddy");
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]").Count).IsEqualTo(1);
    }

    [Test]
    public async Task Without_A_Popup_There_Is_Nothing_To_Close_Or_Hide()
    {
        using var rig = new Rig();
        await Assert.That(rig.Host.PopupId).IsNull();
        rig.Show(new NoteTooltip("A"), 2);

        await rig.Cut.InvokeAsync(() => rig.Host.ClosePopup(null));
        rig.Host.Hide(9);

        await Assert.That(rig.Control.Closes).IsEmpty();
        await Assert.That(rig.Cut.FindAll(".ona-tooltip").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(typeof(ObjectDisposedException))]
    [Arguments(typeof(OperationCanceledException))]
    public async Task An_Action_Cut_Short_By_Leaving_Is_No_Error(Type left)
    {
        using var rig = new Rig();
        Exception thrown = left == typeof(ObjectDisposedException) ? new ObjectDisposedException("page") : new OperationCanceledException();

        await rig.Host.Call(_ => Task.FromException(thrown), "buddy");

        await Assert.That(rig.Log.Entries).IsEmpty();
    }

    private sealed record NoBox : MapAnchored;

    [Test]
    public async Task A_Change_That_Cannot_Be_Shown_Is_Logged()
    {
        using var rig = new Rig();

        rig.Host.Show(1, new NoBox());

        await Eventually.Is(() => rig.Log.Entries.Count == 1);
        await Assert.That(rig.Log.Entries.Single().Message).Contains("failed to show a change");
    }

    [Test]
    public async Task After_The_Engine_Detached_Or_The_Page_Left_Nothing_Shows()
    {
        using var rig = new Rig();
        rig.Show(new RoutePopup("r1", "A", 2, 1, false), 1);
        rig.Host.Detach(new Control());
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]").Count).IsEqualTo(1);

        rig.Host.Detach(rig.Control);
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]")).IsEmpty();

        // A tooltip alone goes too.
        rig.Host.Attach(rig.Control);
        rig.Show(new NoteTooltip("Sand"), 3);
        rig.Host.Detach(rig.Control);
        await Assert.That(rig.Cut.FindAll("[data-ona-anchor]")).IsEmpty();
        rig.Host.ShowPosition(1, 2, 15);
        await Assert.That(rig.Control.Positions).IsEmpty();

        rig.Host.Dispose();
        rig.Host.Show(2, new RoutePopup("r2", "B", 2, 1, false));
        await Assert.That(rig.Cut.FindAll("[data-ona-popup]")).IsEmpty();
    }

    [Test]
    public async Task Each_Popup_Kind_Has_Its_Chrome()
    {
        // The data-ona-popup kinds (domHookKinds.js POPUP), and each kind's
        // class, maxWidth and close button.
        (MapPopup Popup, MapPopupHost.Chrome Chrome)[] all =
        [
            (new OwnBoatPopup(default, null, null, null), new("own-boat", "ais-popup", 260, false, "Own boat")),
            (new AisPopup(Vessel(), Identity(), null), new("ais", "ais-popup", 420, false, "Freya")),
            (new RoutePopup("r", null, 0, 0, false), new("route", "route-popup", 320, true, "Route r")),
            (new WaypointPopup("w", "W", 0, 0, null, false), new("waypoint", "resource-popup", 320, false, "W")),
            (new MobPopup("m", 0, 0, Now, null), new("mob", "mob-popup", 280, true, "MOB")),
            (new NotePopup("n", null, null, 0, 0, null), new("note", "resource-popup", 320, true, "Note")),
            (new RegionPopup("g", null, null, false, null, null, null, null, null, null, 0, null),
                new("region", "resource-popup region-popup", 280, true, "Region")),
            (new AtonPopup(new AtonPayload("a", 0, 0, AtonSymbol.Unknown, AtonSide.None, false, "A", null, null)), new("aton", "", 300, true, "A")),
            (new MarinePoiPopup(new MarinePoiPayload("n1", MarinePoiCategory.Fuel, 0, 0, null, new Dictionary<string, string>())),
                new("marine-poi", "", 300, true, "Fuel")),
            (new ChartMarkPopup([new(S57Shape.BuoyCan, S57Class.BoyLat) { Name = "R2" }]), new("chart-mark", "", 300, true, "R2")),
            (new NotePopup("n", "Anchorage", null, 0, 0, null), new("note", "resource-popup", 320, true, "Anchorage")),
            (new RegionPopup("g", "Shoal", null, false, null, null, null, null, null, null, 0, null),
                new("region", "resource-popup region-popup", 280, true, "Shoal")),
            (new MarinePoiPopup(new MarinePoiPayload("n1", MarinePoiCategory.Fuel, 0, 0, "Pump", new Dictionary<string, string>())),
                new("marine-poi", "", 300, true, "Pump")),
        ];
        foreach (var (popup, chrome) in all)
            await Assert.That(MapPopupHost.ChromeOf(popup)).IsEqualTo(chrome);
    }

    [Test]
    public async Task A_Box_Whose_Popup_Changes_Kind_Takes_The_New_Chrome_And_Renders_Nothing_The_Engine_Writes()
    {
        using var rig = new Rig();
        rig.Show(new MobPopup("m", 0, 0, Now, null), 3);
        rig.Host.Show(3, new NotePopup("n", "A", null, 1, 2, null));

        var box = rig.Cut.Find("[data-ona-anchor=\"3\"]");
        await Assert.That(box.GetAttribute("class")).IsEqualTo("ona-popup resource-popup");
        await Assert.That(box.GetAttribute("data-ona-popup")).IsEqualTo("note");
        // glPopup.js's own: rendered here, a new popup would undo its place.
        foreach (var written in new[] { "style", "data-ona-placed", "data-ona-side" })
            await Assert.That(box.HasAttribute(written)).IsFalse();
    }

    [Test]
    public async Task The_Popup_Texts_Are_Formatted()
    {
        var utc = TimeZoneInfo.Utc;
        await Assert.That(PopupText.Ago(59.6)).IsEqualTo("60 s ago");
        await Assert.That(PopupText.Ago(3725)).IsEqualTo("1 h 2 min ago");
        await Assert.That(PopupText.Ago(-1)).IsNull();
        await Assert.That(PopupText.Ago(0)).IsEqualTo("0 s ago");
        await Assert.That(PopupText.Ago(60)).IsEqualTo("1 min ago");
        await Assert.That(PopupText.Ago(3600)).IsEqualTo("1 h 0 min ago");
        await Assert.That(PopupText.Truncate("Sand", 4)).IsEqualTo("Sand");
        await Assert.That(PopupText.Truncate("Sandy", 4)).IsEqualTo("Sand...");
        var twoAhead = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(2), "t", "t");
        await Assert.That(PopupText.LastSeen(null, Now, utc)).IsNull();
        await Assert.That(PopupText.LastSeen(new DateTime(2026, 12, 21, 13, 0, 0, DateTimeKind.Utc), Now, utc)).IsEqualTo("13:00");
        await Assert.That(PopupText.LastSeen(Now.UtcDateTime.AddMinutes(-3), Now, twoAhead))
            .IsEqualTo(PopupText.LocalHhMm(Now.UtcDateTime.AddMinutes(-3), twoAhead) + " (3 min ago)");
        await Assert.That(PopupText.LocalHhMm(new DateTime(2026, 5, 17, 11, 42, 13, DateTimeKind.Utc), twoAhead)).IsEqualTo("13:42");
        await Assert.That(PopupText.LocalHhMm(null, utc)).IsNull();
        await Assert.That(UnitSystem.NauticalMetric.Area(9_999.5)).IsEqualTo("10,000 m²");
        await Assert.That(UnitSystem.NauticalMetric.Area(2_000_000)).IsEqualTo("2.00 km²");
        await Assert.That(PopupText.CreatedLocal("", utc)).IsEqualTo("—");
        await Assert.That(PopupText.FlagUrl(null, "2 3")).IsEqualTo("/signalk/v2/api/resources/flags/mmsi/2%203");
        await Assert.That(PopupText.RegionCoords(null, null, null, null, null, 0, CoordinateFormat.Ddm, Unit.Meters)).IsNull();
    }

    [Test]
    [Arguments(17, "Sun")]
    [Arguments(18, "Mon")]
    [Arguments(19, "Tue")]
    [Arguments(20, "Wed")]
    [Arguments(21, "Thu")]
    [Arguments(22, "Fri")]
    [Arguments(23, "Sat")]
    public async Task A_Creation_Names_Its_Weekday(int day, string name) =>
        await Assert.That(PopupText.CreatedLocal($"2026-05-{day}T13:42:00Z", TimeZoneInfo.Utc))
            .IsEqualTo($"{name} 2026-05-{day} 13:42");

    [Test]
    [Arguments("n123", "https://www.openstreetmap.org/node/123")]
    [Arguments("w45", "https://www.openstreetmap.org/way/45")]
    [Arguments("r7", "https://www.openstreetmap.org/relation/7")]
    [Arguments("q1", null)]
    [Arguments("n", null)]
    [Arguments("", null)]
    public async Task Only_An_Osm_Id_Has_An_Osm_Page(string id, string? url) =>
        await Assert.That(PopupText.OsmUrl(id)).IsEqualTo(url);

    [Test]
    [Arguments("http://a.de", "https://b.de", "http://a.de")]
    [Arguments("HTTPS://a.de", null, "HTTPS://a.de")]
    [Arguments("", "https://b.de", "https://b.de")]
    [Arguments(null, "", null)]
    [Arguments(null, null, null)]
    [Arguments("www.a.de", "https://b.de", null)]
    [Arguments("ftp://a.de", null, null)]
    public async Task A_Pois_Website_Is_A_Web_Address_Or_None(string? website, string? contact, string? link)
    {
        var tags = new Dictionary<string, string>();
        if (website is not null) tags["website"] = website;
        if (contact is not null) tags["contact:website"] = contact;

        await Assert.That(PopupText.PoiWebsite(tags)).IsEqualTo(link);
    }

    // A circle or a polygon's middle, never a half of one.
    [Test]
    [Arguments(47.0, 8.0, null, "47.50000°N 008.50000°E, 4 vertices")]
    [Arguments(47.0, null, 250.0, "47.50000°N 008.50000°E, 4 vertices")]
    [Arguments(null, 8.0, 250.0, "47.50000°N 008.50000°E, 4 vertices")]
    public async Task A_Circle_Half_Given_Is_Placed_By_Its_Middle(double? lat, double? lon, double? radius, string text) =>
        await Assert.That(PopupText.RegionCoords(lat, lon, radius, 47.5, 8.5, 4, CoordinateFormat.Dd, Unit.Meters)).IsEqualTo(text);

    [Test]
    public async Task A_Middle_Without_A_Longitude_Is_No_Place() =>
        await Assert.That(PopupText.RegionCoords(null, null, null, 47.5, null, 4, CoordinateFormat.Dd, Unit.Meters)).IsNull();

    // --- The helm's units ------------------------------------------------------------------------

    [Test]
    public async Task Another_Unit_Changes_What_An_Open_Route_Popup_Says_Not_What_It_Does()
    {
        using var rig = new Rig();
        rig.Page.Nearest = 2;
        rig.Page.TemporaryRoutes.Add("r1");
        rig.Show(new RoutePopup("r1", "A", 5, 18_520, false));
        rig.Page.Nearest = 3;
        rig.Page.TemporaryRoutes.Clear();

        rig.Units.Set(UnitSystem.Metric);

        await Assert.That(rig.Text(".route-popup-meta")).IsEqualTo("5 WP · 18.5 km · temporary");
        await Assert.That(rig.Cut.FindAll(".route-activate-btn")[1].TextContent.Trim()).IsEqualTo("From WP 3");
    }

    [Test]
    public async Task In_Feet_And_Miles_The_Popups_Are_Too()
    {
        using var rig = new Rig(UnitSystem.ImperialUs);
        var ais = rig.Show(new AisPopup(Vessel(v => v with
        {
            Cpa = new(0.48, Unit.Miles, 2), TcpaMin = 7.4, Sog = new(6, Unit.MilesPerHour, 1), Range = null,
        }), Identity(), null));
        await Assert.That(ais.TextContent).Contains("0.48mi in 7min");
        await Assert.That(ais.TextContent).Contains("SOG6.0 mph");
        await Assert.That(ais.TextContent).Contains("Dist-- mi");

        var own = rig.Show(new OwnBoatPopup(new FramePos(47.5, -8.25, null, null, 2.5, null, default), null, null, null), 8);
        await Assert.That(own.TextContent).Contains("SOG5.6 mph");

        var region = rig.Show(new RegionPopup("g1", "Shoal", null, true, 24_000, 47.4, 8.55, 250.4, 47.4, 8.55, 32, null), 9);
        await Assert.That(region.TextContent).Contains("Area: 5.9 ac");
        await Assert.That(region.TextContent).Contains(", r 822 ft");

        var route = rig.Show(new RoutePopup("abc", "Bermuda", 5, 18_520, false), 10);
        await Assert.That(route.TextContent).Contains("5 WP · 11.5 mi");

        rig.Page.Progress[2] = new(12.4 * 1852, 3600);
        var waypoint = rig.Show(new RouteWaypointTooltip("r1", 2, "3 · Pier", null), 11);
        await Assert.That(waypoint.TextContent.Trim()).StartsWith("3 · Pier · 14.3 mi · ETA");
    }
}

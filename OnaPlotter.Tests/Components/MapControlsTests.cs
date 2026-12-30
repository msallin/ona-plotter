using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Map;
using OnaPlotter.Services.State;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit coverage for the bottom control bar. Focuses on the More menu
/// because it's the most stateful part and easy to regress - the dot
/// badge, active-item highlighting, backdrop dismiss, Race visibility,
/// Route button's active-during-edit state.
/// </summary>
public class MapControlsTests
{
    // MapControls' own parameter defaults cover the happy cruise case; the
    // test helper just forwards the optional configure callback.
    private static IRenderedComponent<MapControls> Render(Bunit.BunitContext ctx,
        Action<ComponentParameterCollectionBuilder<MapControls>>? configure = null, TimeProvider? time = null)
    {
        ctx.Services.AddSingleton<ChartHold>();
        ctx.Services.AddSingleton(time ?? TestClock.New());
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        return ctx.Render<MapControls>(p => configure?.Invoke(p));
    }

    /// <summary>Simulates the Map.razor parent that owns MoreMenuOpen
    /// state. Tests that exercise opening / closing the menu wire
    /// OnToggleMore through this helper so the parameter flip is
    /// applied to the rendered tree, matching how the real parent
    /// drives the controlled component.</summary>
    private sealed class MoreMenuController
    {
        public bool Open { get; private set; }
        public IRenderedComponent<MapControls> Cut { get; set; } = default!;
        public EventCallback Toggle => EventCallback.Factory.Create(this, () =>
        {
            Open = !Open;
            Cut.Render(p => p.Add(x => x.MoreMenuOpen, Open));
        });
    }

    private static IRenderedComponent<MapControls> RenderWithMoreController(
        Bunit.BunitContext ctx,
        out MoreMenuController controller,
        Action<ComponentParameterCollectionBuilder<MapControls>>? extra = null)
    {
        ctx.Services.AddSingleton<TimeProvider>(TestClock.New());
        var c = new MoreMenuController();
        var cut = ctx.Render<MapControls>(p =>
        {
            p.Add(x => x.MoreMenuOpen, false);
            p.Add(x => x.OnToggleMore, c.Toggle);
            extra?.Invoke(p);
        });
        c.Cut = cut;
        controller = c;
        return cut;
    }

    [Test]
    public async Task More_Button_Shows_Dot_When_Contained_Toggle_Is_On()
    {
        // Dot badge class = .ctrl-btn-dot. Tests each of the contained
        // toggles individually because a regression could easily drop
        // one from AnyMoreItemActive. Measure is intentionally NOT in
        // this list - it's a permanent bar button on every
        // viewport, and its bar slot already shows the active state, so
        // a More dot for Measure would be redundant + misleading.
        using var ctx = new Bunit.BunitContext();

        var night = Render(ctx, p => p.Add(x => x.NightMode, true));
        await Assert.That(night.Find(".ctrl-more-wrap > button").ClassList).Contains("ctrl-btn-dot");

        // Laylines live under the Layers panel "Show ship lines"
        // master, so they don't affect the More dot. The dedicated
        // Harbor-mode dot test below covers that surface.

        // Measure on by itself must NOT light the dot (its bar button
        // shows the state directly).
        using var measCtx = new Bunit.BunitContext();
        var meas = Render(measCtx, p => p.Add(x => x.MeasureActive, true));
        await Assert.That(meas.Find(".ctrl-more-wrap > button").ClassList.Contains("ctrl-btn-dot")).IsFalse();

        using var noneCtx = new Bunit.BunitContext();
        var none = Render(noneCtx);
        await Assert.That(none.Find(".ctrl-more-wrap > button").ClassList.Contains("ctrl-btn-dot")).IsFalse();
    }

    [Test]
    public async Task More_Button_Title_Lists_Active_Items()
    {
        // The dynamic title makes the dot discoverable on hover
        // without opening the menu. The default catalogue lists
        // what's actually inside the menu (Legend / Night / Orient
        // / Harbor). Active toggles get summarised in parens;
        // Measure is excluded because it lives on the bar
        // permanently. Laylines are not in the catalogue; they live in
        // the Layers panel "Own ship" section.
        using var ctx = new Bunit.BunitContext();

        var off = Render(ctx);
        await Assert.That(off.Find(".ctrl-more-wrap > button").GetAttribute("title"))
            .IsEqualTo("More: Legend, Night, Harbor, Orient");

        using var someCtx = new Bunit.BunitContext();
        var some = Render(someCtx, p => p
            .Add(x => x.NightMode, true)
            .Add(x => x.HarborMode, true));
        await Assert.That(some.Find(".ctrl-more-wrap > button").GetAttribute("title"))
            .IsEqualTo("More (on: Night, Harbor)");

        // Measure being on by itself should leave the title at the
        // default catalogue, not surface "(on: Measure)".
        using var measOnCtx = new Bunit.BunitContext();
        var measOn = Render(measOnCtx, p => p.Add(x => x.MeasureActive, true));
        await Assert.That(measOn.Find(".ctrl-more-wrap > button").GetAttribute("title"))
            .IsEqualTo("More: Legend, Night, Harbor, Orient");
    }

    [Test]
    public async Task More_Button_Dot_Lights_For_HarborMode()
    {
        // Harbor mode is in AnyMoreItemActive specifically because a
        // forgotten Harbor mode is the worst-case (alarms suppressed
        // riding into open water). The More dot must signal it from
        // the bar without opening the menu.
        using var ctx = new Bunit.BunitContext();
        var harbor = Render(ctx, p => p.Add(x => x.HarborMode, true));
        await Assert.That(harbor.Find(".ctrl-more-wrap > button").ClassList).Contains("ctrl-btn-dot");
        await Assert.That(harbor.Find(".ctrl-more-wrap > button").GetAttribute("title"))
            .IsEqualTo("More (on: Harbor)");
    }

    [Test]
    public async Task More_Button_Dot_Lights_For_PausedServerAlarms()
    {
        // A pause outlives the reload that resets Harbor mode (or was set
        // from another app): the dot and the tooltip still say so.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.ServerAlarmsPaused, true));
        await Assert.That(cut.Find(".ctrl-more-wrap > button").ClassList).Contains("ctrl-btn-dot");
        await Assert.That(cut.Find(".ctrl-more-wrap > button").GetAttribute("title"))
            .IsEqualTo("More (on: server alarms paused)");
    }

    [Test]
    [Arguments(false, false, "Harbor")]
    [Arguments(true, false, "Harbor (on)")]
    [Arguments(false, true, "Harbor (server alarms paused)")]
    [Arguments(true, true, "Harbor (on, server alarms paused)")]
    public async Task HarborRow_Label_ShowsHarborModeAndServerPause(bool harbor, bool paused, string expected)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p
            .Add(x => x.MoreMenuOpen, true)
            .Add(x => x.HarborMode, harbor)
            .Add(x => x.ServerAlarmsPaused, paused));
        await Assert.That(cut.Find(".ctrl-harbor-label").TextContent).IsEqualTo(expected);
    }

    [Test]
    public async Task ServerPauseFlip_ReRenders()
    {
        // The control bar skips renders whose inputs didn't change; the
        // pause flag must be one of the inputs.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.MoreMenuOpen, true));
        cut.Render(p => p.Add(x => x.ServerAlarmsPaused, true));
        await Assert.That(cut.Find(".ctrl-harbor-label").TextContent).IsEqualTo("Harbor (server alarms paused)");
    }

    [Test]
    public async Task More_Menu_Opens_On_Click_And_Backdrop_Dismisses()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderWithMoreController(ctx, out _);

        // Closed initially: no menu, no backdrop.
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".menu-backdrop").Count).IsEqualTo(0);

        cut.Find(".ctrl-more-wrap > button").Click();
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".menu-backdrop").Count).IsEqualTo(1);

        // Backdrop click dismisses - no re-toggle of More required.
        cut.Find(".menu-backdrop").Click();
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(0);
    }

    // Every row but Anchor and Stop, whose two taps have their own tests.
    [Test]
    [Arguments("Free", "follow")]
    [Arguments("Centre", "centre")]
    [Arguments("Add Waypoint", "waypoint")]
    [Arguments("Add Note", "note")]
    [Arguments("Add Region", "region")]
    [Arguments("Add Route", "route")]
    [Arguments("Fit Track", "fit")]
    [Arguments("Measure", "measure")]
    [Arguments("Race", "race")]
    [Arguments("Legend", "legend")]
    [Arguments("Night", "night")]
    [Arguments("Harbor", "harbor")]
    [Arguments("Orient (N\u2191)", "orient")]
    [Arguments("Tips / Shortcuts", "shortcuts")]
    public async Task A_More_Menu_Row_Does_Its_Action_And_Closes_The_Menu(string row, string action)
    {
        using var ctx = new Bunit.BunitContext();
        var done = new List<string>();
        EventCallback Note(string what) => EventCallback.Factory.Create(this, () => done.Add(what));
        var cut = RenderWithMoreController(ctx, out _, p => p
            .Add(x => x.SailingMode, "race")
            .Add(x => x.OnToggleFollow, Note("follow"))
            .Add(x => x.OnCentreOnBoat, Note("centre"))
            .Add(x => x.OnFabCreateWaypoint, Note("waypoint"))
            .Add(x => x.OnFabCreateNote, Note("note"))
            .Add(x => x.OnFabCreateRegion, Note("region"))
            .Add(x => x.OnStartRouteEdit, Note("route"))
            .Add(x => x.OnZoomToTrack, Note("fit"))
            .Add(x => x.OnToggleMeasure, Note("measure"))
            .Add(x => x.OnToggleRaceTimer, Note("race"))
            .Add(x => x.OnToggleLegend, Note("legend"))
            .Add(x => x.OnToggleNight, Note("night"))
            .Add(x => x.OnToggleHarborMode, Note("harbor"))
            .Add(x => x.OnCycleOrientation, Note("orient"))
            .Add(x => x.OnShowShortcuts, Note("shortcuts")));
        cut.Find(".ctrl-more-wrap > button").Click();

        cut.FindAll(".ctrl-more-item").Single(i => i.QuerySelector("span:last-child")!.TextContent == row).Click();

        await Assert.That(done).IsEquivalentTo([action]);
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(0);
    }

    // The running clock stands for "Race", and the key hint gives way to it.
    [Test]
    [Arguments(false, false, "Race", "Race")]
    [Arguments(false, true, "Race (R)", "Race")]
    [Arguments(true, true, "5:00", "5:00")]
    public async Task The_Race_Button_And_Row_Say_Race_Or_The_Running_Clock(bool running, bool hints, string bar, string row)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p
            .Add(x => x.SailingMode, "race")
            .Add(x => x.RaceTimerActive, running)
            .Add(x => x.RaceTimerLabel, "5:00")
            .Add(x => x.ShowKeyboardHints, hints)
            .Add(x => x.MoreMenuOpen, true));

        await Assert.That(cut.Find(".ctrl-btn[title='Race timer (R)'] .ctrl-lbl").TextContent).IsEqualTo(bar);
        await Assert.That(cut.Find(".ctrl-more-item[title='Race timer (R)'] span:last-child").TextContent).IsEqualTo(row);
    }

    [Test]
    public async Task More_Button_Has_Aria_Expanded_And_Haspopup()
    {
        // Accessibility contract: the toggle must tell screen readers
        // this is a menu and whether it's open. Keyboard-only users
        // on a 21" helm need this to navigate.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderWithMoreController(ctx, out _);

        var btn = cut.Find(".ctrl-more-wrap > button");
        await Assert.That(btn.GetAttribute("aria-haspopup")).IsEqualTo("menu");
        await Assert.That(btn.GetAttribute("aria-expanded")).IsEqualTo("false");

        btn.Click();
        await Assert.That(cut.Find(".ctrl-more-wrap > button").GetAttribute("aria-expanded"))
            .IsEqualTo("true");
    }

    [Test]
    public async Task Race_Button_Hidden_In_Cruise_Mode()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.SailingMode, "cruise"));
        // Exactly no button with the "Race" label.
        await Assert.That(cut.FindAll("button").Any(b => b.TextContent.Contains("Race"))).IsFalse();
    }

    [Test]
    public async Task Race_Button_Visible_When_Timer_Active_Even_In_Cruise()
    {
        // Edge: user started a timer in Race mode then flipped to Cruise
        // mid-countdown. Hiding the button would orphan a running timer
        // with no way to stop it; keep it visible while RaceTimerActive.
        // Look at the title attribute rather than visible text because
        // the visible label switches to the countdown (RaceTimerLabel)
        // when the timer is live.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p
            .Add(x => x.SailingMode, "cruise")
            .Add(x => x.RaceTimerActive, true));
        await Assert.That(
            cut.FindAll("button").Any(b => b.GetAttribute("title")?.Contains("Race timer") == true))
            .IsTrue();
    }

    [Test]
    public async Task Fab_Menu_Opens_Inside_Wrap_So_It_Anchors_To_Add_Button()
    {
        // Rendered at the Map.razor level with position: fixed /
        // left: 12px, the Add flyout lands below More instead of above
        // Add. Inside a .ctrl-more-wrap around the Add button,
        // position: absolute anchors to Add itself.
        // Regression guard: when FabMenuOpen, the menu markup exists as a
        // descendant of a .ctrl-more-wrap (not a standalone sibling).
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.FabMenuOpen, true));

        // Two .ctrl-more-wrap divs exist (More, Add); at least one of
        // them must contain a .ctrl-more-menu so the flyout is anchored.
        var wraps = cut.FindAll(".ctrl-more-wrap");
        var wrapsWithMenu = wraps.Count(w =>
            w.QuerySelector(".ctrl-more-menu") is not null);
        await Assert.That(wrapsWithMenu).IsGreaterThan(0);
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, true)]
    [Arguments(false, true, true)]
    public async Task Bar_Marks_MenuOpen_While_A_Flyout_Is_Open(bool more, bool fab, bool expected)
    {
        // .menu-open lifts the bar (and so its flyout) above the edit
        // strip, which shares the bar's z tier and comes later in the DOM.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.MoreMenuOpen, more).Add(x => x.FabMenuOpen, fab));

        await Assert.That(cut.Find(".map-controls").ClassList.Contains("menu-open")).IsEqualTo(expected);
    }

    [Test]
    public async Task Add_Button_Marks_Active_While_RouteEditMode_Is_True()
    {
        // Route moved into the Add flyout, so the Add button itself is
        // the bar-level indicator that a route edit is in progress.
        // The user needs that visual cue even when the flyout is closed.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.RouteEditMode, true));

        // Find the bar-level Add button (not a menu item - the menu is
        // closed by default so only the toolbar button renders).
        var addBtn = cut.FindAll("button.ctrl-btn")
            .FirstOrDefault(b => b.TextContent.Contains("Add"));
        await Assert.That(addBtn).IsNotNull();
        await Assert.That(addBtn!.ClassList).Contains("active");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Layers_Button_Has_Stable_Hook_And_Marks_Active_While_Panel_Open(bool open)
    {
        // The Layers panel opens from this button: hudLayout.js measures
        // button.ctrl-btn-layers to line the panel up with it, and
        // layout-matrix.spec.js / hud-layout.spec.js assert against the
        // same class, so the hook must not depend on the label text.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.LayersPanelOpen, open));

        var buttons = cut.FindAll(".map-controls button.ctrl-btn-layers");
        await Assert.That(buttons.Count).IsEqualTo(1);
        await Assert.That(buttons[0].TextContent).Contains("Layers");
        await Assert.That(buttons[0].ClassList.Contains("active")).IsEqualTo(open);
    }

    [Test]
    public async Task Route_Menu_Item_Disabled_During_Edit()
    {
        // Tapping "Route" while already editing would double-start the
        // flow. The item must render but be disabled.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p
            .Add(x => x.FabMenuOpen, true)
            .Add(x => x.RouteEditMode, true));

        var routeItem = cut.FindAll(".ctrl-more-item")
            .FirstOrDefault(b => b.TextContent.Contains("Route"));
        await Assert.That(routeItem).IsNotNull();
        await Assert.That(routeItem!.HasAttribute("disabled")).IsTrue();
    }

    // --- Stop Navigation two-tap confirm ---

    [Test]
    public async Task Stop_Button_FirstClick_ArmsConfirmState_DoesNotInvoke()
    {
        using var ctx = new Bunit.BunitContext();
        int invokes = 0;
        var cut = Render(ctx, p => p
            .Add(x => x.RouteNavigating, true)
            .Add(x => x.OnStopNavigation,
                EventCallback.Factory.Create(this, () => invokes++)));

        var stop = cut.FindAll(".ctrl-btn-danger")
            .First(b => b.TextContent.Contains("Stop"));
        stop.Click();

        await Assert.That(invokes).IsEqualTo(0);
        // Label flipped to "Confirm?"; CSS class added.
        var refreshed = cut.FindAll(".ctrl-btn-danger")
            .First(b => b.ClassList.Contains("ctrl-btn-confirming"));
        await Assert.That(refreshed.TextContent).Contains("Confirm");
    }

    [Test]
    public async Task Stop_Button_SecondClick_InvokesOnStopNavigation()
    {
        using var ctx = new Bunit.BunitContext();
        int invokes = 0;
        var cut = Render(ctx, p => p
            .Add(x => x.RouteNavigating, true)
            .Add(x => x.OnStopNavigation,
                EventCallback.Factory.Create(this, () => invokes++)));

        var stop = cut.FindAll(".ctrl-btn-danger")
            .First(b => b.TextContent.Contains("Stop"));
        stop.Click();  // arm
        var armed = cut.FindAll(".ctrl-btn-danger")
            .First(b => b.ClassList.Contains("ctrl-btn-confirming"));
        armed.Click();  // confirm

        await Assert.That(invokes).IsEqualTo(1);
    }

    [Test]
    public async Task Mob_Unlit_Tap_Raises_Lit_Tap_Arms_Second_Tap_Clears()
    {
        using var ctx = new Bunit.BunitContext();
        List<string> sent = [];
        var cut = Render(ctx, p => p
            .Add(x => x.OnRaiseMob, EventCallback.Factory.Create(this, () => sent.Add("raise")))
            .Add(x => x.OnClearMob, EventCallback.Factory.Create(this, () => sent.Add("clear"))));

        cut.Find("button.ctrl-btn-mob").Click();
        await Assert.That(sent).IsEquivalentTo(["raise"]);

        cut.Render(p => p.Add(x => x.MobActive, true));
        cut.Find("button.ctrl-btn-mob").Click();
        await Assert.That(sent).Count().IsEqualTo(1);
        cut.Find("button.ctrl-btn-mob").Click();
        await Assert.That(sent).IsEquivalentTo(["raise", "clear"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false, false, false, "Anchor (A)", "Drop anchor (A)", "Drop Anchor", "Drop anchor")]
    [Arguments(true, false, false, "Anchored (A)", "Raise anchor (A)", "Raise Anchor", "Raise anchor")]
    [Arguments(false, false, true, "Dropping... (A)", "Anchor dropping, waiting for the server",
        "Dropping Anchor...", "Anchor dropping, waiting for the server")]
    [Arguments(true, true, false, "Not armed (A)", "Anchor dropped, alarm radius NOT set",
        "Raise Anchor (not armed)", "Anchor dropped, alarm radius NOT set")]
    public async Task The_Bar_And_The_More_Row_Say_What_The_Anchor_Button_Will_Do(
        bool active, bool incomplete, bool dropping, string label, string title, string row, string rowTitle)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p
            .Add(x => x.AnchorActive, active).Add(x => x.AnchorIncomplete, incomplete).Add(x => x.AnchorDropping, dropping)
            .Add(x => x.ShowKeyboardHints, true).Add(x => x.MoreMenuOpen, true));

        var bar = cut.Find(".map-controls > button.ctrl-btn-overflow[title*='nchor']");
        await Assert.That(bar.TextContent.Trim()).IsEqualTo(label);
        await Assert.That(bar.GetAttribute("title")).StartsWith(title);
        var menu = MenuRow(cut, row);
        await Assert.That(menu.QuerySelectorAll("span")[^1].TextContent).IsEqualTo(row);
        await Assert.That(menu.GetAttribute("title")).StartsWith(rowTitle);
    }

    // --- The confirm window ---

    /// <summary>A bar with a route, a MOB and the anchor down; its taps land
    /// in <paramref name="acted"/>.</summary>
    private static (IRenderedComponent<MapControls> Cut, FakeTimeProvider Time, Func<AngleSharp.Dom.IElement> Button) Confirming(
        Bunit.BunitContext ctx, string title, List<string> acted)
    {
        var time = new FakeTimeProvider();
        var cut = Render(ctx, p => p
            .Add(x => x.RouteNavigating, true).Add(x => x.MobActive, true).Add(x => x.AnchorActive, true)
            .Add(x => x.OnStopNavigation, EventCallback.Factory.Create(new object(), () => acted.Add("stop")))
            .Add(x => x.OnClearMob, EventCallback.Factory.Create(new object(), () => acted.Add("mob")))
            .Add(x => x.OnToggleAnchor, EventCallback.Factory.Create(new object(), () => acted.Add("anchor"))), time);
        var buttons = cut.FindAll(".map-controls > button");
        int at = buttons.ToList().FindIndex(b => b.GetAttribute("title")!.StartsWith(title, StringComparison.Ordinal));
        return (cut, time, () => cut.FindAll(".map-controls > button")[at]);
    }

    [Test]
    [Arguments("Stop navigation", "stop")]
    [Arguments("Clear MOB", "mob")]
    [Arguments("Raise anchor", "anchor")]
    public async Task A_Second_Tap_Inside_The_Window_Acts(string title, string act)
    {
        using var ctx = new Bunit.BunitContext();
        List<string> acted = [];
        var (_, time, button) = Confirming(ctx, title, acted);

        button().Click();
        time.Advance(TwoStepConfirm.Window - TimeSpan.FromMilliseconds(1));
        button().Click();

        await Assert.That(acted).IsEquivalentTo([act]);
    }

    [Test]
    [Arguments("Stop navigation")]
    [Arguments("Clear MOB")]
    [Arguments("Raise anchor")]
    public async Task The_Armed_Look_Goes_By_Itself_And_The_Next_Tap_Arms_Again(string title)
    {
        using var ctx = new Bunit.BunitContext();
        List<string> acted = [];
        var (cut, time, button) = Confirming(ctx, title, acted);
        button().Click();
        await Assert.That(button().TextContent).Contains("Confirm?");

        time.Advance(TwoStepConfirm.Window);

        cut.WaitForAssertion(() =>
        {
            if (button().ClassList.Contains("ctrl-btn-confirming")) throw new InvalidOperationException("still armed");
        });
        button().Click();
        await Assert.That(acted).IsEmpty();
        await Assert.That(button().TextContent).Contains("Confirm?");
    }

    [Test]
    [Arguments("Stop navigation")]
    [Arguments("Clear MOB")]
    [Arguments("Raise anchor")]
    public async Task An_Arm_Does_Not_Outlive_What_It_Would_Have_Ended(string title)
    {
        using var ctx = new Bunit.BunitContext();
        List<string> acted = [];
        var (cut, _, button) = Confirming(ctx, title, acted);
        button().Click();

        // Ended elsewhere, and there again inside the window.
        cut.Render(p => p.Add(x => x.RouteNavigating, false).Add(x => x.MobActive, false).Add(x => x.AnchorActive, false));
        cut.Render(p => p.Add(x => x.RouteNavigating, true).Add(x => x.MobActive, true).Add(x => x.AnchorActive, true));
        button().Click();

        await Assert.That(acted).IsEmpty();
        await Assert.That(button().TextContent).Contains("Confirm?");
    }

    // --- MOB is never hidden behind More ---

    [Test]
    public async Task Mob_Button_Stays_In_Bar_And_Is_Not_In_More_Menu()
    {
        // On compact bars every .ctrl-btn-overflow button folds into
        // More. MOB must not: a man-overboard drop has to be one tap on
        // a phone too, not "open menu, scroll, tap".
        using var ctx = new Bunit.BunitContext();
        var cut = RenderWithMoreController(ctx, out _);

        var mob = cut.Find("button.ctrl-btn-mob");
        await Assert.That(mob.ClassList.Contains("ctrl-btn-overflow")).IsFalse();

        cut.Find(".ctrl-more-wrap > button").Click();
        var mobRows = cut.FindAll(".ctrl-more-menu .ctrl-more-item")
            .Where(b => b.TextContent.Contains("MOB"));
        await Assert.That(mobRows.Count()).IsEqualTo(0);
    }

    // --- Confirm flow inside the More menu ---

    private static AngleSharp.Dom.IElement MenuRow(IRenderedComponent<MapControls> cut, string text) =>
        cut.FindAll(".ctrl-more-menu .ctrl-more-item").First(b => b.TextContent.Contains(text));

    [Test]
    public async Task More_Menu_Raise_Anchor_FirstTap_Arms_And_Keeps_Menu_Open()
    {
        // Helm on a phone opens More and taps Raise Anchor. The arm must
        // show on the row they tapped; closing the menu first would hide
        // the "Confirm?" state and make the tap look ignored.
        using var ctx = new Bunit.BunitContext();
        int toggles = 0;
        var cut = RenderWithMoreController(ctx, out _, p => p
            .Add(x => x.AnchorActive, true)
            .Add(x => x.OnToggleAnchor, EventCallback.Factory.Create(this, () => toggles++)));

        cut.Find(".ctrl-more-wrap > button").Click();
        MenuRow(cut, "Raise Anchor").Click();

        await Assert.That(toggles).IsEqualTo(0);
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(1);
        var armed = MenuRow(cut, "Confirm raise?");
        await Assert.That(armed.ClassList).Contains("ctrl-more-confirming");
    }

    [Test]
    public async Task More_Menu_Raise_Anchor_SecondTap_Raises_And_Closes_Menu()
    {
        using var ctx = new Bunit.BunitContext();
        int toggles = 0;
        var cut = RenderWithMoreController(ctx, out _, p => p
            .Add(x => x.AnchorActive, true)
            .Add(x => x.OnToggleAnchor, EventCallback.Factory.Create(this, () => toggles++)));

        cut.Find(".ctrl-more-wrap > button").Click();
        MenuRow(cut, "Raise Anchor").Click();
        MenuRow(cut, "Confirm raise?").Click();

        await Assert.That(toggles).IsEqualTo(1);
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(0);
    }

    [Test]
    public async Task More_Menu_Drop_Anchor_Is_One_Tap_And_Closes_Menu()
    {
        // Dropping is never confirmed; the menu closes with the action.
        using var ctx = new Bunit.BunitContext();
        int toggles = 0;
        var cut = RenderWithMoreController(ctx, out _, p => p
            .Add(x => x.AnchorActive, false)
            .Add(x => x.OnToggleAnchor, EventCallback.Factory.Create(this, () => toggles++)));

        cut.Find(".ctrl-more-wrap > button").Click();
        MenuRow(cut, "Drop Anchor").Click();

        await Assert.That(toggles).IsEqualTo(1);
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Dropping_SaysSo_AndTheTapStillReachesThePage()
    {
        using var ctx = new Bunit.BunitContext();
        int toggles = 0;
        var cut = RenderWithMoreController(ctx, out _, p => p
            .Add(x => x.AnchorDropping, true)
            .Add(x => x.OnToggleAnchor, EventCallback.Factory.Create(this, () => toggles++)));

        var btn = cut.Find("button[title^='Anchor dropping']");
        await Assert.That(btn.TextContent).Contains("Dropping...");
        await Assert.That(btn.ClassList).DoesNotContain("active");
        btn.Click();
        await Assert.That(toggles).IsEqualTo(1);

        cut.Find(".ctrl-more-wrap > button").Click();
        MenuRow(cut, "Dropping Anchor...").Click();
        await Assert.That(toggles).IsEqualTo(2);

        cut.Render(p => p.Add(x => x.AnchorDropping, false));
        await Assert.That(cut.Markup).DoesNotContain("Dropping");
    }

    // - Anchor dropped without a radius (not armed) ------------------

    [Test]
    public async Task Incomplete_BarButton_ReadsNotArmed_AmberNotActive()
    {
        // Helm dropped but never set the radius: the bar must not say
        // "Anchored" or light up, because no drag alarm is running.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p
            .Add(x => x.AnchorActive, true)
            .Add(x => x.AnchorIncomplete, true));

        var btn = cut.Find("button.ctrl-btn-warn");
        await Assert.That(btn.TextContent).Contains("Not armed");
        await Assert.That(btn.TextContent).DoesNotContain("Anchored");
        await Assert.That(btn.ClassList).DoesNotContain("active");
        await Assert.That(btn.GetAttribute("title")!).Contains("NOT set");
    }

    [Test]
    public async Task Incomplete_MoreRow_ReadsRaiseAnchorNotArmed()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderWithMoreController(ctx, out _, p => p
            .Add(x => x.AnchorActive, true)
            .Add(x => x.AnchorIncomplete, true));

        cut.Find(".ctrl-more-wrap > button").Click();
        var row = MenuRow(cut, "Raise Anchor (not armed)");

        await Assert.That(row.ClassList).Contains("ctrl-more-warn");
        await Assert.That(row.ClassList).DoesNotContain("ctrl-more-active");
    }

    [Test]
    public async Task Incomplete_FirstTap_StillArmsConfirm()
    {
        // The button keeps its single meaning: two taps raise.
        using var ctx = new Bunit.BunitContext();
        int toggles = 0;
        var cut = Render(ctx, p => p
            .Add(x => x.AnchorActive, true)
            .Add(x => x.AnchorIncomplete, true)
            .Add(x => x.OnToggleAnchor, EventCallback.Factory.Create(this, () => toggles++)));

        cut.Find("button.ctrl-btn-warn").Click();
        await Assert.That(toggles).IsEqualTo(0);
        var armed = cut.Find("button.ctrl-btn-confirming");
        await Assert.That(armed.TextContent).Contains("Confirm?");

        armed.Click();
        await Assert.That(toggles).IsEqualTo(1);
    }

    [Test]
    public async Task Armed_StillReadsAnchored()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p
            .Add(x => x.AnchorActive, true)
            .Add(x => x.AnchorIncomplete, false));

        var btn = cut.Find("button[title='Raise anchor (A)']");
        await Assert.That(btn.TextContent).Contains("Anchored");
        await Assert.That(btn.ClassList).Contains("active");
        await Assert.That(cut.FindAll(".ctrl-btn-warn").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Incomplete_Flip_Rerenders()
    {
        // Radius set on another plotter: the bar must repaint even though
        // AnchorActive stayed true.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p
            .Add(x => x.AnchorActive, true)
            .Add(x => x.AnchorIncomplete, true));
        int before = cut.RenderCount;

        cut.Render(p => p.Add(x => x.AnchorIncomplete, false));

        await Assert.That(cut.RenderCount).IsEqualTo(before + 1);
    }

    [Test]
    public async Task More_Menu_Stop_Needs_Two_Taps_On_The_Same_Row()
    {
        using var ctx = new Bunit.BunitContext();
        int stops = 0;
        var cut = RenderWithMoreController(ctx, out _, p => p
            .Add(x => x.RouteNavigating, true)
            .Add(x => x.OnStopNavigation, EventCallback.Factory.Create(this, () => stops++)));

        cut.Find(".ctrl-more-wrap > button").Click();
        MenuRow(cut, "Stop").Click();
        await Assert.That(stops).IsEqualTo(0);
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(1);

        MenuRow(cut, "Confirm stop?").Click();
        await Assert.That(stops).IsEqualTo(1);
        await Assert.That(cut.FindAll(".ctrl-more-menu").Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Follow_That_Comes_Back_Shows_A_Dot_On_Free()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.Follow, false));
        await Assert.That(cut.FindAll(".ctrl-btn-waiting")).IsEmpty();

        cut.Render(p => p.Add(x => x.FollowWaiting, true));

        var button = cut.Find(".ctrl-btn-waiting");
        await Assert.That(button.TextContent).Contains("Free");
        await Assert.That(button.GetAttribute("title")!).Contains("Comes back by itself");
    }

    // - ShouldRender ------------------------------------------------

    [Test]
    public async Task ParentRerender_WithSameValues_DoesNotRerender()
    {
        // The Map page re-renders for HUD / AIS / dialog changes; the
        // control bar must not repaint when none of its inputs moved.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.Follow, true));
        int before = cut.RenderCount;

        cut.Render(p => p.Add(x => x.Follow, true));
        cut.Render(p => p.Add(x => x.OnToggleFollow, () => { }));

        await Assert.That(cut.RenderCount).IsEqualTo(before);
    }

    [Test]
    public async Task ChangedParameter_Rerenders()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.RouteNavigating, false));
        int before = cut.RenderCount;

        cut.Render(p => p.Add(x => x.RouteNavigating, true));

        await Assert.That(cut.RenderCount).IsEqualTo(before + 1);
    }

    [Test]
    public async Task ConfirmArming_StillRerenders()
    {
        // Internal two-step confirm state is part of the snapshot, so
        // arming "Raise anchor" repaints the button.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, p => p.Add(x => x.AnchorActive, true));
        int before = cut.RenderCount;

        cut.Find("button[title='Raise anchor (A)']").Click();

        await Assert.That(cut.RenderCount).IsGreaterThan(before);
    }
}

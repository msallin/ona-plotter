using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components;
using OnaPlotter.Components.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for RouteEditPanel: a parameter-in, event-out component
/// whose only JS calls are the layout-tier read on its first render
/// (mapLayoutTier, picks the list's default) and the scroll-to-newest
/// after an Add (revealInElement).
/// </summary>
public class RouteEditPanelTests
{
    /// <summary>A context whose map reports <paramref name="tier"/> as
    /// its layout tier ("compact" on a phone, "" on a wider map).
    /// Strict interop, so an unexpected JS call fails the test.</summary>
    private static BunitContext NewContext(string tier = "")
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Setup<string?>("mapLayoutTier", _ => true).SetResult(tier);
        ctx.JSInterop.SetupVoid("revealInElement", _ => true);
        return ctx;
    }

    private static readonly double[][] ThreeWaypoints =
    {
        new[] { 48.2, 11.5 },
        new[] { 48.3, 11.6 },
        new[] { 48.4, 11.7 },
    };

    [Test]
    public async Task Renders_Name_And_Stats()
    {
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Name, "Morning Sail")
            .Add(x => x.Stats, "4 WP / 2.3 nm"));

        await Assert.That(cut.Markup).Contains("4 WP / 2.3 nm");
        var input = cut.Find("input.route-name-input");
        await Assert.That(input.GetAttribute("value")).IsEqualTo("Morning Sail");
    }

    // In the markup, so Tab goes the same way.
    [Test]
    [Arguments(false, "Cancel|Undo|Reverse|Save copy|Save & navigate|Save")]
    [Arguments(true, "Stop waiting|Undo|Reverse|Save copy|Starting...|Saving...")]
    public async Task Cancel_Comes_First_And_Save_Last(bool saving, string buttons)
    {
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Saving, saving)
            .Add(x => x.IsEditingExisting, true)
            .Add(x => x.Coords, ThreeWaypoints));

        await Assert.That(string.Join("|", cut.FindAll(".route-edit-bar button").Select(b =>
            b.QuerySelector(".route-edit-word")?.TextContent ?? b.TextContent.Trim()))).IsEqualTo(buttons);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task While_Saving_Stop_Waiting_Stands_In_Cancels_Place(bool isSlow)
    {
        using var ctx = NewContext();
        List<string> raised = [];
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Saving, true)
            .Add(x => x.IsSaveSlow, isSlow)
            .Add(x => x.Coords, ThreeWaypoints)
            .Add(x => x.OnCancel, () => raised.Add("Cancel"))
            .Add(x => x.OnStopWaiting, () => raised.Add("Stop waiting")));

        foreach (var button in cut.FindAll("button.map-btn").Where(b => !b.HasAttribute("disabled"))) button.Click();

        await Assert.That(raised).IsEquivalentTo(isSlow ? ["Stop waiting"] : (string[])[]);
        await Assert.That(cut.Find(".route-edit-bar button").TextContent.Trim()).IsEqualTo("Stop waiting");

        // Where the helm reaches for it once the save has ended.
        cut.Render(p => p.Add(x => x.Saving, false));
        await Assert.That(cut.Find(".route-edit-bar button").TextContent.Trim()).IsEqualTo("Cancel");
    }

    [Test]
    [Arguments(false, 1, "Need at least 2 waypoints")]
    [Arguments(true, 3, "Saving...")]
    public async Task Save_Buttons_Say_Why_They_Are_Not_Offered(bool saving, int points, string why)
    {
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Saving, saving)
            .Add(x => x.IsEditingExisting, true)
            .Add(x => x.Coords, ThreeWaypoints[..points]));

        var titles = cut.FindAll("button.map-btn")
            .Where(b => b.TextContent.Trim() is "Save" or "Saving..." or "Save copy" or "Save & navigate" or "Starting...")
            .Select(b => b.GetAttribute("title")!);
        await Assert.That(titles).IsEquivalentTo([why, why, why]);
    }

    [Test]
    public async Task NameInput_Raises_NameChanged()
    {
        using var ctx = NewContext();
        string? captured = null;
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Name, "")
            .Add(x => x.NameChanged, EventCallback.Factory.Create<string>(this, v => captured = v)));

        cut.Find("input.route-name-input").Input("Night Leg");

        await Assert.That(captured).IsEqualTo("Night Leg");
    }

    [Test]
    public async Task SaveButton_Fires_OnSave_AndIsPrimary()
    {
        using var ctx = NewContext();
        int fires = 0;
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.OnSave, EventCallback.Factory.Create(this, () => fires++)));

        // Save is the primary action - carries the .active class
        // (helm-flagged: Save & navigate is hidden when editing the active
        // route, and Save is the obvious commit verb in every flow).
        var save = cut.FindAll("button.map-btn")
            .First(b => b.TextContent.Trim() == "Save");
        await Assert.That(save.GetAttribute("class") ?? "").Contains("active");
        save.Click();

        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SaveAndNavigateButton_Fires_OnSaveAndNavigate()
    {
        // Save & navigate activates the new route immediately after save. Pins
        // that the callback is wired and distinct from plain OnSave.
        using var ctx = NewContext();
        int saveFires = 0, goFires = 0;
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.OnSave,      EventCallback.Factory.Create(this, () => saveFires++))
            .Add(x => x.OnSaveAndNavigate, EventCallback.Factory.Create(this, () => goFires++)));

        var btn = cut.FindAll("button.map-btn")
            .First(b => b.TextContent.Contains("Save & navigate") || b.TextContent.Contains("Save & navigate"));
        btn.Click();

        await Assert.That(goFires).IsEqualTo(1);
        await Assert.That(saveFires).IsEqualTo(0);
    }

    [Test]
    public async Task CancelButton_Fires_OnCancel()
    {
        using var ctx = NewContext();
        int cancel = 0;
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.OnCancel, EventCallback.Factory.Create(this, () => cancel++)));

        var btn = cut.FindAll("button.map-btn")
            .First(b => b.TextContent.Trim() == "Cancel");
        btn.Click();

        await Assert.That(cancel).IsEqualTo(1);
    }

    [Test]
    public async Task SaveAndNavigate_Hidden_When_EditingActiveRoute()
    {
        // Editing an existing route that is ALSO the currently-active
        // course: Save and Save & navigate would perform identical operations
        // (the route is already active), so the "& navigate" button is
        // hidden to remove the duplicated verb. Save remains primary.
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.IsEditingExisting, true)
            .Add(x => x.IsEditingActiveRoute, true));

        var labels = cut.FindAll("button.map-btn").Select(b => b.TextContent.Trim()).ToList();
        await Assert.That(labels).DoesNotContain("Save & navigate");
        await Assert.That(labels).Contains("Save");
    }

    [Test]
    public async Task List_Hidden_When_Coords_Missing_Or_Empty()
    {
        using var ctx = NewContext();

        // Null coords: no list element.
        var noCoords = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, null));
        await Assert.That(noCoords.FindAll(".route-edit-list").Count).IsEqualTo(0);

        // Empty coords array: still no list - "Waypoints (0)" would be noise.
        var empty = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, System.Array.Empty<double[]>()));
        await Assert.That(empty.FindAll(".route-edit-list").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Renders_Numbered_Rows_For_Each_Coord()
    {
        using var ctx = NewContext();
        var coords = new double[][]
        {
            new[] { 48.2144, 11.5753 },
            new[] { 48.22, 11.58 },
            new[] { 48.23, 11.59 }
        };
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, coords));

        var rows = cut.FindAll(".route-edit-wp-row");
        await Assert.That(rows.Count).IsEqualTo(3);

        // Badge text is 1-indexed so it matches the on-map marker numbers.
        var badges = cut.FindAll(".route-edit-wp-badge");
        await Assert.That(badges[0].TextContent.Trim()).IsEqualTo("1");
        await Assert.That(badges[2].TextContent.Trim()).IsEqualTo("3");

        // Coord formatting uses the hemisphere suffix, not signed degrees.
        await Assert.That(cut.Markup).Contains("48°12.864'N");
        await Assert.That(cut.Markup).Contains("N");
        await Assert.That(cut.Markup).Contains("E");

        // The panel count badge echoes the length.
        await Assert.That(cut.Find(".route-edit-list-count").TextContent.Trim()).IsEqualTo("3");
    }

    [Test]
    public async Task A_Points_Name_Stands_Under_Its_Position_And_The_List_Keeps_One_Width()
    {
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));
        await Assert.That(cut.Find(".route-edit-list").ClassList.Contains("labelled")).IsFalse();

        cut.Render(p => p.Add(x => x.PointLabels, ["Mole head", null]));

        await Assert.That(cut.FindAll(".route-edit-wp-label").Select(l => l.TextContent)).IsEquivalentTo(["Mole head"]);
        await Assert.That(cut.Find(".route-edit-list").ClassList.Contains("labelled")).IsTrue();
    }

    [Test]
    public async Task Remove_Button_Fires_OnRemoveWaypoint_With_Index()
    {
        using var ctx = NewContext();
        int? removed = null;
        var coords = new double[][]
        {
            new[] { 48.2, 11.5 },
            new[] { 48.3, 11.6 },
            new[] { 48.4, 11.7 }
        };
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Coords, coords)
            .Add(x => x.OnRemoveWaypoint, EventCallback.Factory.Create<int>(this, i => removed = i)));

        // Click the middle row's remove button - verifies the captured
        // `idx` lambda closure captures per-iteration, not the final value.
        cut.FindAll(".route-edit-wp-remove")[1].Click();

        await Assert.That(removed).IsEqualTo(1);
    }

    [Test]
    public async Task ListHeader_Toggle_Collapses_And_Reveals_Items()
    {
        // Helm-feedback regression: a long waypoint list at the top-
        // right corner crowds the HUD stack; the header must collapse
        // to a small chip on tap so the chart underneath is usable
        // again. Re-tap expands.
        using var ctx = NewContext();
        var coords = new double[][]
        {
            new[] { 48.2, 11.5 },
            new[] { 48.3, 11.6 },
        };
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, coords));

        // Default on a wide map: expanded. Items list rendered.
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(2);
        await Assert.That(cut.Find(".route-edit-list").GetAttribute("class") ?? "")
            .DoesNotContain("collapsed");
        await Assert.That(cut.Find(".route-edit-list-header").GetAttribute("aria-expanded"))
            .IsEqualTo("true");

        // First tap collapses: items unmount, .collapsed class appears.
        cut.Find(".route-edit-list-header").Click();
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".route-edit-list").GetAttribute("class") ?? "")
            .Contains("collapsed");
        await Assert.That(cut.Find(".route-edit-list-header").GetAttribute("aria-expanded"))
            .IsEqualTo("false");

        // Second tap re-expands.
        cut.Find(".route-edit-list-header").Click();
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(2);
        await Assert.That(cut.Find(".route-edit-list").GetAttribute("class") ?? "")
            .DoesNotContain("collapsed");
    }

    [Test]
    public async Task Collapsed_Header_Still_Shows_Count()
    {
        // The header chip is the at-a-glance reference for "how many
        // waypoints" while collapsed. Pin that the count remains
        // visible in both states - otherwise the helm has to expand
        // to check the running total.
        using var ctx = NewContext();
        var coords = new double[][]
        {
            new[] { 48.2, 11.5 },
            new[] { 48.3, 11.6 },
            new[] { 48.4, 11.7 },
            new[] { 48.5, 11.8 },
        };
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, coords));
        cut.Find(".route-edit-list-header").Click();
        await Assert.That(cut.Find(".route-edit-list-count").TextContent.Trim()).IsEqualTo("4");
    }

    [Test]
    public async Task Renders_Southern_Western_Hemisphere_Coords()
    {
        // Covers the SW quadrant - negative lat/lon should render with S/W
        // suffixes, not minus signs, and use absolute-value degrees.
        using var ctx = NewContext();
        var coords = new double[][] { new[] { -33.8688, -151.2093 } };
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, coords));

        var coord = cut.Find(".route-edit-wp-coord").TextContent;
        await Assert.That(coord).Contains("33°52.128'S");
        await Assert.That(coord).Contains("S");
        await Assert.That(coord).Contains("151°12.558'W");
        await Assert.That(coord).Contains("W");
        await Assert.That(coord.Contains('-')).IsFalse();
    }

    [Test]
    public async Task Hint_Shows_Only_While_No_Waypoints()
    {
        // The hint is the empty state: it tells the helm how to start
        // and gives the chart back once the first waypoint is down.
        using var ctx = NewContext();

        var none = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, null));
        await Assert.That(none.FindAll(".route-edit-hint").Count).IsEqualTo(1);

        var empty = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, System.Array.Empty<double[]>()));
        await Assert.That(empty.FindAll(".route-edit-hint").Count).IsEqualTo(1);

        var one = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, new[] { new[] { 48.2, 11.5 } }));
        await Assert.That(one.FindAll(".route-edit-hint").Count).IsEqualTo(0);

        // Removing the last waypoint brings it back.
        one.Render(p => p.Add(x => x.Coords, System.Array.Empty<double[]>()));
        await Assert.That(one.FindAll(".route-edit-hint").Count).IsEqualTo(1);
    }

    [Test]
    public async Task List_Starts_Collapsed_On_Compact_Map()
    {
        // Portrait phone: an open list covers the chart the helm taps to
        // plot the route, so it starts as the count chip.
        using var ctx = NewContext("compact");
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));

        // Collapsed is also the look while the tier is unknown, so wait
        // for the render that applies it (the first render is the other).
        cut.WaitForState(() => cut.RenderCount >= 2);
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".route-edit-list").ClassList.Contains("collapsed")).IsTrue();
        await Assert.That(cut.Find(".route-edit-list-header").GetAttribute("aria-expanded"))
            .IsEqualTo("false");
        await Assert.That(cut.Find(".route-edit-list-count").TextContent.Trim()).IsEqualTo("3");

        // One tap opens it, and the helm's choice holds on later renders.
        cut.Find(".route-edit-list-header").Click();
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(3);
        cut.Render(p => p.Add(x => x.Coords, ThreeWaypoints.Append(new[] { 48.5, 11.8 }).ToArray()));
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(4);
        // The tier is read once per edit session.
        await Assert.That(ctx.JSInterop.Invocations["mapLayoutTier"].Count).IsEqualTo(1);
    }

    [Test]
    public async Task List_Starts_Expanded_On_Wide_Map()
    {
        // Tablet / helm: room for the list beside the chart.
        using var ctx = NewContext("");
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));

        cut.WaitForState(() => cut.FindAll(".route-edit-wp-row").Count == 3);
        var list = cut.Find(".route-edit-list");
        await Assert.That(list.ClassList.Contains("collapsed")).IsFalse();
        await Assert.That(list.ClassList.Contains("collapsible")).IsTrue();
        await Assert.That(cut.Find(".route-edit-list-header").GetAttribute("aria-expanded"))
            .IsEqualTo("true");
        // The route opened for editing scrolls to its end: the last of the
        // 44 px rows and the padding under it.
        var reveal = ctx.JSInterop.Invocations["revealInElement"].Single();
        await Assert.That(reveal.Arguments.Skip(1)).IsEquivalentTo(new object?[] { 88, 52 });

        // So does an added point, but not a removed one.
        cut.Render(p => p.Add(x => x.Coords, ThreeWaypoints.Append(new[] { 48.5, 11.8 }).ToArray()));
        cut.Render(p => p.Add(x => x.Coords, ThreeWaypoints));
        await Assert.That(ctx.JSInterop.Invocations["revealInElement"].Select(i => i.Arguments[1]))
            .IsEquivalentTo(new object?[] { 88, 132 });
    }

    private static Exception JsFailure(bool isDisconnected) => isDisconnected
        ? new Microsoft.JSInterop.JSDisconnectedException("gone")
        : new Microsoft.JSInterop.JSException("not a function");

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task List_Starts_Expanded_When_Tier_Read_Fails(bool isDisconnected)
    {
        // The tier helper missing (pageHelpers.js not loaded) must not
        // reach Blazor's error UI; the list falls back to expanded.
        using var ctx = new BunitContext();
        ctx.JSInterop.Setup<string?>("mapLayoutTier", _ => true).SetException(JsFailure(isDisconnected));
        ctx.JSInterop.SetupVoid("revealInElement", _ => true);
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));

        cut.WaitForState(() => cut.FindAll(".route-edit-wp-row").Count == 3);
        await Assert.That(cut.Find(".route-edit-list").ClassList.Contains("collapsed")).IsFalse();
    }

    [Test]
    public async Task Tier_Is_Read_Synchronously_On_An_InProcess_Runtime()
    {
        // WebAssembly's runtime is in-process: the tier is read in the
        // first render's after-render pass, so a wide map never shows a
        // collapsed list for a frame.
        using var ctx = NewContext("");
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));

        var read = ctx.JSInterop.Invocations["mapLayoutTier"].Single();
        await Assert.That(read.InvocationMethodName).IsEqualTo("Invoke");
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(3);
    }

    [Test]
    [Arguments("compact", 0)]
    [Arguments("", 3)]
    public async Task Async_Runtime_Applies_The_Tier_When_It_Arrives(string tierValue, int rows)
    {
        // Off WebAssembly the read is a round trip: collapsed until it
        // answers, then the tier's default.
        using var ctx = new BunitContext();
        ctx.JSInterop.SetupVoid("revealInElement", _ => true);
        var js = new AsyncOnlyJsRuntime(ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js);
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(0);

        int rendersBefore = cut.RenderCount;
        js.Tier.SetResult(tierValue);
        cut.WaitForState(() => cut.RenderCount > rendersBefore);
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(rows);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Async_Runtime_Failure_Reads_As_Wide(bool isDisconnected)
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.SetupVoid("revealInElement", _ => true);
        var js = new AsyncOnlyJsRuntime(ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js);
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));

        int rendersBefore = cut.RenderCount;
        js.Tier.SetException(JsFailure(isDisconnected));
        cut.WaitForState(() => cut.RenderCount > rendersBefore);
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(3);
    }

    [Test]
    public async Task Header_Tap_Before_Tier_Read_Wins()
    {
        // On an asynchronous runtime a tap on the header while the tier
        // read is in flight is the helm's choice; the late tier must not
        // undo it.
        using var ctx = new BunitContext();
        ctx.JSInterop.SetupVoid("revealInElement", _ => true);
        var js = new AsyncOnlyJsRuntime(ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js);
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));

        // Unknown tier renders collapsed; the tap opens it.
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(0);
        cut.Find(".route-edit-list-header").Click();
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(3);

        int rendersBefore = cut.RenderCount;
        js.Tier.SetResult("compact");
        cut.WaitForState(() => cut.RenderCount > rendersBefore);
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(3);
    }

    [Test]
    public async Task Header_Names_The_Items_Only_While_They_Render()
    {
        // aria-controls must point at an element that exists.
        using var ctx = NewContext("compact");
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));
        var header = cut.Find(".route-edit-list-header");
        await Assert.That(header.HasAttribute("aria-controls")).IsFalse();

        header.Click();
        await Assert.That(cut.Find(".route-edit-list-header").GetAttribute("aria-controls"))
            .IsEqualTo("route-edit-list-items");
        await Assert.That(cut.FindAll("#route-edit-list-items").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_List_The_Browser_Cannot_Scroll_Still_Shows_The_Added_Waypoint(bool isDisconnected)
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Setup<string?>("mapLayoutTier", _ => true).SetResult("");
        ctx.JSInterop.SetupVoid("revealInElement", _ => true).SetException(JsFailure(isDisconnected));
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints[..2]));

        cut.Render(p => p.Add(x => x.Coords, ThreeWaypoints));

        await Assert.That(ctx.JSInterop.Invocations["revealInElement"].Count).IsGreaterThan(0);
        await Assert.That(cut.FindAll(".route-edit-wp-row").Count).IsEqualTo(3);
    }

    // The count is recorded once the list is known to show: a route opened
    // while that was still asked is scrolled to its end when the answer is in.
    [Test]
    public async Task A_Waypoint_Added_Before_The_Tier_Is_Read_Is_Revealed_Once_It_Is()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.SetupVoid("revealInElement", _ => true);
        var js = new AsyncOnlyJsRuntime(ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js);
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints[..2]));

        cut.Render(p => p.Add(x => x.Coords, ThreeWaypoints));
        await Assert.That(ctx.JSInterop.Invocations["revealInElement"]).IsEmpty();
        js.Tier.SetResult("");

        cut.WaitForAssertion(() => ctx.JSInterop.VerifyInvoke("revealInElement"));
    }

    /// <summary>An IJSRuntime that is not in-process (as on a server or
    /// a test host): mapLayoutTier answers when <see cref="Tier"/> is
    /// completed; every other call goes to <paramref name="others"/>, bUnit's,
    /// which also serves the virtual list.</summary>
    private sealed class AsyncOnlyJsRuntime(Microsoft.JSInterop.IJSRuntime others) : Microsoft.JSInterop.IJSRuntime
    {
        // The answers live on a separate non-interop type: the Blazor
        // BL0016 analyzer treats every call on an IJSRuntime
        // implementation as a JS interop call, the fake's own included.
        private readonly TierAnswers _answers = new();

        public TaskCompletionSource<string?> Tier => _answers.Tier;

        // What is forwarded is the caller's to guard.
#pragma warning disable BL0016
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => identifier == "mapLayoutTier" ? _answers.Answer<TValue>() : others.InvokeAsync<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => identifier == "mapLayoutTier" ? _answers.Answer<TValue>() : others.InvokeAsync<TValue>(identifier, cancellationToken, args);
#pragma warning restore BL0016

        private sealed class TierAnswers
        {
            public TaskCompletionSource<string?> Tier { get; } = new();

            public async ValueTask<TValue> Answer<TValue>()
            {
                object? tier = await Tier.Task;
                return (TValue)tier!;
            }
        }
    }

    [Test]
    public async Task Reverse_Button_Keeps_Accessible_Name()
    {
        // app.css shows the glyph on a compact map and the word
        // elsewhere; the markup carries both, and the aria-label names
        // the button for a screen reader on every tier.
        using var ctx = NewContext();
        int reversed = 0;
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Coords, ThreeWaypoints)
            .Add(x => x.OnReverse, EventCallback.Factory.Create(this, () => reversed++)));

        var reverse = cut.Find("button.route-edit-reverse");
        await Assert.That(reverse.GetAttribute("aria-label")).IsEqualTo("Reverse waypoint order");
        await Assert.That(reverse.QuerySelector(".route-edit-glyph")!.GetAttribute("aria-hidden"))
            .IsEqualTo("true");
        await Assert.That(reverse.QuerySelector(".route-edit-word")!.TextContent.Trim())
            .IsEqualTo("Reverse");
        await Assert.That(reverse.HasAttribute("disabled")).IsFalse();
        reverse.Click();
        await Assert.That(reversed).IsEqualTo(1);
    }

    [Test]
    [Arguments(true, false, true)]
    [Arguments(false, false, false)]
    [Arguments(true, true, false)]
    public async Task Undo_Is_Offered_Once_There_Is_Something_To_Take_Back(bool canUndo, bool saving, bool offered)
    {
        using var ctx = NewContext();
        int undone = 0;
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Coords, ThreeWaypoints)
            .Add(x => x.CanUndo, canUndo)
            .Add(x => x.Saving, saving)
            .Add(x => x.OnUndo, EventCallback.Factory.Create(this, () => undone++)));

        var undo = cut.Find("button[aria-label='Undo the last change']");
        await Assert.That(undo.HasAttribute("disabled")).IsEqualTo(!offered);
        if (offered) undo.Click();
        await Assert.That(undone).IsEqualTo(offered ? 1 : 0);
    }

    [Test]
    public async Task Reverse_Disabled_Below_Two_Waypoints()
    {
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, new[] { new[] { 48.2, 11.5 } }));

        await Assert.That(cut.Find("button.route-edit-reverse").HasAttribute("disabled")).IsTrue();
    }

    [Test]
    public async Task PointLabels_ShownUnderTheirRows()
    {
        // Editing an imported PredictWind route: each row shows the
        // point's decoded name under its coordinate.
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Coords, ThreeWaypoints)
            .Add(x => x.PointLabels, new string?[] { "2026-12-15 16:00 · TWS 13.9 kn", null, "<b>Buoy</b>" }));

        var rows = cut.FindAll("li.route-edit-wp-row");
        await Assert.That(rows[0].QuerySelector(".route-edit-wp-label")!.TextContent).IsEqualTo("2026-12-15 16:00 · TWS 13.9 kn");
        await Assert.That(rows[0].QuerySelector(".route-edit-wp-label")!.GetAttribute("title")).IsEqualTo("2026-12-15 16:00 · TWS 13.9 kn");
        await Assert.That(rows[1].QuerySelector(".route-edit-wp-label")).IsNull();
        // Rendered as text, not markup.
        await Assert.That(rows[2].QuerySelector(".route-edit-wp-label")!.TextContent).IsEqualTo("<b>Buoy</b>");
        await Assert.That(rows[2].QuerySelector("b")).IsNull();
    }

    [Test]
    public async Task NoPointLabels_RowsUnchanged()
    {
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p.Add(x => x.Coords, ThreeWaypoints));

        await Assert.That(cut.FindAll(".route-edit-wp-label").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".route-edit-wp-text").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".route-edit-wp-coord").Count).IsEqualTo(3);
    }

    [Test]
    public async Task PointLabels_ShorterThanCoords_ExtraRowsHaveNone()
    {
        // The poll can briefly hold labels for the previous edit step.
        using var ctx = NewContext();
        var cut = ctx.Render<RouteEditPanel>(p => p
            .Add(x => x.Coords, ThreeWaypoints)
            .Add(x => x.PointLabels, new string?[] { "a" }));

        await Assert.That(cut.FindAll(".route-edit-wp-label").Count).IsEqualTo(1);
    }
}

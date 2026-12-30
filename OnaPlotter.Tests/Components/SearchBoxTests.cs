using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Components.Layout;
using OnaPlotter.Components.Shared;
using OnaPlotter.Services.Places;
using OnaPlotter.Services.State;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the topbar place-search component. The interesting
/// surface is the dropdown lifecycle (open / close, highlight,
/// keyboard nav, pick callback) and the debounce gate - not the
/// IPlaceSearchService implementation itself, which is unit-tested
/// elsewhere. The debounce runs on a fake clock.
/// </summary>
public class SearchBoxTests
{
    /// <summary>Test stub: returns whatever the test sets in
    /// <see cref="NextResults"/>. Records every call so tests can
    /// assert call count + most-recent query. Optional Gate parks
    /// the call until the test releases it (used to prove that a
    /// late response from a stale query doesn't clobber the
    /// dropdown after a fresher keystroke landed).</summary>
    private sealed class StubSearch : IPlaceSearchService
    {
        public IReadOnlyList<PlaceResult> NextResults { get; set; } = [];
        public int CallCount { get; private set; }
        public string? LastQuery { get; private set; }
        public TaskCompletionSource? Gate { get; set; }
        public CancellationToken LastSeenCt { get; private set; }
        public Exception? Fail { get; set; }
        /// <summary>Whether a held call ends when it is cancelled, as a
        /// request does, instead of answering all the same.</summary>
        public bool HonoursCancel { get; set; }
        public async Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
        {
            CallCount++;
            LastQuery = query;
            LastSeenCt = ct;
            if (Gate is not null) await Gate.Task.WaitAsync(HonoursCancel ? ct : default);
            if (Fail is not null) throw Fail;
            return NextResults;
        }
    }

    private readonly TimerAwareFakeTimeProvider _time = new(TestClock.FixedUtcNow);
    private readonly RecordingLogger<SearchBox> _log = new();

    private IRenderedComponent<SearchBox> Render(
        Bunit.BunitContext ctx,
        StubSearch search,
        EventCallback<PlaceResult>? onPicked = null,
        EventCallback? onCleared = null,
        List<bool>? expandedLog = null,
        StubSearch? own = null)
    {
        ctx.Services.AddSingleton(new MergedPlaceSearchService(own ?? new StubSearch(), search));
        ctx.Services.AddSingleton<ChartHold>();
        ctx.Services.AddSingleton<TimeProvider>(_time);
        ctx.Services.AddSingleton<ILogger<SearchBox>>(_log);
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var onExpanded = expandedLog is null
            ? EventCallback<bool>.Empty
            : EventCallback.Factory.Create<bool>(new object(), expandedLog.Add);
        return ctx.Render<SearchBox>(p => p
            .Add(x => x.OnPicked, onPicked ?? EventCallback<PlaceResult>.Empty)
            .Add(x => x.OnCleared, onCleared ?? EventCallback.Empty)
            .Add(x => x.OnExpandedChanged, onExpanded));
    }

    /// <summary>Renders the box and taps the phone magnifier, the way a
    /// helm opens the search on a 390 px phone.</summary>
    private async Task<IRenderedComponent<SearchBox>> RenderExpanded(
        Bunit.BunitContext ctx, StubSearch search, List<bool> expandedLog,
        EventCallback<PlaceResult>? onPicked = null)
    {
        var cut = Render(ctx, search, onPicked, expandedLog: expandedLog);
        await cut.Find(".topbar-search-toggle").ClickAsync(new MouseEventArgs());
        return cut;
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    /// <summary>Changes the input's text and waits until the box waits out the
    /// pause after it. The result ends with that search.</summary>
    private async Task<Task> PressKeyAsync(IRenderedComponent<SearchBox> cut, string text)
    {
        int armed = _time.TimersCreated + 1;
        var key = cut.Find(".topbar-search-input").InputAsync(new() { Value = text });
        await _time.WaitForTimersCreatedAsync(armed);
        return key;
    }

    /// <summary>Types the text and lets the pause pass, so that the search is
    /// out. The result ends with that search.</summary>
    private async Task<Task> StartSearchAsync(IRenderedComponent<SearchBox> cut, string text)
    {
        var search = await PressKeyAsync(cut, text);
        _time.Advance(SearchBox.Debounce);
        // Behind what the pause's end has queued on the renderer.
        await cut.InvokeAsync(() => { });
        return search;
    }

    /// <summary>Types the text and waits for what it finds.</summary>
    private async Task TypeAsync(IRenderedComponent<SearchBox> cut, string text) =>
        await (await StartSearchAsync(cut, text)).WaitAsync(Bound);

    private static bool IsExpanded(IRenderedComponent<SearchBox> cut) =>
        cut.Find(".topbar-search").ClassList.Contains("topbar-search--expanded");

    private static int FocusCalls(Bunit.BunitContext ctx) =>
        ctx.JSInterop.Invocations.Count(i => i.Identifier == "Blazor._internal.domWrapper.focus");

    private static PlaceResult Pl(string name, double lat = 47.0, double lon = 8.0) =>
        new(name, $"{name} - locality, country", lat, lon, PlaceSource.Photon);

    [Test]
    public async Task Empty_Input_Renders_Just_The_Field()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch();
        var cut = Render(ctx, search);

        await Assert.That(cut.Find(".topbar-search-input")).IsNotNull();
        // No dropdown, no spinner, no clear button.
        await Assert.That(cut.FindAll(".topbar-search-dropdown").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".topbar-search-spinner").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".topbar-search-clear").Count).IsEqualTo(0);
        // Inner provider not called.
        await Assert.That(search.CallCount).IsEqualTo(0);
    }

    [Test]
    public async Task The_Results_Hold_The_Chart_And_Close_When_The_Layout_Hides_Them()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new StubSearch { NextResults = [Pl("Berlin")] });
        await TypeAsync(cut, "ber");
        var chart = ctx.Services.GetRequiredService<ChartHold>();
        await Assert.That(chart.IsHeld).IsTrue();

        // A phone's width hides them with the field.
        await cut.InvokeAsync(() => cut.FindComponent<HoldsChart>().Instance.OnShown(false));

        await Assert.That(chart.IsHeld).IsFalse();
        await Assert.That(cut.FindAll(".topbar-search-dropdown")).IsEmpty();
    }

    [Test]
    public async Task Typing_Triggers_Search_And_Renders_Results()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = new[] { Pl("Berlin"), Pl("Bremen") },
        };
        var cut = Render(ctx, search);

        await TypeAsync(cut, "ber");

        await Assert.That(search.CallCount).IsEqualTo(1);
        await Assert.That(search.LastQuery).IsEqualTo("ber");

        var rows = cut.FindAll(".topbar-search-row");
        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows[0].QuerySelector(".topbar-search-name")!.TextContent)
            .IsEqualTo("Berlin");
    }

    [Test]
    public async Task Empty_Result_Renders_No_Results_Message_With_Connection_Hint()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = Array.Empty<PlaceResult>() };
        var cut = Render(ctx, search);

        await TypeAsync(cut, "zzz");

        // Dropdown opens with the empty-state placeholder, no rows.
        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(0);
        // The empty-state is two-line: a "No results" title and a
        // softer "Check your connection?" hint. Phase 4 added the
        // hint so an offline / rate-limited geocoder failure surfaces
        // a recoverable cue instead of looking like a real miss.
        await Assert.That(cut.Find(".topbar-search-empty-title").TextContent.Trim())
            .IsEqualTo("No results");
        await Assert.That(cut.Find(".topbar-search-empty-hint").TextContent.Trim())
            .IsEqualTo("Check your connection?");
    }

    [Test]
    public async Task ArrowDown_Then_Enter_Picks_Highlighted_Row()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = new[] { Pl("Berlin", 52.5, 13.4), Pl("Bremen", 53.1, 8.8) },
        };
        PlaceResult? picked = null;
        var onPicked = EventCallback.Factory.Create<PlaceResult>(
            new object(), r => picked = r);
        var cut = Render(ctx, search, onPicked);

        await TypeAsync(cut, "br");
        // Default highlight is index 0; press ArrowDown to move to 1.
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await Assert.That(cut.FindAll("[role=option]").Select(o => o.GetAttribute("aria-selected") ?? "")).IsEquivalentTo(["false", "true"], CollectionOrdering.Matching);
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        await Assert.That(picked).IsNotNull();
        await Assert.That(picked!.Name).IsEqualTo("Bremen");
        await Assert.That(picked.Lat).IsEqualTo(53.1);
    }

    [Test]
    public async Task Escape_With_Query_Clears_Input()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = new[] { Pl("Berlin") },
        };
        var cut = Render(ctx, search);

        await TypeAsync(cut, "ber");
        // Dropdown open, results visible.
        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(1);

        // Escape with results-open: closes dropdown, keeps the query.
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        await Assert.That(cut.FindAll(".topbar-search-dropdown").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Click_Clear_Button_Resets_State()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = new[] { Pl("Berlin") } };
        var cut = Render(ctx, search);

        await TypeAsync(cut, "ber");
        await Assert.That(cut.FindAll(".topbar-search-clear").Count).IsEqualTo(1);

        await cut.Find(".topbar-search-clear").ClickAsync(new MouseEventArgs());
        // Clear hides dropdown + removes the clear button (input empty).
        await Assert.That(cut.FindAll(".topbar-search-dropdown").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".topbar-search-clear").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Pick_Via_Mousedown_Fires_OnPicked()
    {
        // Mousedown is used (not click) so the dropdown closes BEFORE
        // the input loses focus. This test pins that path.
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = new[] { Pl("Marathon", 24.7, -81.1) },
        };
        PlaceResult? picked = null;
        var onPicked = EventCallback.Factory.Create<PlaceResult>(
            new object(), r => picked = r);
        var cut = Render(ctx, search, onPicked);

        await TypeAsync(cut, "marathon");
        await cut.Find(".topbar-search-row").MouseDownAsync(new());

        await Assert.That(picked).IsNotNull();
        await Assert.That(picked!.Lat).IsEqualTo(24.7);
        await Assert.That(picked.Lon).IsEqualTo(-81.1);
    }

    [Test]
    public async Task Two_Keystrokes_Each_Trigger_A_Search_With_Latest_Query()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = new[] { Pl("Berlin") },
        };
        var cut = Render(ctx, search);

        await TypeAsync(cut, "ber");
        await TypeAsync(cut, "berl");

        await Assert.That(search.CallCount).IsEqualTo(2);
        await Assert.That(search.LastQuery).IsEqualTo("berl");
    }

    [Test]
    public async Task Enter_During_A_Search_Picks_Nothing()
    {
        // The rows on screen answer the query before the one being searched.
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = [Pl("Berlin"), Pl("Bern")] };
        PlaceResult? picked = null;
        var cut = Render(ctx, search, EventCallback.Factory.Create<PlaceResult>(new object(), r => picked = r));
        await TypeAsync(cut, "ber");
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        search.Gate = new TaskCompletionSource();
        var typing = await StartSearchAsync(cut, "brem");
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        await Assert.That(picked).IsNull();
        search.Gate.SetResult();
        await typing.WaitAsync(Bound);
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await Assert.That(picked!.Name).IsEqualTo("Berlin");
    }

    [Test]
    public async Task A_Pick_During_A_Search_Ends_It()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = [Pl("Berlin")] };
        var cut = Render(ctx, search);
        await TypeAsync(cut, "ber");
        search.Gate = new TaskCompletionSource();
        var typing = await StartSearchAsync(cut, "berl");

        await cut.Find(".topbar-search-row").MouseDownAsync(new());

        await Assert.That(cut.FindAll(".topbar-search-spinner")).IsEmpty();
        await Assert.That(cut.FindAll(".topbar-search-clear").Count).IsEqualTo(1);
        search.Gate.SetResult();
        await typing.WaitAsync(Bound);
        await Assert.That(cut.FindAll(".topbar-search-dropdown")).IsEmpty();
    }

    [Test]
    public async Task After_A_Tap_On_An_Older_Row_Enter_Picks_Again()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = [Pl("Berlin"), Pl("Bern")] };
        PlaceResult? picked = null;
        var cut = Render(ctx, search, EventCallback.Factory.Create<PlaceResult>(new object(), r => picked = r));
        await TypeAsync(cut, "ber");
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        search.Gate = new TaskCompletionSource();
        var typing = await StartSearchAsync(cut, "berl");

        await cut.Find(".topbar-search-row").MouseDownAsync(new());
        search.Gate.SetResult();
        await typing.WaitAsync(Bound);
        await cut.Find(".topbar-search").FocusOutAsync(new());
        await cut.Find(".topbar-search-input").FocusInAsync(new());
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        await Assert.That(picked!.Name).IsEqualTo("Bern");
    }

    [Test]
    public async Task After_A_Pick_The_Next_Blur_Closes_The_List()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new StubSearch { NextResults = [Pl("Berlin")] });
        await TypeAsync(cut, "ber");
        await cut.Find(".topbar-search-row").MouseDownAsync(new());

        await cut.Find(".topbar-search-input").FocusInAsync(new());
        await cut.Find(".topbar-search").FocusOutAsync(new());

        await Assert.That(cut.FindAll(".topbar-search-dropdown")).IsEmpty();
    }

    [Test]
    public async Task A_Blur_Right_After_A_Key_Keeps_The_List_Closed()
    {
        // The focus is gone, so no later blur would close it.
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = [Pl("Berlin")] };
        var cut = Render(ctx, search);
        var typing = await PressKeyAsync(cut, "ber");

        await cut.Find(".topbar-search").FocusOutAsync(new());
        _time.Advance(SearchBox.Debounce);
        await typing.WaitAsync(Bound);

        await Assert.That(search.CallCount).IsEqualTo(1);
        await Assert.That(cut.FindAll(".topbar-search-dropdown")).IsEmpty();
    }

    [Test]
    public async Task Focus_Back_During_A_Search_Shows_Its_Results()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = [Pl("Berlin")], Gate = new TaskCompletionSource() };
        var cut = Render(ctx, search);
        var typing = await StartSearchAsync(cut, "ber");
        await cut.Find(".topbar-search").FocusOutAsync(new());
        await cut.Find(".topbar-search-input").FocusInAsync(new());

        search.Gate.SetResult();
        await typing.WaitAsync(Bound);

        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(1);
    }

    [Test]
    public async Task ArrowUp_Clamps_At_Zero_And_Default_Enter_Picks_First()
    {
        // Three-in-one: ArrowUp at index 0 stays at 0; ArrowDown past
        // last row stays at last; default-highlight Enter picks the
        // first row (no arrow press needed).
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = new[] { Pl("A", 1, 1), Pl("B", 2, 2) },
        };
        PlaceResult? picked = null;
        var onPicked = EventCallback.Factory.Create<PlaceResult>(
            new object(), r => picked = r);
        var cut = Render(ctx, search, onPicked);
        await TypeAsync(cut, "a");

        // ArrowUp at index 0: still index 0.
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" });
        // ArrowDown past last (twice): clamped at index 1 (last).
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        // ArrowUp from last: back to index 0.
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" });
        // Enter on default index 0.
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        await Assert.That(picked).IsNotNull();
        await Assert.That(picked!.Name).IsEqualTo("A");
    }

    [Test]
    public async Task Escape_With_Empty_Query_Is_NoOp()
    {
        // Escape on an empty query (no results, dropdown closed):
        // shouldn't throw, shouldn't fire OnCleared spuriously.
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch();
        bool clearedFired = false;
        var onCleared = EventCallback.Factory.Create(
            new object(), () => clearedFired = true);
        var cut = Render(ctx, search, onCleared: onCleared);

        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        await Assert.That(clearedFired).IsFalse();
    }

    [Test]
    public async Task HandleClear_Fires_OnCleared_Callback()
    {
        // The clear button must invoke OnCleared so the parent can
        // take the search pin off the chart. Without this the
        // pin lingers on the chart after the helm clears the input.
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = new[] { Pl("Berlin") },
        };
        bool clearedFired = false;
        var onCleared = EventCallback.Factory.Create(
            new object(), () => clearedFired = true);
        var cut = Render(ctx, search, onCleared: onCleared);

        await TypeAsync(cut, "ber");
        await cut.Find(".topbar-search-clear").ClickAsync(new MouseEventArgs());

        await Assert.That(clearedFired).IsTrue();
    }

    [Test]
    public async Task FocusOut_Closes_Dropdown_FocusIn_Reopens_With_Existing_Results()
    {
        // The helm clicks away then back into a populated input.
        // The dropdown should close on blur, and re-open on refocus
        // when results are still available + the query is non-empty.
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = new[] { Pl("Berlin") },
        };
        var cut = Render(ctx, search);

        await TypeAsync(cut, "ber");
        await Assert.That(cut.FindAll(".topbar-search-dropdown").Count).IsEqualTo(1);

        await cut.Find(".topbar-search").FocusOutAsync(new());
        await Assert.That(cut.FindAll(".topbar-search-dropdown").Count).IsEqualTo(0);

        await cut.Find(".topbar-search-input").FocusInAsync(new());
        await Assert.That(cut.FindAll(".topbar-search-dropdown").Count).IsEqualTo(1);
    }

    [Test]
    public async Task Long_Query_Truncated_To_MaxQueryLength_Before_Service_Call()
    {
        // PARA-004: paste a multi-KB string into the input. The
        // SearchBox must cap the helm-typed query at MaxQueryLength
        // before invoking the geocoder, so the cache key + URL stay
        // bounded regardless of input.
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch
        {
            NextResults = Array.Empty<PlaceResult>(),
        };
        var cut = Render(ctx, search);

        // 5 KB pasted blob.
        var paste = new string('X', 5_000);
        await TypeAsync(cut, paste);

        await Assert.That(search.LastQuery!.Length).IsEqualTo(SearchBox.MaxQueryLength);
    }

    [Test]
    public async Task Keys_Within_The_Debounce_Make_One_Search()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch();
        var cut = Render(ctx, search);

        var first = await PressKeyAsync(cut, "b");
        _time.Advance(SearchBox.Debounce / 2);
        var second = await PressKeyAsync(cut, "be");
        _time.Advance(SearchBox.Debounce / 2);
        await TypeAsync(cut, "ber");
        await Task.WhenAll(first, second).WaitAsync(Bound);

        await Assert.That(search.CallCount).IsEqualTo(1);
        await Assert.That(search.LastQuery).IsEqualTo("ber");
    }

    [Test]
    public async Task A_Search_That_Fails_Is_Logged_And_The_Next_One_Runs()
    {
        using var ctx = new Bunit.BunitContext();
        var fault = new InvalidOperationException("broken");
        var search = new StubSearch { NextResults = [Pl("Berlin")], Fail = fault };
        var cut = Render(ctx, search);

        await TypeAsync(cut, "ber");

        await Assert.That(_log.Entries.Single().Exception).IsSameReferenceAs(fault);
        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
        await Assert.That(cut.FindAll(".topbar-search-spinner")).IsEmpty();
        await Assert.That(cut.FindAll(".topbar-search-row")).IsEmpty();

        search.Fail = null;
        await TypeAsync(cut, "berl");
        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("next input")]
    [Arguments("clear")]
    [Arguments("pick")]
    [Arguments("dispose")]
    public async Task A_Search_No_Longer_Wanted_Is_Cancelled(string by)
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = [Pl("Berlin")] };
        var cut = Render(ctx, search);
        await TypeAsync(cut, "ber");
        search.Gate = new TaskCompletionSource();
        search.HonoursCancel = true;
        var typing = await StartSearchAsync(cut, "berl");
        var token = search.LastSeenCt;
        await Assert.That(token.IsCancellationRequested).IsFalse();

        switch (by)
        {
            case "next input": _ = await PressKeyAsync(cut, "berli"); break;
            case "clear": await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
                          await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" }); break;
            case "pick": await cut.Find(".topbar-search-row").MouseDownAsync(new()); break;
            default: await ctx.DisposeComponentsAsync(); break;
        }

        await Assert.That(token.IsCancellationRequested).IsTrue();
        await typing.WaitAsync(Bound);
        await Assert.That(_log.Entries).IsEmpty();
    }

    [Test]
    public async Task An_Answer_That_Was_In_When_The_Cancel_Came_Is_Dropped()
    {
        using var ctx = new Bunit.BunitContext();
        var late = new TaskCompletionSource();
        var search = new StubSearch { NextResults = [Pl("Berlin")], Gate = late };
        var cut = Render(ctx, search);
        var first = await StartSearchAsync(cut, "ber");
        search.Gate = new TaskCompletionSource();
        var second = await StartSearchAsync(cut, "brem");

        late.SetResult();
        await first.WaitAsync(Bound);

        await Assert.That(cut.FindAll(".topbar-search-row")).IsEmpty();
        search.Gate.SetResult();
        await second.WaitAsync(Bound);
        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_Spinner_Stays_For_The_Newest_Search()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { Gate = new TaskCompletionSource(), HonoursCancel = true };
        var cut = Render(ctx, search);
        var first = await StartSearchAsync(cut, "ber");

        var second = await StartSearchAsync(cut, "berl");
        await first.WaitAsync(Bound);

        await Assert.That(cut.FindAll(".topbar-search-spinner").Count).IsEqualTo(1);
        search.Gate.SetResult();
        await second.WaitAsync(Bound);
        await Assert.That(cut.FindAll(".topbar-search-spinner")).IsEmpty();
    }

    [Test]
    public async Task Own_Places_Show_While_The_Online_Search_Runs()
    {
        using var ctx = new Bunit.BunitContext();
        var own = new StubSearch { NextResults = [Pl("Anchorage"), Pl("Buoy")] };
        var online = new StubSearch { NextResults = [Pl("Online")], Gate = new TaskCompletionSource() };
        PlaceResult? picked = null;
        var cut = Render(ctx, online, EventCallback.Factory.Create<PlaceResult>(new object(), r => picked = r), own: own);
        var typing = await StartSearchAsync(cut, "a");

        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(2);
        await Assert.That(cut.FindAll(".topbar-search-spinner").Count).IsEqualTo(1);
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        online.Gate.SetResult();
        await typing.WaitAsync(Bound);

        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(3);
        await Assert.That(cut.FindAll(".topbar-search-spinner")).IsEmpty();
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await Assert.That(picked!.Name).IsEqualTo("Buoy");
    }

    [Test]
    public async Task No_Results_Is_Not_Said_Before_The_Online_Search_Ended()
    {
        using var ctx = new Bunit.BunitContext();
        var online = new StubSearch { Gate = new TaskCompletionSource() };
        var cut = Render(ctx, online);
        var typing = await StartSearchAsync(cut, "zzz");

        await Assert.That(cut.FindAll(".topbar-search-empty")).IsEmpty();

        online.Gate.SetResult();
        await typing.WaitAsync(Bound);
        await Assert.That(cut.FindAll(".topbar-search-empty").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(1)] // the own places of this text stay
    [Arguments(0)] // the rows of the text before go
    public async Task An_Online_Fault_Leaves_What_Was_Found_For_The_Text(int ownHits)
    {
        using var ctx = new Bunit.BunitContext();
        var own = new StubSearch();
        var online = new StubSearch { NextResults = [Pl("Old"), Pl("Older")] };
        var cut = Render(ctx, online, own: own);
        await TypeAsync(cut, "old");

        own.NextResults = [.. Enumerable.Repeat(Pl("Buoy"), ownHits)];
        online.Fail = new InvalidOperationException("broken");
        await TypeAsync(cut, "buoy");

        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(ownHits);
        await Assert.That(cut.FindAll(".topbar-search-spinner")).IsEmpty();
    }

    // ---- Phone-width magnifier / expand contract ----
    // CSS shows the magnifier and hides the input on phone viewports;
    // these tests pin the state machine behind it (the CSS itself is
    // checked in the browser).

    [Test]
    public async Task Collapsed_By_Default_With_Magnifier_Reporting_Not_Expanded()
    {
        using var ctx = new Bunit.BunitContext();
        var log = new List<bool>();
        var cut = Render(ctx, new StubSearch(), expandedLog: log);

        await Assert.That(IsExpanded(cut)).IsFalse();
        await Assert.That(cut.Find(".topbar-search-toggle").GetAttribute("aria-expanded")).IsEqualTo("false");
        await Assert.That(cut.Find(".topbar-search-toggle").GetAttribute("aria-label")).IsEqualTo("Search for a place");
        await Assert.That(log.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Tapping_Magnifier_Expands_Notifies_And_Focuses_Input()
    {
        // Helm taps the magnifier: the input shows, the topbar is told
        // to make room, and the caret lands in the input so the phone
        // keyboard comes up without a second tap.
        using var ctx = new Bunit.BunitContext();
        var log = new List<bool>();
        var cut = await RenderExpanded(ctx, new StubSearch(), log);

        await Assert.That(IsExpanded(cut)).IsTrue();
        await Assert.That(cut.Find(".topbar-search-toggle").GetAttribute("aria-expanded")).IsEqualTo("true");
        await Assert.That(string.Join(",", log)).IsEqualTo("True");
        await Assert.That(FocusCalls(ctx)).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)] // a tap on the chart takes the focus
    [Arguments(true)]
    public async Task An_Empty_Expanded_Input_Collapses(bool escape)
    {
        // Nothing typed, so the magnifier comes back.
        using var ctx = new Bunit.BunitContext();
        var log = new List<bool>();
        var cut = await RenderExpanded(ctx, new StubSearch(), log);

        if (escape)
            await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        else
            await cut.Find(".topbar-search").FocusOutAsync(new());

        await Assert.That(IsExpanded(cut)).IsFalse();
        await Assert.That(string.Join(",", log)).IsEqualTo("True,False");
    }

    [Test]
    public async Task FocusOut_With_Typed_Query_Stays_Expanded()
    {
        // Helm typed "mar" and glanced at the chart: the query stays on
        // screen so they can refine it.
        using var ctx = new Bunit.BunitContext();
        var log = new List<bool>();
        var cut = await RenderExpanded(ctx, new StubSearch { NextResults = new[] { Pl("Marina") } }, log);

        await TypeAsync(cut, "mar");
        await cut.Find(".topbar-search").FocusOutAsync(new());

        await Assert.That(IsExpanded(cut)).IsTrue();
        await Assert.That(string.Join(",", log)).IsEqualTo("True");
    }

    [Test]
    public async Task Pick_Collapses_Before_Reporting_The_Pick()
    {
        // After a pick the map flies; the search folds away first so
        // the zoom pair is back for the arrival.
        using var ctx = new Bunit.BunitContext();
        var log = new List<bool>();
        int logCountAtPick = -1;
        var onPicked = EventCallback.Factory.Create<PlaceResult>(
            new object(), _ => logCountAtPick = log.Count);
        var cut = await RenderExpanded(ctx, new StubSearch { NextResults = new[] { Pl("Marina") } }, log, onPicked);

        await TypeAsync(cut, "mar");
        await cut.Find(".topbar-search-row").MouseDownAsync(new());

        await Assert.That(string.Join(",", log)).IsEqualTo("True,False");
        await Assert.That(logCountAtPick).IsEqualTo(2);
        await Assert.That(IsExpanded(cut)).IsFalse();
    }

    [Test]
    public async Task Escape_When_Collapsed_Does_Not_Report_A_Change()
    {
        // Desktop / iPad never expand; Escape there must not tell the
        // topbar anything changed.
        using var ctx = new Bunit.BunitContext();
        var log = new List<bool>();
        var cut = Render(ctx, new StubSearch(), expandedLog: log);

        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        await Assert.That(log.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Clear_Keeps_Expanded_And_Refocuses_Input()
    {
        // Helm clears a wrong query to type another: the input stays
        // open and focused rather than folding away under their thumb.
        using var ctx = new Bunit.BunitContext();
        var log = new List<bool>();
        var cut = await RenderExpanded(ctx, new StubSearch { NextResults = new[] { Pl("Marina") } }, log);

        await TypeAsync(cut, "mar");
        await cut.Find(".topbar-search-clear").ClickAsync(new MouseEventArgs());

        await Assert.That(IsExpanded(cut)).IsTrue();
        await Assert.That(string.Join(",", log)).IsEqualTo("True");
        await Assert.That(FocusCalls(ctx)).IsEqualTo(2);
    }

    [Test]
    public async Task Clear_When_Collapsed_Does_Not_Steal_Focus()
    {
        // Desktop: clearing via the x button must not yank focus back
        // into the input; that refocus is a phone-expanded behaviour.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new StubSearch { NextResults = new[] { Pl("Marina") } });

        await TypeAsync(cut, "mar");
        await cut.Find(".topbar-search-clear").ClickAsync(new MouseEventArgs());

        await Assert.That(FocusCalls(ctx)).IsEqualTo(0);
    }

    [Test]
    public async Task Enter_Picks_The_Row_Under_The_Mouse()
    {
        using var ctx = new Bunit.BunitContext();
        PlaceResult? picked = null;
        var cut = Render(ctx, new StubSearch { NextResults = [Pl("Berlin"), Pl("Bern")] },
            EventCallback.Factory.Create<PlaceResult>(new object(), r => picked = r));
        await TypeAsync(cut, "ber");

        await cut.FindAll(".topbar-search-row")[1].TriggerEventAsync("onmouseenter", new MouseEventArgs());
        await cut.Find(".topbar-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        await Assert.That(picked!.Name).IsEqualTo("Bern");
    }

    [Test]
    public async Task Emptying_The_Input_Closes_The_List_And_Ends_The_Search()
    {
        using var ctx = new Bunit.BunitContext();
        var search = new StubSearch { NextResults = [Pl("Berlin")], Gate = new TaskCompletionSource() };
        var cut = Render(ctx, search);
        var typing = await StartSearchAsync(cut, "ber");

        await cut.Find(".topbar-search-input").InputAsync(new() { Value = "" });
        search.Gate.SetResult();
        await typing.WaitAsync(Bound);

        await Assert.That(search.LastSeenCt.IsCancellationRequested).IsTrue();
        await Assert.That(cut.FindAll(".topbar-search-dropdown, .topbar-search-spinner, .topbar-search-clear")).IsEmpty();
        // Nor does a tap back into the input bring anything up.
        await cut.Find(".topbar-search-input").FocusInAsync(new());
        await Assert.That(cut.FindAll(".topbar-search-dropdown")).IsEmpty();
    }

    [Test]
    public async Task No_Results_Is_Not_Said_Again_When_The_Focus_Comes_Back()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new StubSearch());
        await TypeAsync(cut, "zzz");
        await cut.Find(".topbar-search").FocusOutAsync(new());

        await cut.Find(".topbar-search-input").FocusInAsync(new());

        await Assert.That(cut.FindAll(".topbar-search-dropdown")).IsEmpty();
    }

    [Test]
    public async Task A_Fault_Of_A_Search_No_Longer_Wanted_Leaves_The_Next_One_Alone()
    {
        using var ctx = new Bunit.BunitContext();
        var late = new TaskCompletionSource();
        var search = new StubSearch { Gate = late };
        var cut = Render(ctx, search);
        var first = await StartSearchAsync(cut, "ber");
        search.Gate = new TaskCompletionSource();
        var second = await StartSearchAsync(cut, "brem");

        search.Fail = new InvalidOperationException("broken");
        late.SetResult();
        await first.WaitAsync(Bound);
        await Assert.That(cut.FindAll(".topbar-search-spinner").Count).IsEqualTo(1);

        search.Fail = null;
        search.NextResults = [Pl("Bremen")];
        search.Gate.SetResult();
        await second.WaitAsync(Bound);
        await Assert.That(cut.FindAll(".topbar-search-row").Count).IsEqualTo(1);
    }

    [Test]
    public async Task Own_Places_Have_A_Badge_And_The_Online_Ones_Come_Under_A_Heading()
    {
        using var ctx = new Bunit.BunitContext();
        PlaceResult Own(string name, PlaceSource source) => new(name, name, 47, 8, source);
        var own = new StubSearch
        {
            NextResults = [Own("Dock", PlaceSource.Waypoint), Own("Fuel", PlaceSource.Note), Own("Reef", PlaceSource.Region)],
        };
        var online = new StubSearch { NextResults = [Pl("Dockum"), Own("Dokkum", PlaceSource.Nominatim)] };
        var cut = Render(ctx, online, own: own);

        await TypeAsync(cut, "do");

        await Assert.That(string.Join('|', cut.FindAll(".topbar-search-separator, .topbar-search-name").Select(row =>
                string.Join(' ', row.ChildNodes.Select(part => part.TextContent.Trim())).Trim())))
            .IsEqualTo("Dock WPT|Fuel NOTE|Reef RGN|Online|Dockum|Dokkum");
        // The second line only where it says more than the name.
        await Assert.That(cut.FindAll(".topbar-search-meta").Select(m => m.TextContent)).IsEquivalentTo(["Dockum - locality, country"]);
    }

    public static IEnumerable<Func<Exception>> Faults() =>
        [() => new JSException("no element"), () => new JSDisconnectedException("gone"), () => new ObjectDisposedException("module")];

    [Test]
    [MethodDataSource(nameof(Faults))]
    public async Task A_Pick_Counts_Also_When_The_Input_Cannot_Show_Its_Name(Exception fault)
    {
        using var ctx = new Bunit.BunitContext();
        PlaceResult? picked = null;
        var cut = Render(ctx, new StubSearch { NextResults = [Pl("Berlin")] },
            EventCallback.Factory.Create<PlaceResult>(new object(), r => picked = r));
        ctx.JSInterop.SetupModule("./js/searchBox.js").SetupVoid("setValue", _ => true).SetException(fault);
        await TypeAsync(cut, "ber");

        await cut.Find(".topbar-search-row").MouseDownAsync(new());

        await Assert.That(picked!.Name).IsEqualTo("Berlin");
        await Assert.That(ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    [Test]
    [MethodDataSource(nameof(FocusFaults))]
    public async Task An_Input_That_Cannot_Take_The_Focus_Stays_For_A_Tap_And_Folds_As_Ever(Exception fault)
    {
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetException(fault);
        var cut = await RenderExpanded(ctx, new StubSearch(), []);
        await Assert.That(IsExpanded(cut)).IsTrue();

        await cut.Find(".topbar-search").FocusOutAsync(new());

        await Assert.That(IsExpanded(cut)).IsFalse();
        await Assert.That(ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    public static IEnumerable<Func<Exception>> FocusFaults() => Faults().Take(2);
}

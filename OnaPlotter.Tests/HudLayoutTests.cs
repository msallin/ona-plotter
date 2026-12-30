using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>
/// The chart page's HUD measuring: started on the page's map element and
/// ended by the page that started it, whatever order the import, the
/// attach and the page's leaving come in; a failure is reported and
/// reaches nobody else.
/// </summary>
public class HudLayoutTests
{
    /// <summary>js/hudLayout.js as the page sees it: the calls, in order
    /// ("observeBottomStack mapDiv", "dispose").</summary>
    private sealed class Script
    {
        public List<string> Calls { get; } = [];

        /// <summary>What observeBottomStack answers (0: nothing attached).</summary>
        public int Attachment { get; set; } = 3;

        /// <summary>What measureOverlays answers.</summary>
        public Func<double[]?> OnMeasure { get; set; } = () => null;

        /// <summary>Runs inside observeBottomStack.</summary>
        public Func<Task> OnObserve { get; set; } = () => Task.CompletedTask;

        /// <summary>Runs inside observeOverlays.</summary>
        public Action OnReportStart { get; set; } = () => { };

        /// <summary>Runs inside detachBottomStack.</summary>
        public Func<Task> OnDetach { get; set; } = () => Task.CompletedTask;

        /// <summary>Runs as the module is released.</summary>
        public Action OnRelease { get; set; } = () => { };

        /// <summary>Runs inside the import.</summary>
        public Func<Task> OnImport { get; set; } = () => Task.CompletedTask;

        public async Task<TValue> Import<TValue>(object?[]? args, IJSObjectReference module)
        {
            Calls.Add($"import {args![0]}");
            await OnImport();
            return (TValue)module;
        }

        public async Task<TValue> Call<TValue>(string identifier, object?[]? args)
        {
            Calls.Add($"{identifier} {args![0]}");
            if (identifier == "detachBottomStack") await OnDetach();
            if (identifier == "observeOverlays") OnReportStart();
            if (identifier == "measureOverlays") return (TValue)(object)OnMeasure()!;
            if (identifier != "observeBottomStack") return default!;
            await OnObserve();
            return (TValue)(object)Attachment;
        }
    }

    private sealed class Runtime(Script script) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            new(script.Import<TValue>(args, new Module(script)));

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            new(script.Import<TValue>(args, new Module(script)));
    }

    private sealed class Module(Script script) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            new(script.Call<TValue>(identifier, args));

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            new(script.Call<TValue>(identifier, args));

        public ValueTask DisposeAsync()
        {
            script.Calls.Add("dispose");
            script.OnRelease();
            return ValueTask.CompletedTask;
        }
    }

    private const string Import = "import ./js/hudLayout.js";
    private const string Observe = "observeBottomStack mapDiv";
    private const string Report = "observeOverlays mapDiv";

    private readonly Script _script = new();
    private readonly RecordingLogger<HudLayoutTests> _log = new();
    private readonly TimerAwareFakeTimeProvider _time = new(TestClock.FixedUtcNow);

    private string CallsInOrder => string.Join(", ", _script.Calls);

    // The boxes at each report to the page.
    private readonly List<double[]> _reported = [];

    private HudLayout NewLayout()
    {
        HudLayout? layout = null;
        layout = new(new Runtime(_script), _log, onBoxes: () => _reported.Add(layout!.Boxes), _time);
        return layout;
    }

    [Test]
    public async Task Measures_The_Pages_Map_And_Ends_Its_Own_Attachment_Once()
    {
        var layout = NewLayout();
        await layout.AttachAsync("mapDiv");
        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, {Report}");

        await layout.DisposeAsync();
        await layout.DisposeAsync();

        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, {Report}, detachBottomStack 3, dispose");
        await Assert.That(_log.Entries).IsEmpty();
    }

    [Test]
    public async Task A_Page_That_Leaves_During_The_Import_Attaches_Nothing()
    {
        // Else it would take the measuring from the next chart page.
        var landed = new TaskCompletionSource();
        _script.OnImport = () => landed.Task;
        var layout = NewLayout();
        var attach = layout.AttachAsync("mapDiv");
        await layout.DisposeAsync();

        landed.SetResult();
        await attach;

        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, dispose");
        await Assert.That(_log.Entries).IsEmpty();
    }

    [Test]
    public async Task A_Page_That_Leaves_During_The_Attach_Ends_It_When_It_Lands()
    {
        var layout = NewLayout();
        _script.OnObserve = async () => await layout.DisposeAsync();

        await layout.AttachAsync("mapDiv");

        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, detachBottomStack 3, dispose");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Failure_Is_Reported_And_Does_Not_Reach_The_Page(bool import)
    {
        Func<Task> fail = () => throw new JSException("no module");
        if (import) _script.OnImport = fail;
        else _script.OnObserve = fail;
        var layout = NewLayout();

        await layout.AttachAsync("mapDiv");
        await layout.DisposeAsync();

        await Assert.That(_log.Entries).Count().IsEqualTo(1);
        await Assert.That(_log.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(_log.Entries[0].Message).Contains("HUD layout");
        await Assert.That(CallsInOrder).IsEqualTo(import ? Import : $"{Import}, {Observe}, dispose");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Failure_To_End_Is_Reported_And_Does_Not_Stop_The_Pages_Teardown(bool detach)
    {
        // The page releases its chart after this.
        var fail = new JSException("no observer");
        if (detach) _script.OnDetach = () => throw fail;
        else _script.OnRelease = () => throw fail;
        var layout = NewLayout();
        await layout.AttachAsync("mapDiv");

        await layout.DisposeAsync();

        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, {Report}, detachBottomStack 3, dispose");
        await Assert.That(_log.Entries).Count().IsEqualTo(1);
        await Assert.That(_log.Entries[0].Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task The_Module_Is_Released_Once_The_Measuring_Has_Ended()
    {
        var ended = new TaskCompletionSource();
        _script.OnDetach = () => ended.Task;
        var layout = NewLayout();
        await layout.AttachAsync("mapDiv");

        var left = layout.DisposeAsync();
        await Assert.That(_script.Calls[^1]).IsEqualTo("detachBottomStack 3");
        ended.SetResult();
        await left;

        await Assert.That(_script.Calls[^1]).IsEqualTo("dispose");
    }

    [Test]
    public async Task A_Failed_Attach_Whose_Release_Fails_Too_Reports_Both()
    {
        _script.OnObserve = () => throw new JSException("no observer");
        _script.OnRelease = () => throw new JSException("no release");

        await NewLayout().AttachAsync("mapDiv");

        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, dispose");
        await Assert.That(_log.Entries.Select(e => e.Level)).IsEquivalentTo([LogLevel.Error, LogLevel.Error]);
    }

    public static IEnumerable<Func<Exception>> PageGone() =>
        [() => new JSDisconnectedException("gone"), () => new ObjectDisposedException("module")];

    [Test]
    [MethodDataSource(nameof(PageGone))]
    public async Task A_Page_Going_Away_Under_The_Attach_Is_No_Failure(Exception gone)
    {
        _script.OnObserve = () => throw gone;

        await NewLayout().AttachAsync("mapDiv");

        await Assert.That(_log.Entries).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(PageGone))]
    public async Task A_Page_Going_Away_Under_A_Measurement_Leaves_The_Whole_Chart(Exception gone)
    {
        _script.OnMeasure = () => throw gone;
        var layout = NewLayout();
        await layout.AttachAsync("mapDiv");

        await Assert.That(await layout.FreeAreaAsync()).IsEqualTo(default(FitInsets));

        await Assert.That(_log.Entries).IsEmpty();
    }

    [Test]
    public async Task Nothing_To_Measure_Is_Reported_And_Ends_Nothing()
    {
        _script.Attachment = 0;
        var layout = NewLayout();

        await layout.AttachAsync("mapDiv");
        await layout.DisposeAsync();

        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, dispose");
    }

    [Test]
    public async Task The_Free_Area_Is_Measured_On_The_Pages_Map_While_It_Is_Attached()
    {
        _script.OnMeasure = () => [1000, 800, 0, 0, 1000, 90];
        var layout = NewLayout();
        await Assert.That(await layout.FreeAreaAsync()).IsEqualTo(default(FitInsets));
        await layout.AttachAsync("mapDiv");

        await Assert.That(await layout.FreeAreaAsync()).IsEqualTo(new FitInsets(0, 90, 0, 0));

        await layout.DisposeAsync();
        await Assert.That(await layout.FreeAreaAsync()).IsEqualTo(default(FitInsets));
        await Assert.That(CallsInOrder).IsEqualTo(
            $"{Import}, {Observe}, {Report}, measureOverlays mapDiv, detachBottomStack 3, dispose");
        await Assert.That(_log.Entries).IsEmpty();
    }

    [Test]
    public async Task A_Failed_Measurement_Is_Reported_And_Leaves_The_Whole_Chart()
    {
        _script.OnMeasure = () => throw new JSException("no layout");
        var layout = NewLayout();
        await layout.AttachAsync("mapDiv");

        await Assert.That(await layout.FreeAreaAsync()).IsEqualTo(default(FitInsets));

        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task The_Page_Hears_Where_The_Hud_Lies_Until_It_Leaves()
    {
        var layout = NewLayout();
        await Assert.That(layout.Boxes).IsEmpty();
        await layout.AttachAsync("mapDiv");

        layout.OnOverlays([1000, 800, 0, 0, 1000, 90]);
        layout.OnOverlays([1000, 800]);
        await layout.DisposeAsync();
        layout.OnOverlays([500, 400]);

        await Assert.That(_reported.Select(b => b.Length)).IsEquivalentTo([6, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(layout.Boxes.Length).IsEqualTo(2);
    }

    [Test]
    public async Task Reports_That_Fail_To_Start_Are_Asked_For_Again()
    {
        // Twice as long each time, up to the longest wait.
        TimeSpan[] waits = [.. new[] { 1, 2, 4, 8, 16, 30, 30 }.Select(s => TimeSpan.FromSeconds(s))];
        int fails = waits.Length;
        _script.OnReportStart = () => { if (fails-- > 0) throw new JSException("no observer"); };
        var layout = NewLayout();

        var attach = layout.AttachAsync("mapDiv");
        for (int i = 0; i < waits.Length; i++) await _time.AdvanceWhenArmedAsync(i + 1, waits[i]);
        await attach;

        await Assert.That(_script.Calls.Count(c => c == Report)).IsEqualTo(waits.Length + 1);
        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
        layout.OnOverlays([1000, 800]);
        await Assert.That(_reported.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Page_That_Leaves_Is_Not_Asked_For_Reports_Again()
    {
        _script.OnReportStart = () => throw new JSException("no observer");
        var layout = NewLayout();
        var attach = layout.AttachAsync("mapDiv");

        await layout.DisposeAsync();
        await attach;

        // The HUD was laid out all the same, and that ends.
        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, {Report}, detachBottomStack 3, dispose");
    }

    [Test]
    public async Task The_Module_Has_What_Is_Called()
    {
        string path = HudLayout.ModulePath["./".Length..];
        string js = RepoFiles.Read("OnaPlotter", "wwwroot", path);

        var exports = Regex.Matches(js, @"export function (\w+)").Select(m => m.Groups[1].Value).ToList();
        await Assert.That(exports).Contains("observeBottomStack");
        await Assert.That(exports).Contains("detachBottomStack");
        await Assert.That(exports).Contains("measureOverlays");
        await Assert.That(exports).Contains("observeOverlays");
        // The name it calls back by.
        await Assert.That(js).Contains($"'{nameof(HudLayout.OnOverlays)}'");
    }
}

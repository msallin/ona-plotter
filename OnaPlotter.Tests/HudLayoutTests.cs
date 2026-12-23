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

        /// <summary>Runs inside detachBottomStack.</summary>
        public Action OnDetach { get; set; } = () => { };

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
            if (identifier == "detachBottomStack") OnDetach();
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

    private readonly Script _script = new();
    private readonly RecordingLogger<HudLayoutTests> _log = new();

    private string CallsInOrder => string.Join(", ", _script.Calls);

    private HudLayout NewLayout() => new(new Runtime(_script), _log);

    [Test]
    public async Task Measures_The_Pages_Map_And_Ends_Its_Own_Attachment_Once()
    {
        var layout = NewLayout();
        await layout.AttachAsync("mapDiv");
        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}");

        await layout.DisposeAsync();
        await layout.DisposeAsync();

        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, detachBottomStack 3, dispose");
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
        Action fail = () => throw new JSException("no observer");
        if (detach) _script.OnDetach = fail;
        else _script.OnRelease = fail;
        var layout = NewLayout();
        await layout.AttachAsync("mapDiv");

        await layout.DisposeAsync();

        await Assert.That(CallsInOrder).IsEqualTo($"{Import}, {Observe}, detachBottomStack 3, dispose");
        await Assert.That(_log.Entries).Count().IsEqualTo(1);
        await Assert.That(_log.Entries[0].Level).IsEqualTo(LogLevel.Error);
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

    [Test]
    public async Task A_Page_Going_Away_Under_The_Attach_Is_No_Failure()
    {
        _script.OnObserve = () => throw new JSDisconnectedException("gone");

        await NewLayout().AttachAsync("mapDiv");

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
            $"{Import}, {Observe}, measureOverlays mapDiv, detachBottomStack 3, dispose");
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
    public async Task The_Module_Has_What_Is_Called_And_The_Worker_Keeps_It()
    {
        string root = OnaPlotter.Tests.Engine.RenderPartsTests.RepoRoot();
        string path = HudLayout.ModulePath["./".Length..];
        string js = await File.ReadAllTextAsync(Path.Combine(root, "OnaPlotter", "wwwroot", path));
        string sw = await File.ReadAllTextAsync(Path.Combine(root, "OnaPlotter", "wwwroot", "service-worker.js"));

        var exports = Regex.Matches(js, @"export function (\w+)").Select(m => m.Groups[1].Value).ToList();
        await Assert.That(exports).Contains("observeBottomStack");
        await Assert.That(exports).Contains("detachBottomStack");
        await Assert.That(exports).Contains("measureOverlays");
        await Assert.That(sw).Contains($"new URL('{path}', SCOPE)");
    }
}

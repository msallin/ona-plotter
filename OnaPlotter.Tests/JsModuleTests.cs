using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

public class JsModuleTests
{
    private const string Path = "./js/deadman.js";

    [Test]
    public async Task All_Who_Ask_Share_One_Import()
    {
        var js = new ImportGate();
        var module = new JsModule(js.Runtime, Path);
        await Assert.That(module.Loaded).IsNull();

        var first = module.GetAsync();
        var second = module.GetAsync();
        js.Arrive();

        await Assert.That(await first).IsSameReferenceAs(js.Module);
        await Assert.That(await second).IsSameReferenceAs(js.Module);
        await Assert.That(module.Loaded).IsSameReferenceAs(js.Module);
        await Assert.That(module.GetAsync().IsCompletedSuccessfully).IsTrue();
        await Assert.That(js.Imports).IsEqualTo(1);
    }

    [Test]
    public async Task A_Failed_Import_Is_Tried_Again()
    {
        var js = new ImportGate();
        var module = new JsModule(js.Runtime, Path);

        var first = module.GetAsync();
        js.Fail();
        await Assert.That(async () => await first).Throws<JSException>();
        await Assert.That(module.Loaded).IsNull();
        var second = module.GetAsync();
        js.Arrive();

        await Assert.That(await second).IsSameReferenceAs(js.Module);
        await Assert.That(js.Imports).IsEqualTo(2);
    }

    [Test]
    public async Task One_Who_Gives_Up_Waiting_Leaves_The_Import_To_The_Others()
    {
        var js = new ImportGate();
        var module = new JsModule(js.Runtime, Path);
        using var cts = new CancellationTokenSource();

        var given = module.GetAsync(cts.Token);
        var other = module.GetAsync();
        await cts.CancelAsync();
        await Assert.That(async () => await given).Throws<OperationCanceledException>();
        js.Arrive();

        await Assert.That(await other).IsSameReferenceAs(js.Module);
        await Assert.That(js.Imports).IsEqualTo(1);
    }

    [Test]
    public async Task Disposed_It_Releases_The_Module_And_Imports_No_More()
    {
        var js = new ImportGate();
        var module = new JsModule(js.Runtime, Path);
        var loading = module.GetAsync();
        js.Arrive();
        await loading;

        await module.DisposeAsync();
        await module.DisposeAsync();

        await Assert.That(js.Module.Disposals).IsEqualTo(1);
        await Assert.That(module.Loaded).IsNull();
        await Assert.That(async () => await module.GetAsync()).Throws<ObjectDisposedException>();
        await Assert.That(js.Imports).IsEqualTo(1);
    }

    [Test]
    public async Task Disposed_It_Is_Done_Once_The_Loaded_Module_Is_Released()
    {
        var js = new ImportGate();
        var module = new JsModule(js.Runtime, Path);
        var loading = module.GetAsync();
        js.Arrive();
        await loading;
        js.Module.Release = new TaskCompletionSource();

        var disposed = module.DisposeAsync().AsTask();

        await Assert.That(disposed.IsCompleted).IsFalse();
        js.Module.Release.SetResult();
        await disposed;
    }

    [Test]
    public async Task Disposed_While_Importing_It_Releases_The_Module_When_It_Arrives()
    {
        var js = new ImportGate();
        var module = new JsModule(js.Runtime, Path);
        var loading = module.GetAsync();

        var disposed = module.DisposeAsync();
        await Assert.That(disposed.IsCompleted).IsTrue();
        await Assert.That(js.Module.Disposals).IsEqualTo(0);
        js.Arrive();

        await Assert.That(async () => await loading).Throws<ObjectDisposedException>();
        // The release runs behind the one who waited for the module.
        await Eventually.Is(() => js.Module.Disposals == 1);
    }

    [Test]
    public async Task Never_Asked_For_Or_Failed_There_Is_Nothing_To_Release()
    {
        var js = new ImportGate();
        await new JsModule(js.Runtime, Path).DisposeAsync();
        await Assert.That(js.Imports).IsEqualTo(0);

        var module = new JsModule(js.Runtime, Path);
        var loading = module.GetAsync();
        js.Fail();
        await Assert.That(async () => await loading).Throws<JSException>();
        await module.DisposeAsync();

        await Assert.That(js.Module.Disposals).IsEqualTo(0);
    }

    /// <summary>Holds each import until the test lets it arrive or fail.
    /// The pending one runs its continuations at once, so a test sees the
    /// outcome without a wait.</summary>
    private sealed class ImportGate
    {
        private TaskCompletionSource<IJSObjectReference>? _pending;

        public ImportGate() => Runtime = new GateRuntime(this);

        public IJSRuntime Runtime { get; }
        public FakeModule Module { get; } = new();
        public int Imports { get; private set; }

        public async ValueTask<TValue> Import<TValue>()
        {
            Imports++;
            _pending = new TaskCompletionSource<IJSObjectReference>();
            return (TValue)await _pending.Task;
        }

        public void Arrive() => _pending!.SetResult(Module);
        public void Fail() => _pending!.SetException(new JSException("404"));
    }

    private sealed class GateRuntime(ImportGate gate) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => gate.Import<TValue>();

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            gate.Import<TValue>();
    }

    private sealed class FakeModule : IJSObjectReference
    {
        public int Disposals { get; private set; }
        /// <summary>Set to hold the release back.</summary>
        public TaskCompletionSource? Release { get; set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return Release is { } held ? new ValueTask(held.Task) : default;
        }
    }
}

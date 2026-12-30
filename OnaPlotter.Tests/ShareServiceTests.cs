using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class ShareServiceTests
{
    [Test]
    public async Task A_Module_That_Did_Not_Load_Is_Asked_For_Again_By_The_Next_Share()
    {
        var files = new Files { ImportFails = true };
        var toasts = new FakeToastService();
        var share = new ShareService(new Runtime(files), toasts);

        files.ImportFails = false;
        await share.ShareTextAsync("Dock", "text");

        await Assert.That(files.Imports).IsEqualTo(2);
        await Assert.That(toasts.Shown).IsEquivalentTo([(ToastLevel.Success, "Copied to clipboard")]);
    }

    [Test]
    public async Task A_Second_Tap_While_A_Share_Is_Under_Way_Only_Says_So()
    {
        var files = new Files();
        var first = new TaskCompletionSource<string>();
        files.Outcome = () => first.Task;
        var toasts = new FakeToastService();
        var share = new ShareService(new Runtime(files), toasts);

        var sharing = share.ShareTextAsync("Dock", "text");
        await share.ShareTextAsync("Dock", "text");
        first.SetResult("shared");
        await sharing;
        files.Outcome = () => Task.FromResult("copied");
        await share.ShareTextAsync("Dock", "text");

        await Assert.That(files.Shares).IsEqualTo(2);
        await Assert.That(toasts.Shown)
            .IsEquivalentTo([(ToastLevel.Info, "Still sharing"), (ToastLevel.Success, "Shared"),
                (ToastLevel.Success, "Copied to clipboard")]);
    }

    [Test]
    public async Task A_Share_That_Is_Given_Up_On_Says_Nothing()
    {
        var files = new Files { Outcome = () => Task.FromCanceled<string>(new CancellationToken(canceled: true)) };
        var toasts = new FakeToastService();

        await new ShareService(new Runtime(files), toasts).ShareTextAsync("Dock", "text");

        await Assert.That(toasts.Shown).IsEmpty();
    }

    public static IEnumerable<Func<(Func<Task<string>> Browser, (ToastLevel, string)[] Told)>> Outcomes() =>
    [
        () => (() => Task.FromResult("cancelled"), []),
        () => (() => Task.FromResult("failed"), [(ToastLevel.Error, "Couldn't share or copy.")]),
        () => (() => Task.FromException<string>(new JSDisconnectedException("gone")), []),
        () => (() => Task.FromException<string>(new JSException("broken")), [(ToastLevel.Error, "MOB share failed")]),
    ];

    [Test]
    [MethodDataSource(nameof(Outcomes))]
    public async Task The_Helm_Hears_Of_A_Share_That_Failed_And_Not_Of_One_Given_Up(Func<Task<string>> browser, (ToastLevel, string)[] told)
    {
        var toasts = new FakeToastService();
        var share = new ShareService(new Runtime(new Files { Outcome = browser }), toasts);

        await share.ShareTextAsync("MOB", "text", "MOB share");

        await Assert.That(toasts.Shown).IsEquivalentTo(told);
    }

    /// <summary>What the fake module does (kept off the interop types for the
    /// BL0016 analyzer).</summary>
    private sealed class Files
    {
        public bool ImportFails { get; set; }
        public int Imports { get; set; }
        public int Shares { get; set; }
        public Func<Task<string>> Outcome { get; set; } = () => Task.FromResult("copied");

        public ValueTask<TValue> Import<TValue>(IJSObjectReference module)
        {
            Imports++;
            return ImportFails
                ? ValueTask.FromException<TValue>(new JSException("import failed"))
                : ValueTask.FromResult((TValue)module);
        }

        public async ValueTask<TValue> Share<TValue>()
        {
            Shares++;
            return (TValue)(object)await Outcome();
        }
    }

    private sealed class Runtime(Files files) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            files.Import<TValue>(new Module(files));

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            files.Import<TValue>(new Module(files));
    }

    private sealed class Module(Files files) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => files.Share<TValue>();

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            files.Share<TValue>();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

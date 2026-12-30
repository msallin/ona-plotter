using System.Text.Json;
using Microsoft.JSInterop;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the slow-client heuristic that drives the chart's tile budget and
/// texture upload rate,
/// <see cref="ClientCapabilitiesService.ResolveIsSlowClient"/>; these tests
/// guard against accidental regressions when the regex or core threshold gets
/// tweaked.
/// </summary>
public class ClientCapabilitiesServiceTests
{
    [Test]
    [Arguments(8, "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) ...")] // desktop
    [Arguments(0, "")] // a browser that hides both
    [Arguments(8, null)] // no user agent: the cores decide
    [Arguments(5, "Mozilla/5.0 (Linux; Android 13)")] // just over the limit of 4
    // "harmful" holds "arm", which must be a word
    [Arguments(8, "Mozilla/5.0 (Windows; harmful-extension/1.0)")]
    public async Task EnoughCores_AndNoArm_IsFast(int cores, string? userAgent)
    {
        bool slow = ClientCapabilitiesService.ResolveIsSlowClient(cores, userAgent);
        await Assert.That(slow).IsFalse();
    }

    [Test]
    [Arguments(4, "Mozilla/5.0 (X11; Linux x86_64) ...")] // a Pi 4: exactly on the limit
    // ARM alone is enough: compositing is the bottleneck, not cores
    [Arguments(8, "Mozilla/5.0 (Linux; armv7l) ...")]
    [Arguments(8, "Chromium/116.0 Raspberry Pi OS")] // Raspbian's Chromium
    [Arguments(8, "Mozilla/5.0 (Linux; ARM; Tizen/4.0)")] // in capitals
    public async Task FewCores_OrArm_IsSlow(int cores, string userAgent)
    {
        bool slow = ClientCapabilitiesService.ResolveIsSlowClient(cores, userAgent);
        await Assert.That(slow).IsTrue();
    }

    [Test]
    public async Task The_Browser_Is_Asked_Once_For_Both_Signals()
    {
        var js = new NavigatorRuntime("""{"hardwareConcurrency":8,"userAgent":"Mozilla/5.0 (Linux; armv7l)"}""");
        var capabilities = new ClientCapabilitiesService(js);

        await capabilities.InitializeAsync();

        await Assert.That(capabilities.IsSlowClient).IsTrue();
        await Assert.That(js.Asked).IsEquivalentTo(["readNavigator"]);
    }

    [Test]
    [Arguments("null")]
    // An object that cannot be read must not get past the caller's guard.
    [Arguments("""{"hardwareConcurrency":2.5,"userAgent":"armv7l"}""")]
    public async Task A_Browser_Without_A_Readable_Answer_Is_Fast(string answer)
    {
        var capabilities = new ClientCapabilitiesService(new NavigatorRuntime(answer));

        await capabilities.InitializeAsync();

        await Assert.That(capabilities.IsSlowClient).IsFalse();
    }

    public static IEnumerable<Func<Exception>> NoAnswer() =>
        [() => new JSException("not a function"), () => new JSDisconnectedException("gone")];

    [Test]
    [MethodDataSource(nameof(NoAnswer))]
    public async Task A_Browser_That_Fails_To_Answer_Is_Fast(Exception fault)
    {
        var capabilities = new ClientCapabilitiesService(new NavigatorRuntime("", fault));

        await capabilities.InitializeAsync();

        await Assert.That(capabilities.IsSlowClient).IsFalse();
    }

    /// <summary>Answers every call with <paramref name="json"/>, read as
    /// Blazor reads it, or fails with <paramref name="fault"/>.</summary>
    private sealed class NavigatorRuntime(string json, Exception? fault = null) : IJSRuntime
    {
        private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

        public List<string> Asked { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            throw new NotSupportedException();

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Asked.Add(identifier);
            return fault is not null
                ? throw fault
                : ValueTask.FromResult(JsonSerializer.Deserialize<TValue>(json, Options)!);
        }
    }
}

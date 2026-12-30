using Microsoft.JSInterop;

namespace OnaPlotter.Tests.Components;

/// <summary>The page's runtime, but for one import that lands when the
/// test says.</summary>
internal sealed class HeldImport(string path)
{
    public TaskCompletionSource Arrive { get; } = new();

    public IJSRuntime Around(IJSRuntime inner) => new Runtime(this, inner);

    private async ValueTask<T> Answer<T>(IJSRuntime inner, string identifier, CancellationToken ct, object?[]? args)
    {
        if (identifier == "import" && (string?)args?[0] == path) await Arrive.Task;
        // The analyser (BL0016) wants every interop call in a try.
        try { return await inner.InvokeAsync<T>(identifier, ct, args); }
        catch (JSDisconnectedException) { throw; }
    }

    private sealed class Runtime(HeldImport held, IJSRuntime inner) : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            held.Answer<T>(inner, identifier, default, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            held.Answer<T>(inner, identifier, cancellationToken, args);
    }
}

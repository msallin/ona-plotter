using Microsoft.JSInterop;

namespace OnaPlotter.Tests;

/// <summary>A runtime with one module, whose import and calls the test
/// answers.</summary>
/// <param name="answer">Answers "import" and each function of the module, or
/// throws.</param>
internal sealed class ScriptedJs(Func<string, object?[], object?> answer)
{
    public IJSRuntime Runtime => new PageRuntime(this);
    public IJSObjectReference Module => new PageModule(this);

    // At once, as a page function that throws does in WebAssembly.
    private ValueTask<T> Answer<T>(string identifier, object?[]? args)
    {
        try
        {
            object? value = answer(identifier, args ?? []);
            return ValueTask.FromResult((T)(identifier == "import" ? Module : value)!);
        }
        catch (Exception ex) { return ValueTask.FromException<T>(ex); }
    }

    private sealed class PageRuntime(ScriptedJs js) : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => js.Answer<T>(identifier, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            js.Answer<T>(identifier, args);
    }

    private sealed class PageModule(ScriptedJs js) : IJSObjectReference
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => js.Answer<T>(identifier, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            js.Answer<T>(identifier, args);

        public async ValueTask DisposeAsync() => await js.Answer<object?>("dispose", null);
    }
}

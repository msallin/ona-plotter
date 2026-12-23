using Microsoft.JSInterop;

namespace OnaPlotter.Tests;

/// <summary>
/// Shared recording fake for the IMap*Js wrapper tests. Captures the
/// (identifier, args) tuple of every InvokeAsync call so tests can
/// assert the wrapper forwarded the right JS function name + arguments.
/// Optional flags fire one of the three relevant exceptions on the
/// next call so the wrapper's swallow / propagate behaviour can be
/// pinned independently.
/// </summary>
internal sealed class RecordingJsRef : IJSObjectReference
{
    // The recording logic lives on a separate non-interop type: the
    // Blazor BL0016 analyzer treats every call on an IJSObjectReference
    // implementation as a JS interop call, including the fake's own
    // helper methods.
    private readonly JsCallRecorder _recorder = new();

    public List<(string id, object?[] args)> Calls => _recorder.Calls;
    public bool ThrowDisconnectedNext { get => _recorder.ThrowDisconnectedNext; set => _recorder.ThrowDisconnectedNext = value; }
    public bool ThrowDisposedNext { get => _recorder.ThrowDisposedNext; set => _recorder.ThrowDisposedNext = value; }
    public bool ThrowJsExceptionNext { get => _recorder.ThrowJsExceptionNext; set => _recorder.ThrowJsExceptionNext = value; }

    /// <summary>Optional per-identifier return value override. Used by
    /// the Get* wrapper tests to pin that the wrapper hands the JS-side
    /// payload through unchanged. Keyed on the JS function id so a
    /// single fake can serve multiple Invoke calls in a sequence.</summary>
    public Dictionary<string, object?> Returns => _recorder.Returns;

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        => new(_recorder.Record<TValue>(identifier, args));

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        => new(_recorder.Record<TValue>(identifier, args));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class JsCallRecorder
    {
        public List<(string id, object?[] args)> Calls { get; } = new();
        public bool ThrowDisconnectedNext { get; set; }
        public bool ThrowDisposedNext { get; set; }
        public bool ThrowJsExceptionNext { get; set; }
        public Dictionary<string, object?> Returns { get; } = new();

        public TValue Record<TValue>(string identifier, object?[]? args)
        {
            Calls.Add((identifier, args ?? Array.Empty<object?>()));
            if (ThrowDisconnectedNext)
            {
                ThrowDisconnectedNext = false;
                throw new JSDisconnectedException("test disconnect");
            }
            if (ThrowDisposedNext)
            {
                ThrowDisposedNext = false;
                throw new ObjectDisposedException("test");
            }
            if (ThrowJsExceptionNext)
            {
                ThrowJsExceptionNext = false;
                throw new JSException("test js error");
            }
            if (Returns.TryGetValue(identifier, out var v))
                return (TValue)v!;
            return default!;
        }
    }
}

/// <summary>Structural view of a <see cref="RecordingJsRef"/>'s calls for
/// comparing two runs (a draw and the reset that re-draws it): each call as
/// its JS identifier followed by its arguments serialised to JSON, e.g.
/// <c>setAnchor[60.1,24.9,40]</c>.</summary>
internal static class RecordingJsRefExtensions
{
    public static string[] Wire(this RecordingJsRef js) =>
        js.Calls.Select(c => c.id + System.Text.Json.JsonSerializer.Serialize(c.args)).ToArray();

    /// <summary>The wire of the calls made by <paramref name="action"/>
    /// alone; the recording is cleared first and after.</summary>
    public static async Task<string[]> WireOf(this RecordingJsRef js, Func<Task> action)
    {
        js.Calls.Clear();
        await action();
        var wire = js.Wire();
        js.Calls.Clear();
        return wire;
    }
}

/// <summary>
/// <see cref="IJSRuntime"/> that answers <c>import</c> with a fresh
/// <see cref="RecordingJsRef"/> per module path, or throws a
/// <see cref="JSException"/> when the path is in <see cref="Failing"/>.
/// Builds real engine sessions through <c>MapEngineFactory</c> whose
/// calls a test can read back per module.
/// </summary>
internal sealed class ImportRecordingJsRuntime : IJSRuntime
{
    private readonly Recorder _recorder = new();
    public List<string> Imports => _recorder.Imports;
    public Dictionary<string, RecordingJsRef> Modules => _recorder.Modules;
    public HashSet<string> Failing => _recorder.Failing;

    /// <summary>The answer to <see cref="OnaPlotter.Services.Js.MapEngineFactory.ReloadProbe"/>.</summary>
    public bool ReloadWouldFail { get => _recorder.ReloadWouldFail; set => _recorder.ReloadWouldFail = value; }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        => new(_recorder.Import<TValue>(identifier, args));

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        => new(_recorder.Import<TValue>(identifier, args));

    // The recording lives on a non-interop type so the BL0016
    // analyzer does not read its helpers as interop calls.
    private sealed class Recorder
    {
        public List<string> Imports { get; } = [];
        public Dictionary<string, RecordingJsRef> Modules { get; } = [];
        public HashSet<string> Failing { get; } = [];

        public bool ReloadWouldFail { get; set; }

        public TValue Import<TValue>(string identifier, object?[]? args)
        {
            if (identifier == OnaPlotter.Services.Js.MapEngineFactory.ReloadProbe) return (TValue)(object)ReloadWouldFail;
            if (identifier != "import") throw new InvalidOperationException(identifier);
            var path = (string)args![0]!;
            Imports.Add(path);
            if (Failing.Contains(path)) throw new JSException($"import failed: {path}");
            var module = new RecordingJsRef();
            Modules[path] = module;
            return (TValue)(object)module;
        }
    }
}

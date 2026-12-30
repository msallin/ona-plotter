using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Tests.Engine;

/// <summary>A <see cref="ModuleLoader"/> whose imports land when the test says.
/// What waited for one has run when <see cref="Arrive"/> or
/// <see cref="Fail"/> returns.</summary>
internal sealed class HeldModules
{
    private TaskCompletionSource<IDisposable> _pending = new();

    public HeldModules() => Loader = new ModuleLoader((name, url) =>
    {
        Asked.Add($"{name} {url}");
        return _pending.Task;
    });

    public ModuleLoader Loader { get; }

    /// <summary>The imports, "name url".</summary>
    public List<string> Asked { get; } = [];

    /// <summary>What is asked for and what will be is there.</summary>
    public void Arrive() => _pending.SetResult(new Module());

    /// <summary>What is asked for does not load; what will be is held
    /// again.</summary>
    public void Fail(Exception why)
    {
        var failed = _pending;
        _pending = new();
        failed.SetException(why);
    }

    private sealed class Module : IDisposable
    {
        public void Dispose() { }
    }
}

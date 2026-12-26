using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Tests.Engine;

/// <summary>A page the test hides and shows (<see cref="OnHidden"/>).</summary>
internal sealed class FakePageVisibility : IPageVisibility
{
    public Action<bool>? OnHidden;
    public bool Stopped;
    /// <summary>The state a watch reports at once; null reports none.</summary>
    public bool? Initially { get; init; }
    /// <summary>Failure injection: ending the watch throws.</summary>
    public bool ThrowOnStop;

    public IDisposable Watch(Action<bool> onHidden)
    {
        // The engine and the page each watch.
        OnHidden += onHidden;
        if (Initially is { } hidden) onHidden(hidden);
        return new Stop(this, onHidden);
    }

    private sealed class Stop(FakePageVisibility v, Action<bool> watcher) : IDisposable
    {
        public void Dispose()
        {
            v.Stopped = true;
            if (v.ThrowOnStop) throw new InvalidOperationException("the watch does not end");
            v.OnHidden -= watcher;
        }
    }
}

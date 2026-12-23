using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Tests.Engine;

/// <summary>A page the test hides and shows (<see cref="OnHidden"/>).</summary>
internal sealed class FakePageVisibility : IPageVisibility
{
    public Action<bool>? OnHidden;
    public bool Stopped;
    /// <summary>Failure injection: ending the watch throws.</summary>
    public bool ThrowOnStop;

    public IDisposable Watch(Action<bool> onHidden)
    {
        OnHidden = onHidden;
        return new Stop(this);
    }

    private sealed class Stop(FakePageVisibility v) : IDisposable
    {
        public void Dispose()
        {
            v.Stopped = true;
            if (v.ThrowOnStop) throw new InvalidOperationException("the watch does not end");
        }
    }
}

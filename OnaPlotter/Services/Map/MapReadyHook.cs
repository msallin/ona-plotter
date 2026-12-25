using OnaPlotter.Engine;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The page half of the Playwright readiness hooks
/// (<c>OnaPlotter.UiTests/README.md</c>, "DOM hooks"): what the Map and
/// History pages render as <c>data-map-ready</c> on their map element
/// (<see cref="Ready"/>): <c>"0"</c> from the page's first render, <c>"1"</c>
/// once both the engine drew its first frame
/// (<see cref="IMapEngineHealth.FirstFrame"/>) and the page finished its
/// bootstrap (<see cref="MarkPageReady"/>: the state it restores is on the
/// map and its first-run overlays are decided), in either order. The page
/// renders it from its first render on, so a test can tell a page with a map
/// from one without.
/// <para>The page also learns here that the engine failed, and that it
/// recovered (<see cref="Failure"/>), and re-renders to say so.</para>
/// </summary>
public sealed class MapReadyHook : IDisposable
{
    /// <summary><c>data-map-ready</c> before the map is ready.</summary>
    public const string NotReadyValue = "0";

    /// <summary><c>data-map-ready</c> once it is.</summary>
    public const string ReadyValue = "1";

    private IMapEngineHealth? _health;
    private Action? _changed;
    private bool _pageReady;

    /// <summary><c>data-map-ready</c>.</summary>
    public string Ready => _pageReady && _health?.HasDrawnFirstFrame == true ? ReadyValue : NotReadyValue;

    /// <summary>The page's map draws nothing
    /// (<see cref="IMapEngineHealth.HasFailed"/>).</summary>
    public bool HasFailed => Failure is not null;

    /// <summary>Why it does (<see cref="IMapEngineHealth.Failure"/>); null
    /// while it draws.</summary>
    public MapEngineFailure? Failure => _health?.Failure;

    /// <summary>Follow the page's map: <paramref name="changed"/> runs now,
    /// on the map's first frame, when it fails and when it recovers. A map
    /// that already drew counts as drawn at once. Attaching again drops the
    /// previous map (the page's bootstrap mark stays).</summary>
    public void Attach(IMapEngineHealth health, Action changed)
    {
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(changed);
        Detach();
        _health = health;
        _changed = changed;
        health.FirstFrame += OnChanged;
        health.Failed += OnChanged;
        health.Recovered += OnChanged;
        changed();
    }

    /// <summary>The page finished its bootstrap; runs the change callback
    /// once. Idempotent.</summary>
    public void MarkPageReady()
    {
        if (_pageReady) return;
        _pageReady = true;
        _changed?.Invoke();
    }

    /// <summary>Stop following the map. Idempotent.</summary>
    public void Dispose()
    {
        Detach();
        _pageReady = false;
    }

    private void Detach()
    {
        if (_health is not null)
        {
            _health.FirstFrame -= OnChanged;
            _health.Failed -= OnChanged;
            _health.Recovered -= OnChanged;
        }
        _health = null;
        _changed = null;
    }

    private void OnChanged() => _changed?.Invoke();
}

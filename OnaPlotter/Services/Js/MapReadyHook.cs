using OnaPlotter.Engine;

namespace OnaPlotter.Services.Js;

/// <summary>
/// The page half of the Playwright readiness hooks
/// (<c>OnaPlotter.UiTests/README.md</c>, "DOM hooks"): what the Map and
/// History pages render on their map element, the same on every engine.
/// <list type="bullet">
///   <item><description><c>data-map-engine</c> (<see cref="Engine"/>): the
///     engine that booted, spelt as <c>?mapEngine=</c> spells it; absent
///     until the page has its map (<see cref="Attach"/>).</description></item>
///   <item><description><c>data-map-ready</c> (<see cref="Ready"/>):
///     <c>"0"</c> from the page's first render, <c>"1"</c> once both the
///     engine drew its first frame (<see cref="IMapEngineHealth.FirstFrame"/>)
///     and the page finished its bootstrap (<see cref="MarkPageReady"/>:
///     the state it restores is on the map and its first-run overlays are
///     decided), in either order. The page renders it from its first
///     render on, so a test can tell a page with a map from one
///     without.</description></item>
/// </list>
/// The values are constants, so a page re-render that keeps them costs
/// Blazor's attribute diff and nothing else; the one event subscription is
/// the hook's whole run-time cost.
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

    /// <summary><c>data-map-engine</c>; null (no attribute) until
    /// <see cref="Attach"/>.</summary>
    public string? Engine { get; private set; }

    /// <summary><c>data-map-ready</c>.</summary>
    public string Ready => _pageReady && _health?.HasDrawnFirstFrame == true ? ReadyValue : NotReadyValue;

    /// <summary>Follow the page's map: <paramref name="changed"/> runs now,
    /// for the page to render the engine, and again on the map's first
    /// frame. A map that already drew counts as drawn at once. Attaching
    /// again drops the previous map (the page's bootstrap mark stays).</summary>
    public void Attach(MapEngineKind kind, IMapEngineHealth health, Action changed)
    {
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(changed);
        Detach();
        Engine = MapEngine.ToStored(kind);
        _health = health;
        _changed = changed;
        health.FirstFrame += OnFirstFrame;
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
        if (_health is not null) _health.FirstFrame -= OnFirstFrame;
        _health = null;
        _changed = null;
        Engine = null;
    }

    private void OnFirstFrame() => _changed?.Invoke();
}

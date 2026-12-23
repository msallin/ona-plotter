using Microsoft.Extensions.Logging;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The page's keydown listener (<c>js/gl/glKeyboard.js</c> in the browser,
/// a fake in the tests). While attached it hands over the arrow keys
/// (<see cref="KeyboardLayer.ArrowUp"/> ...; repeats included, Shift
/// reported) and every key in the bound set (lower-cased, no repeats), and
/// only when no modifier but Shift is held and the helm is not typing in a
/// field; it marks the document <c>data-ona-key-shortcuts="on"</c>.
/// </summary>
public interface IKeyboardInput
{
    /// <summary>Listens for <paramref name="keys"/> and the arrows, replacing
    /// any earlier listener.</summary>
    Task AttachAsync(string[] keys, Action<string, bool> onKey);

    /// <summary>Stops listening; a no-op when not attached.</summary>
    Task DetachAsync();
}

/// <summary>
/// The chart's keyboard on Engine A, as on the Leaflet chart: the arrow
/// keys pan a fifth of the viewport (Shift: all of it) in screen directions,
/// also when the chart is turned, animated over <see cref="ArrowPanMs"/>,
/// and the pan breaks follow by the camera's rule; every other bound key
/// goes to the page (<see cref="Services.Js.IMapPageCallbacks.OnKeyShortcut"/>).
/// Without a listener (outside a browser) it does nothing.
/// </summary>
public sealed class KeyboardLayer : IDisposable
{
    public const string ArrowUp = "ArrowUp";
    public const string ArrowDown = "ArrowDown";
    public const string ArrowLeft = "ArrowLeft";
    public const string ArrowRight = "ArrowRight";

    /// <summary>The share of the viewport one arrow press pans.</summary>
    public const double ArrowStepFraction = 1.0 / 5;

    /// <summary>The arrow pan's duration (Leaflet <c>panBy</c>, 0.3 s).</summary>
    public const double ArrowPanMs = 300;

    private readonly IKeyboardInput? _input;
    private readonly MapCamera _camera;
    private readonly CameraAnimator _animator;
    private readonly PageCalls _page;
    private readonly ILogger _logger;
    private readonly Action<string, bool> _onKey;
    private string[] _keys = [];
    private bool _attached;
    // The page's last word: enabled or disabled.
    private bool _wanted;
    private bool _disposed;

    public KeyboardLayer(IKeyboardInput? input, MapCamera camera, CameraAnimator animator, PageCalls page, ILogger logger)
    {
        _input = input;
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _animator = animator ?? throw new ArgumentNullException(nameof(animator));
        _page = page ?? throw new ArgumentNullException(nameof(page));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _onKey = OnKey;
    }

    /// <summary>Listens for the arrows and <paramref name="keys"/>, replacing
    /// the bound set. A listener that fails to attach is logged; the chart
    /// stays without shortcuts.</summary>
    public async Task EnableAsync(string[]? keys)
    {
        if (_disposed) return;
        _keys = keys ?? [];
        if (_input is null) return;
        _wanted = true;
        try
        {
            await _input.AttachAsync(_keys, _onKey);
            // A disable or teardown while the listener loaded wins.
            if (_disposed || !_wanted) await _input.DetachAsync();
            else _attached = true;
        }
        catch (Exception ex) { _logger.LogHandledError("[map] the keyboard shortcuts failed to attach", ex); }
    }

    /// <summary>Stops listening, also when an <see cref="EnableAsync"/> is
    /// still loading the listener.</summary>
    public async Task DisableAsync()
    {
        _keys = [];
        _wanted = false;
        if (_input is null || !_attached) return;
        _attached = false;
        try { await _input.DetachAsync(); }
        catch (Exception ex) { _logger.LogHandledError("[map] the keyboard shortcuts failed to detach", ex); }
    }

    /// <summary>One key from the listener: an arrow pans, a bound key goes to
    /// the page, anything else is ignored.</summary>
    public void OnKey(string key, bool shift)
    {
        if (_disposed || key is null) return;
        double frac = shift ? 1.0 : ArrowStepFraction;
        double w = _camera.ViewportWidth, h = _camera.ViewportHeight;
        switch (key)
        {
            case ArrowUp: _animator.PanBy(new ScreenPoint(0, -h * frac), ArrowPanMs); return;
            case ArrowDown: _animator.PanBy(new ScreenPoint(0, h * frac), ArrowPanMs); return;
            case ArrowLeft: _animator.PanBy(new ScreenPoint(-w * frac, 0), ArrowPanMs); return;
            case ArrowRight: _animator.PanBy(new ScreenPoint(w * frac, 0), ArrowPanMs); return;
        }
        if (Array.IndexOf(_keys, key) < 0) return;
        _page.Post(static (p, k) => p.OnKeyShortcut(k), key, "key shortcut");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_input is null || !_attached) return;
        _attached = false;
        _ = DetachQuietly(_input, _logger);
    }

    private static async Task DetachQuietly(IKeyboardInput input, ILogger logger)
    {
        try { await input.DetachAsync(); }
        catch (Exception ex) { logger.LogHandledError("[map] the keyboard shortcuts failed to detach", ex); }
    }
}

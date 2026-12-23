using OnaPlotter.Models;

namespace OnaPlotter.Services.Js;

/// <summary>
/// The reload into Leaflet after a page's map engine failed
/// (<see cref="MapSurfaces.OnFallback"/>), kept back while the page has
/// something open that it would lose. The helm is told meanwhile, in a toast
/// that stays: the chart has stopped, and what brings it back.
/// </summary>
/// <param name="isHeld">Whether the page would lose something now.</param>
public sealed class EngineFallbackHold(Func<bool> isHeld, IToastService toasts) : IDisposable
{
    public const string HeldMessage =
        "Chart engine failed: the chart has STOPPED. Finish or close what is open, and it reloads with the standard engine";

    private Action? _reload;
    private Guid? _toast;

    /// <summary>The engine failed; <paramref name="reload"/> waits for
    /// <see cref="Release"/>.</summary>
    public void Set(Action reload)
    {
        _reload = reload;
        if (_toast is null && isHeld()) _toast = toasts.Pinned(HeldMessage, ToastLevel.Error);
    }

    /// <summary>The reload to make now, handed out once; null while it is
    /// held, and when there is none.</summary>
    public Action? Release()
    {
        if (_reload is null || isHeld()) return null;
        var reload = _reload;
        Dispose();
        return reload;
    }

    /// <summary>Drops the reload: the page is left.</summary>
    public void Dispose()
    {
        _reload = null;
        if (_toast is { } id) toasts.Dismiss(id);
        _toast = null;
    }
}

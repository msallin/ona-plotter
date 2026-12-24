using OnaPlotter.Models;

namespace OnaPlotter.Services.Js;

/// <summary>
/// The reload into Leaflet after a page's map engine failed
/// (<see cref="MapSurfaces.OnFallback"/>), kept back while the page has
/// something open that it would lose. The helm is told meanwhile, in a toast
/// that stays: the chart has stopped, and what brings it back.
/// </summary>
/// <param name="isHeld">Whether the page would lose something now.</param>
/// <param name="awaitsNews">Whether the helm is about to be told how a command
/// ended. Holds as well, and <see cref="ReadTime"/> longer: the reload takes the
/// toasts away. Null when no news can come: holds nothing.</param>
public sealed class EngineFallbackHold(Func<bool> isHeld, IToastService toasts,
    Func<bool?>? awaitsNews = null, TimeProvider? time = null) : IDisposable
{
    internal static readonly TimeSpan ReadTime = TimeSpan.FromSeconds(5);

    public const string HeldMessage =
        "Chart engine failed: the chart has STOPPED. It reloads with the standard engine once nothing is open or under way";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private Action? _reload;
    private Guid? _toast;
    private bool _hasAwaitedNews;
    private long? _newsSince;

    /// <summary>The engine failed; <paramref name="reload"/> waits for
    /// <see cref="Release"/>.</summary>
    public void Set(Action reload)
    {
        _reload = reload;
        if (_toast is null && IsHeld()) _toast = toasts.Pinned(HeldMessage, ToastLevel.Error);
    }

    /// <summary>The reload to make now, handed out once; null while it is
    /// held, and when there is none.</summary>
    public Action? Release()
    {
        if (_reload is null || IsHeld()) return null;
        var reload = _reload;
        Dispose();
        return reload;
    }

    private bool IsHeld()
    {
        bool? isAwaited = awaitsNews?.Invoke();
        if (_hasAwaitedNews && isAwaited == false) _newsSince = _time.GetTimestamp();
        _hasAwaitedNews = isAwaited == true;
        if (_hasAwaitedNews) return true;
        return isHeld() || (_newsSince is { } since && _time.GetElapsedTime(since) < ReadTime);
    }

    /// <summary>Drops the reload: the page is left.</summary>
    public void Dispose()
    {
        _reload = null;
        if (_toast is { } id) toasts.Dismiss(id);
        _toast = null;
    }
}

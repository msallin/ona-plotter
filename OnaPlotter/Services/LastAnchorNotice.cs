using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// Tells the helm that the anchor watch went with the last server
/// (<see cref="NavigationData.LastAnchorForgotten"/>): nobody raised the
/// anchor, and nothing here watches it until the new server sends one.
/// </summary>
public sealed class LastAnchorNotice : IDisposable
{
    public const string Text = "Anchor watch of the last server cleared. It comes back when this server sends one";

    /// <summary>How long the toast stays (s): long enough to read twice at
    /// the helm.</summary>
    private const int DurationSec = 20;

    private readonly NavigationData _data;
    private readonly IToastService _toasts;
    private readonly ILogger<LastAnchorNotice> _logger;

    public LastAnchorNotice(NavigationData data, IToastService toasts, ILogger<LastAnchorNotice> logger)
    {
        _data = data;
        _toasts = toasts;
        _logger = logger;
        data.LastAnchorForgotten += Tell;
    }

    private void Tell()
    {
        _logger.LogWarning("The anchor watch of the last server or boat is dropped");
        _toasts.Show(Text, ToastLevel.Warning, DurationSec);
    }

    public void Dispose() => _data.LastAnchorForgotten -= Tell;
}

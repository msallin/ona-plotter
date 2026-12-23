using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// One pinned toast whose text follows what is wrong now: a new text takes
/// the place of the old one, an empty one takes it away. When the helm has
/// tapped it away, its owner starts over (<see cref="ForgetTapped"/>), so
/// that only news brings it back.
/// </summary>
internal sealed class StandingNotice(IToastService toasts, ToastLevel level = ToastLevel.Warning)
{
    // A notice with every name could cover the chart.
    public const int MaxNames = 5;

    private Guid? _toast;
    private string _message = "";

    /// <summary>True, once, when the helm has tapped the notice away.</summary>
    public bool ForgetTapped()
    {
        if (_toast is not { } toast || toasts.Active.Any(t => t.Id == toast)) return false;
        _toast = null;
        _message = "";
        return true;
    }

    public void Show(string message)
    {
        if (message == _message) return;
        var old = _toast;
        _message = message;
        _toast = message.Length > 0 ? toasts.Pinned(message, level) : null;
        if (old is { } toast) toasts.Dismiss(toast);
    }

    /// <summary><c>7 names -> "A, B, C, D, E and 2 more"</c></summary>
    public static string List(IReadOnlyCollection<string> names) =>
        string.Join(", ", names.Take(MaxNames))
        + (names.Count > MaxNames ? $" and {names.Count - MaxNames} more" : "");
}

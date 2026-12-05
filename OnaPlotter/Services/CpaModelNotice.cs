using OnaPlotter.Models;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services;

/// <summary>
/// The one-time notice after the CPA settings moved to sailing areas while
/// the helm had limits of their own (<see cref="IAlarmThresholds.CpaModelNoticePending"/>):
/// those limits are kept as Custom, but the alarm now judges crossings
/// differently. Shown once by the main layout after the settings load.
/// </summary>
public static class CpaModelNotice
{
    public const string Text =
        "CPA alarm now judges crossing ahead and uses your custom limits; review Settings > Alarms";

    /// <summary>How long the toast stays (s): long enough to read twice at
    /// the helm.</summary>
    public const int DurationSec = 20;

    /// <summary>Shows the notice with a "Review" action that runs
    /// <paramref name="openSettings"/>, and marks it shown, when pending.
    /// Returns whether it was shown.</summary>
    public static bool ShowIfPending(IAlarmThresholds settings, IToastService toasts, Action openSettings)
    {
        if (!settings.CpaModelNoticePending) return false;
        toasts.ShowAction(Text, "Review", () =>
        {
            openSettings();
            return Task.CompletedTask;
        }, ToastLevel.Warning, DurationSec);
        _ = settings.AcknowledgeCpaModelNoticeAsync();
        return true;
    }
}

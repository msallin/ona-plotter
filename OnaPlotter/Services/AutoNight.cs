using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// Night mode that follows the sun, when the helm has chosen so
/// (<see cref="IThemeSettings.NightModeAuto"/>) and the server publishes
/// <c>environment.sun</c>: on from dusk, off from dawn. The server's
/// plugin knows the twilight limits. A manual toggle
/// (<see cref="NightToggle"/>) holds until the sun changes between day and
/// night; it is kept in the settings, so it outlives the page.
/// </summary>
internal sealed class AutoNight(IThemeSettings settings, TimeProvider time)
{
    /// <summary>The sun changes far slower than the data that brings it.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private DateTimeOffset _lastCheck = DateTimeOffset.MinValue;

    /// <summary>Sets night mode for this state of the sun, at most once per
    /// <see cref="Interval"/>.</summary>
    public async Task FollowAsync(string? sunState)
    {
        if (!settings.NightModeAuto || NightToggle.SunCluster(sunState) is not { } sun) return;

        var now = time.GetUtcNow();
        if (now - _lastCheck < Interval) return;
        _lastCheck = now;

        if (settings.LastManualNightOverrideSunCluster is { } heldFor)
        {
            if (heldFor == sun) return;
            await settings.ClearManualNightOverrideAsync();
        }

        bool night = sun == "night";
        if (settings.NightMode != night) await settings.SetNightModeAsync(night);
    }
}

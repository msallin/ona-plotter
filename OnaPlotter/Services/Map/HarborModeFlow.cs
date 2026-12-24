using Microsoft.Extensions.Logging;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Switches Harbor mode, the helm's "entering or leaving a busy port", in
/// all its places: the setting (mutes the CPA alarm, hides moored vessels),
/// the chart (name labels) and the server's Collision Alerts plugin.
/// <para>Safety: a switch the chart refuses must not leave the alarms muted,
/// whichever way it went. Harbor mode is then off and the helm told. A chart
/// that refuses the setting when its page starts is only logged there;
/// Harbor mode stays on.</para>
/// </summary>
public sealed class HarborModeFlow(IAppSettings settings, CollisionAlertsPauseService pause,
    IToastService toasts, ILogger<HarborModeFlow> logger)
{
    internal const string ChartRefusedMessage =
        "The chart did not follow the Harbor switch. Harbor mode is off.";

    /// <summary>Switches Harbor mode on or off.</summary>
    /// <param name="on">Whether Harbor mode is wanted.</param>
    /// <param name="chart">The chart to switch; null before there is one,
    /// which takes the setting when it starts.</param>
    /// <param name="onApplied">Runs once the chart has the switch, before
    /// the plugin's answer is waited for.</param>
    public async Task SetAsync(bool on, IMapAisJs? chart, Action onApplied)
    {
        await settings.SetHarborModeAsync(on);
        bool taken = await ChartTakesAsync(chart);
        if (taken)
        {
            onApplied();
        }
        else
        {
            await settings.SetHarborModeAsync(false);
            toasts.Error(ChartRefusedMessage);
        }
        // Also after a refusal: the plugin may have been paused meanwhile.
        await pause.HarborModeChangedAsync(settings.HarborMode);
        // A refused switch may still have marked the chart (and the state
        // replayed into a new one). Best effort: a second refusal is only logged.
        if (!taken) await ChartTakesAsync(chart);
    }

    // A chart whose page is closing doesn't refuse; the wrapper absorbs that.
    private async Task<bool> ChartTakesAsync(IMapAisJs? chart)
    {
        if (chart is null) return true;
        try
        {
            await chart.SetHarborModeAsync(settings.HarborMode);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogHandledError("[interop] setHarborMode failed", ex);
            return false;
        }
    }
}

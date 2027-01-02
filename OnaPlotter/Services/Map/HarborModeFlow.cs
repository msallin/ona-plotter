using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Switches Harbour mode, the helm's "entering or leaving a busy port", in
/// all its places: the setting (mutes the CPA alarm, hides moored vessels),
/// the chart (name labels) and the server's Collision Alerts plugin.
/// <para>Safety: a switch the chart refuses must not leave the alarms muted,
/// whichever way it went. Harbour mode is then off and the helm told.</para>
/// </summary>
public sealed class HarborModeFlow(IAppSettings settings, CollisionAlertsPauseService pause,
    IToastService toasts, ILogger<HarborModeFlow> logger)
{
    internal const string ChartRefusedMessage =
        "The chart did not follow the Harbour switch. Harbour mode is off.";

    /// <summary>Switches Harbour mode on or off.</summary>
    /// <param name="on">Whether Harbour mode is wanted.</param>
    /// <param name="chart">The chart to switch; null before there is one,
    /// which takes the setting when it starts.</param>
    /// <param name="onApplied">Runs once the chart has the switch, before
    /// the plugin's answer is waited for.</param>
    public async Task SetAsync(bool on, IMapLayerSource? chart, Action onApplied)
    {
        await settings.SetHarborModeAsync(on);
        bool taken = ChartTakes(chart);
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
        if (!taken) ChartTakes(chart);
    }

    // A chart whose page has closed takes every call.
    private bool ChartTakes(IMapLayerSource? chart)
    {
        if (chart is null) return true;
        try
        {
            chart.Layers.Ais.SetHarborMode(settings.HarborMode);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogHandledError("[map] the Harbour switch failed", ex);
            return false;
        }
    }
}

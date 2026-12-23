using Microsoft.JSInterop;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Pushes the display settings the chart renderer holds as state (COG
/// vector length, radar and distance rings, radar bearing options, AtoN
/// and AIS-label visibility, big type, chart CSS filter) and skips the ones that
/// have not changed since the last push.
///
/// <para><b>Why a single snapshot.</b> <see cref="IAppSettings.OnSettingsChanged"/>
/// fires for every setting, so each push gates on its own inputs. The
/// gate compares against what the renderer was actually sent, never a
/// type default. A null snapshot means the renderer's state is unknown
/// (nothing sent yet, a faulted call), and the next push sends every
/// value.</para>
///
/// <para><b>Lifecycle.</b> Map.razor calls <see cref="PushAllAsync"/>
/// once after <c>initMap</c> and the engine reset once its context is back
/// (<see cref="MapEngineReset"/>).
/// <see cref="PushChangedAsync"/> runs from the settings-changed fan-out,
/// <see cref="PreviewChartFilterAsync"/> from the chart-filter slider
/// drag. A JS failure is logged and forgets the snapshot, never thrown:
/// the callers fire and forget, and a failed visibility push must not
/// stop the page's init.</para>
///
/// <para>When adding a value: add it to <see cref="Pushed"/> and
/// <see cref="Pushed.Of"/>, then push it in <see cref="PushChangedAsync"/>.</para>
/// </summary>
public sealed class MapDisplaySettingsController(
    IMapDisplaySettings settings,
    IMapControlsJs controls,
    IMapAisJs ais,
    IMapOverlaysJs overlays,
    ILogger logger)
{
    /// <summary>The values last sent to the renderer; null when unknown.</summary>
    private Pushed? _pushed;

    /// <summary>The committed chart filter when a slider preview began;
    /// null when no preview is showing. While the committed filter still
    /// equals it, the previewed filter on the chart is the helm's drag
    /// and an unrelated settings change leaves it alone. The commit (or
    /// any other change to the filter settings) ends the preview. A drag
    /// released where it started commits nothing, and leaves the chart
    /// on that same filter.</summary>
    private (int Contrast, int Saturation, int Brightness)? _previewBase;

    /// <summary>Send every value, whatever was sent before. A chart filter
    /// being previewed goes as previewed.</summary>
    public Task PushAllAsync() => PushAsync(everything: true);

    /// <summary>Send the values that differ from the last push. Every
    /// call is issued before the first await, so overlapping calls reach
    /// the renderer in the order the settings changed and the newest
    /// value lands last.</summary>
    public Task PushChangedAsync() => PushAsync(everything: false);

    private Task PushAsync(bool everything)
    {
        var now = Pushed.Of(settings);
        var last = _pushed;
        if (_previewBase is { } previewBase)
        {
            if (last is { } shown && now.ChartFilter == previewBase)
                now = now with { ChartFilter = shown.ChartFilter };
            else
                _previewBase = null;
        }
        if (!everything && last is { } unchanged && unchanged.Equals(now)) return Task.CompletedTask;
        _pushed = now;

        try
        {
            // Doubles compare with Equals, not ==: a NaN would otherwise
            // differ from itself and resend on every settings change.
            bool all = everything || last is null;
            var l = last.GetValueOrDefault();
            var cog = !all && l.CogVector.Equals(now.CogVector) ? Task.CompletedTask
                : controls.SetCogVectorMinutesAsync(now.CogVector.Own, now.CogVector.Ais);
            var radarRings = !all && l.RadarRangeRings.Equals(now.RadarRangeRings) ? Task.CompletedTask
                : controls.SetRadarRangeRingsAsync(now.RadarRangeRings.Enabled, now.RadarRangeRings.Count);
            var distanceRings = !all && l.DistanceRings.Equals(now.DistanceRings) ? Task.CompletedTask
                : controls.SetDistanceRingsAsync(now.DistanceRings.Enabled, now.DistanceRings.BaseNm, now.DistanceRings.Count);
            var wireBearing = !all && l.RadarUseWireBearing == now.RadarUseWireBearing ? Task.CompletedTask
                : controls.SetRadarUseWireBearingAsync(now.RadarUseWireBearing);
            var clutter = !all && l.RadarClutterFilter == now.RadarClutterFilter ? Task.CompletedTask
                : controls.SetRadarClutterFilterAsync(now.RadarClutterFilter);
            var bearingCorrection = !all && l.RadarBearingCorrection.Equals(now.RadarBearingCorrection) ? Task.CompletedTask
                : controls.SetRadarBearingCorrectionAsync(now.RadarBearingCorrection);
            var atons = !all && l.AtonsVisible == now.AtonsVisible ? Task.CompletedTask
                : ais.SetAtonsVisibleAsync(now.AtonsVisible);
            var aisLabels = !all && l.AisLabelsVisible == now.AisLabelsVisible ? Task.CompletedTask
                : ais.SetAisLabelsVisibleAsync(now.AisLabelsVisible);
            // Leaflet's labels follow the page's CSS class; a map that draws
            // its own labels is told.
            var bigType = !all && l.BigType == now.BigType ? Task.CompletedTask
                : controls.SetBigTypeAsync(now.BigType);
            var chartFilter = !all && l.ChartFilter == now.ChartFilter ? Task.CompletedTask
                : SendChartFilterAsync(now.ChartFilter);

            return AwaitAsync(Task.WhenAll(cog, radarRings, distanceRings, wireBearing, clutter,
                bearingCorrection, atons, aisLabels, bigType, chartFilter));
        }
        catch (JSException ex)
        {
            // A wrapper that throws before returning its task leaves the
            // calls after it unsent.
            Forget(ex);
            return Task.CompletedTask;
        }
    }

    /// <summary>Show a candidate chart filter during a slider drag,
    /// without the settings save. Recorded as pushed, so a release that
    /// commits the showing value sends nothing more, and an unrelated
    /// settings change during the drag keeps it on the chart.</summary>
    public Task PreviewChartFilterAsync(int contrastPercent, int saturationPercent, int brightnessPercent)
    {
        var filter = (contrastPercent, saturationPercent, brightnessPercent);
        if (_pushed is { } pushed)
        {
            _previewBase ??= (settings.ChartContrastPercent, settings.ChartSaturationPercent, settings.ChartBrightnessPercent);
            _pushed = pushed with { ChartFilter = filter };
        }
        try
        {
            return AwaitAsync(SendChartFilterAsync(filter));
        }
        catch (JSException ex)
        {
            Forget(ex);
            return Task.CompletedTask;
        }
    }

    private Task SendChartFilterAsync((int Contrast, int Saturation, int Brightness) filter) =>
        overlays.SetChartFilterAsync(ChartFilter.Format(filter.Contrast, filter.Saturation, filter.Brightness));

    private async Task AwaitAsync(Task sends)
    {
        try
        {
            await sends;
        }
        catch (JSException ex)
        {
            Forget(ex);
        }
    }

    /// <summary>A failed call leaves the renderer holding either value,
    /// so the next push sends everything.</summary>
    private void Forget(JSException ex)
    {
        _pushed = null;
        _previewBase = null;
        logger.LogHandledError("[map] display settings push failed", ex);
    }

    /// <summary>One push's worth of display settings, as sent.</summary>
    private readonly record struct Pushed(
        (double Own, double Ais) CogVector,
        (bool Enabled, int Count) RadarRangeRings,
        (bool Enabled, double BaseNm, int Count) DistanceRings,
        bool RadarUseWireBearing,
        bool RadarClutterFilter,
        double RadarBearingCorrection,
        bool AtonsVisible,
        bool AisLabelsVisible,
        bool BigType,
        (int Contrast, int Saturation, int Brightness) ChartFilter)
    {
        public static Pushed Of(IMapDisplaySettings s) => new(
            (s.OwnCogVectorMinutes, s.AisCogVectorMinutes),
            (s.RadarRangeRingsEnabled, s.RadarRangeRingsCount),
            (s.DistanceRingsEnabled, s.DistanceRingsBaseNm, s.DistanceRingsCount),
            s.RadarUseWireBearing,
            s.RadarClutterFilter,
            s.RadarBearingCorrectionDeg,
            s.AtonsVisible,
            s.AisLabelsVisible,
            s.BigType,
            (s.ChartContrastPercent, s.ChartSaturationPercent, s.ChartBrightnessPercent));
    }
}

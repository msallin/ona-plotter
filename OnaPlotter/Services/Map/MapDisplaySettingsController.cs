using OnaPlotter.Engine.Facades;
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
/// type default. A push that fails is logged and forgets the snapshot, so
/// the next change sends every value again; what follows the push in the
/// page's start or in the settings-changed fan-out goes on.</para>
///
/// <para><b>Lifecycle.</b> Map.razor calls <see cref="PushAll"/> once
/// after the chart engine has opened. <see cref="PushChanged"/>
/// runs from the settings-changed fan-out,
/// <see cref="PreviewChartFilter"/> from the chart-filter slider drag.</para>
///
/// <para>When adding a value: add it to <see cref="Pushed"/> and
/// <see cref="Pushed.Of"/>, then push it in <see cref="Push"/>.</para>
/// </summary>
public sealed class MapDisplaySettingsController(
    IMapDisplaySettings settings,
    IMapLayerSource map,
    ILogger<MapDisplaySettingsController> logger)
{
    /// <summary>The values last sent to the renderer; null before the
    /// first push and after a failed one.</summary>
    private Pushed? _pushed;

    /// <summary>The committed chart filter when a slider preview began;
    /// null when no preview is showing. While the committed filter still
    /// equals it, the previewed filter on the chart is the helm's drag
    /// and an unrelated settings change leaves it alone. The commit (or
    /// any other change to the filter settings) ends the preview. A drag
    /// released where it started commits nothing, and leaves the chart
    /// on that same filter.</summary>
    private ChartFilter? _previewBase;

    /// <summary>Send every value, whatever was sent before. A chart filter
    /// being previewed goes as previewed.</summary>
    public void PushAll() => Push(everything: true);

    /// <summary>Send the values that differ from the last push.</summary>
    public void PushChanged() => Push(everything: false);

    private void Push(bool everything)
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
        if (!everything && last is { } unchanged && unchanged.Equals(now)) return;

        // Doubles compare with Equals, not ==: a NaN would otherwise
        // differ from itself and resend on every settings change.
        bool all = everything || last is null;
        try
        {
            Send(now, last.GetValueOrDefault(), all);
            _pushed = now;
        }
        catch (Exception ex) { ForgetPushed(ex); }
    }

    /// <summary>Which values reached the renderer is not known.</summary>
    private void ForgetPushed(Exception ex)
    {
        logger.LogHandledError("[map] display settings push failed", ex);
        _pushed = null;
    }

    /// <summary>Sends the values of <paramref name="now"/> that differ from
    /// those of <paramref name="l"/>, or <paramref name="all"/>.</summary>
    private void Send(Pushed now, Pushed l, bool all)
    {
        var layers = map.Layers;
        if (all || !l.CogVectorMinutes.Equals(now.CogVectorMinutes))
            layers.OwnShip.SetCogVectorMinutes(now.CogVectorMinutes);
        if (all || l.RadarRangeRings != now.RadarRangeRings)
            layers.Radar.SetRadarRangeRings(now.RadarRangeRings.Enabled, now.RadarRangeRings.Count);
        if (all || !l.DistanceRings.Equals(now.DistanceRings))
            layers.OwnShip.SetDistanceRings(now.DistanceRings.Enabled, now.DistanceRings.BaseNm, now.DistanceRings.Count);
        if (all || l.RadarUseWireBearing != now.RadarUseWireBearing)
            layers.Radar.SetRadarUseWireBearing(now.RadarUseWireBearing);
        if (all || l.RadarClutterFilter != now.RadarClutterFilter)
            layers.Radar.SetRadarClutterFilter(now.RadarClutterFilter);
        if (all || !l.RadarBearingCorrection.Equals(now.RadarBearingCorrection))
            layers.Radar.SetRadarBearingCorrection(now.RadarBearingCorrection);
        if (all || l.AtonsVisible != now.AtonsVisible) layers.Aton.SetAtonsVisible(now.AtonsVisible);
        if (all || l.AisLabelsVisible != now.AisLabelsVisible) layers.Ais.SetAisLabelsVisible(now.AisLabelsVisible);
        // The chart draws its own labels, so CSS does not reach them.
        if (all || l.BigType != now.BigType) layers.Style.SetBigType(now.BigType);
        if (all || l.ChartFilter != now.ChartFilter) layers.Charts.SetChartFilter(now.ChartFilter);
    }

    /// <summary>Show a candidate chart filter during a slider drag,
    /// without the settings save. Recorded as pushed, so a release that
    /// commits the showing value sends nothing more, and an unrelated
    /// settings change during the drag keeps it on the chart.</summary>
    public void PreviewChartFilter(int contrastPercent, int saturationPercent, int brightnessPercent)
    {
        var filter = new ChartFilter(contrastPercent, saturationPercent, brightnessPercent);
        try { map.Layers.Charts.SetChartFilter(filter); }
        catch (Exception ex)
        {
            ForgetPushed(ex);
            return;
        }
        if (_pushed is not { } pushed) return;
        _previewBase ??= FilterOf(settings);
        _pushed = pushed with { ChartFilter = filter };
    }

    private static ChartFilter FilterOf(IMapDisplaySettings s) =>
        new(s.ChartContrastPercent, s.ChartSaturationPercent, s.ChartBrightnessPercent);

    /// <summary>One push's worth of display settings, as sent.</summary>
    private readonly record struct Pushed(
        double CogVectorMinutes,
        (bool Enabled, int Count) RadarRangeRings,
        (bool Enabled, double BaseNm, int Count) DistanceRings,
        bool RadarUseWireBearing,
        bool RadarClutterFilter,
        double RadarBearingCorrection,
        bool AtonsVisible,
        bool AisLabelsVisible,
        bool BigType,
        ChartFilter ChartFilter)
    {
        public static Pushed Of(IMapDisplaySettings s) => new(
            s.OwnCogVectorMinutes,
            (s.RadarRangeRingsEnabled, s.RadarRangeRingsCount),
            (s.DistanceRingsEnabled, s.DistanceRingsBaseNm, s.DistanceRingsCount),
            s.RadarUseWireBearing,
            s.RadarClutterFilter,
            s.RadarBearingCorrectionDeg,
            s.AtonsVisible,
            s.AisLabelsVisible,
            s.BigType,
            FilterOf(s));
    }
}

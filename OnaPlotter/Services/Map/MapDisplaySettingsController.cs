using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Pushes the display settings the chart renderer holds as state (COG
/// vector length, follow look-ahead and resume, radar and distance rings,
/// radar bearing options, AtoN and AIS-label visibility, big type, chart
/// theme, position format, units, chart CSS filter) and skips the ones that
/// have not changed since the last push.
///
/// <para><b>Why a single snapshot.</b> <see cref="IAppSettings.OnSettingsChanged"/>
/// fires for every setting, so each push gates on its own inputs. The
/// gate compares against what the renderer was actually sent, never a
/// type default. A value that cannot be sent is reported and keeps none of
/// the others back; it forgets the snapshot, so the next change of any
/// setting sends every value again.</para>
///
/// <para><b>Lifecycle.</b> Map.razor calls <see cref="PushAll"/> once
/// after the chart engine has opened. <see cref="PushChanged"/>
/// runs from the settings-changed fan-out,
/// <see cref="PreviewChartFilter"/> from the chart-filter slider drag.</para>
///
/// <para>When adding a value: add it to <see cref="Pushed"/> and
/// <see cref="Pushed.Of"/>, then send it in <see cref="Send"/>.</para>
/// </summary>
/// <param name="report">Is told of a failure and of what failed.</param>
public sealed class MapDisplaySettingsController(
    IMapDisplaySettings settings,
    IUnitPreferences units,
    IMapLayerSource map,
    Action<Exception, string> report)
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
        var now = Pushed.Of(settings, units.Current);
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
        _pushed = Send(now, last.GetValueOrDefault(), all) ? now : null;
    }

    /// <summary>Sends the values of <paramref name="now"/> that differ from
    /// those of <paramref name="l"/>, or <paramref name="all"/>. False when one
    /// could not be sent.</summary>
    private bool Send(Pushed now, Pushed l, bool all)
    {
        var layers = map.Layers;
        bool sent = true;
        void Set(bool changed, string action, Action send)
        {
            if (all || changed) sent &= Try(action, send);
        }
        Set(!l.CogVectorMinutes.Equals(now.CogVectorMinutes), "Set the COG vector",
            () => layers.OwnShip.SetCogVectorMinutes(now.CogVectorMinutes));
        Set(l.FollowLookAheadPercent != now.FollowLookAheadPercent, "Set how far ahead the chart looks",
            () => layers.View.SetFollowLookAhead(now.FollowLookAheadPercent / 100.0));
        Set(l.FollowResumeSeconds != now.FollowResumeSeconds, "Set when the chart follows the boat again",
            () => layers.View.SetFollowResume(TimeSpan.FromSeconds(now.FollowResumeSeconds)));
        Set(l.RadarRangeRings != now.RadarRangeRings, "Set the radar range rings",
            () => layers.Radar.SetRadarRangeRings(now.RadarRangeRings.Enabled, now.RadarRangeRings.Count));
        Set(!l.DistanceRings.Equals(now.DistanceRings), "Set the distance rings",
            () => layers.OwnShip.SetDistanceRings(now.DistanceRings.Enabled, now.DistanceRings.BaseNm, now.DistanceRings.Count));
        Set(l.RadarUseWireBearing != now.RadarUseWireBearing, "Set the radar's bearing source",
            () => layers.Radar.SetRadarUseWireBearing(now.RadarUseWireBearing));
        Set(l.RadarClutterFilter != now.RadarClutterFilter, "Set the radar clutter filter",
            () => layers.Radar.SetRadarClutterFilter(now.RadarClutterFilter));
        Set(!l.RadarBearingCorrection.Equals(now.RadarBearingCorrection), "Set the radar bearing correction",
            () => layers.Radar.SetRadarBearingCorrection(now.RadarBearingCorrection));
        Set(l.AtonsVisible != now.AtonsVisible, "Show or hide the AtoNs",
            () => layers.Aton.SetAtonsVisible(now.AtonsVisible));
        Set(l.AisLabelsVisible != now.AisLabelsVisible, "Show or hide the AIS labels",
            () => layers.Ais.SetAisLabelsVisible(now.AisLabelsVisible));
        Set(l.ChartTheme != now.ChartTheme, "Set the chart's theme",
            () => layers.Style.SetChartTheme(now.ChartTheme));
        // The chart draws its own labels, so CSS does not reach them.
        Set(l.BigType != now.BigType, "Set the chart's text size",
            () => layers.Style.SetBigType(now.BigType));
        Set(l.PositionFormat != now.PositionFormat, "Set the position format",
            () => layers.Waypoints.SetPositionFormat(now.PositionFormat));
        Set(l.Units != now.Units, "Set the units",
            () => layers.SetUnits(now.Units));
        Set(l.ChartFilter != now.ChartFilter, SetFilter,
            () => layers.Charts.SetChartFilter(now.ChartFilter));
        return sent;
    }

    private const string SetFilter = "Set the chart filter";

    private bool Try(string action, Action send)
    {
        try
        {
            send();
            return true;
        }
        catch (Exception ex)
        {
            report(ex, action);
            return false;
        }
    }

    /// <summary>Show a candidate chart filter during a slider drag,
    /// without the settings save. Recorded as pushed, so a release that
    /// commits the showing value sends nothing more, and an unrelated
    /// settings change during the drag keeps it on the chart.</summary>
    public void PreviewChartFilter(int contrastPercent, int saturationPercent, int brightnessPercent)
    {
        var filter = new ChartFilter(contrastPercent, saturationPercent, brightnessPercent);
        if (!Try(SetFilter, () => map.Layers.Charts.SetChartFilter(filter)))
        {
            _pushed = null;
            return;
        }
        if (_pushed is not { } pushed) return;
        _previewBase ??= FilterOf(settings);
        _pushed = pushed with { ChartFilter = filter };
    }

    /// <summary>The chart filter as saved.</summary>
    internal static ChartFilter FilterOf(IMapDisplaySettings s) =>
        new(s.ChartContrastPercent, s.ChartSaturationPercent, s.ChartBrightnessPercent);

    /// <summary>One push's worth of display settings, as sent.</summary>
    private readonly record struct Pushed(
        double CogVectorMinutes,
        int FollowLookAheadPercent,
        int FollowResumeSeconds,
        (bool Enabled, int Count) RadarRangeRings,
        (bool Enabled, double BaseNm, int Count) DistanceRings,
        bool RadarUseWireBearing,
        bool RadarClutterFilter,
        double RadarBearingCorrection,
        bool AtonsVisible,
        bool AisLabelsVisible,
        bool BigType,
        ChartThemeChoice ChartTheme,
        CoordinateFormat PositionFormat,
        UnitSystem Units,
        ChartFilter ChartFilter)
    {
        public static Pushed Of(IMapDisplaySettings s, UnitSystem units) => new(
            s.OwnCogVectorMinutes,
            s.FollowLookAheadPercent,
            s.FollowResumeSeconds,
            (s.RadarRangeRingsEnabled, s.RadarRangeRingsCount),
            (s.DistanceRingsEnabled, s.DistanceRingsBaseNm, s.DistanceRingsCount),
            s.RadarUseWireBearing,
            s.RadarClutterFilter,
            s.RadarBearingCorrectionDeg,
            s.AtonsVisible,
            s.AisLabelsVisible,
            s.BigType,
            s.ChartTheme,
            s.PositionFormat,
            units,
            FilterOf(s));
    }
}

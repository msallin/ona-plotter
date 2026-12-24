using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The chart filter and night mode of the GL chart as slot colour chains,
/// set where the Leaflet chart sets its CSS filters:
/// <list type="bullet">
/// <item><b>The chart filter</b> (<see cref="ChartFilter"/>'s contrast,
/// saturation and brightness, <c>applyChartFilter</c> on every chart layer's
/// container) is on the chart slots, <see cref="SceneSlot.BaseCharts"/> and
/// <see cref="SceneSlot.ChartOverlays"/>, never on the weather or the radar.</item>
/// <item><b>Night mode</b> (<c>setNightMode</c>'s
/// <see cref="AppendNight"/> chain on the tile, weather, chart-overlay and radar
/// panes) is on <see cref="SceneSlot.BaseCharts"/>,
/// <see cref="SceneSlot.WeatherTiles"/>, <see cref="SceneSlot.ChartOverlays"/>
/// and <see cref="SceneSlot.RadarSweep"/>, after the chart filter as the
/// pane's filter comes after its layers'. Icons, labels and tracks keep
/// their C# night palettes, so no alarm colour is ever filtered.</item>
/// </list>
/// Each chain is composed by <see cref="ColorChain"/> (exact against the
/// CSS chain, clamps included) and sent only when its floats change.
/// Allocates nothing. Not thread safe.
/// </summary>
public sealed class SlotColorFilters
{
    /// <summary>The slots night mode filters, in the order they are set.</summary>
    public static ReadOnlySpan<SceneSlot> NightSlots =>
        [SceneSlot.BaseCharts, SceneSlot.WeatherTiles, SceneSlot.ChartOverlays, SceneSlot.RadarSweep];

    private readonly GlEngineHost _host;
    private readonly ColorChain _chain = new();
    private readonly float[] _scratch = new float[ColorMatrixLayout.MaxLength];
    // What each of the four slots (SceneSlot 0..3, NightSlots) was last
    // sent, and its length.
    private readonly float[][] _sent = new float[4][];
    private readonly int[] _sentLength = new int[4];

    public SlotColorFilters(GlEngineHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        // The renderer starts every slot at the identity.
        for (int i = 0; i < _sent.Length; i++)
        {
            System.Diagnostics.Debug.Assert((int)NightSlots[i] < _sent.Length, "the filtered slots are SceneSlot 0..3");
            _sent[i] = new float[ColorMatrixLayout.MaxLength];
            ColorMatrixLayout.Identity.CopyTo(_sent[i]);
            _sentLength[i] = ColorMatrixLayout.Length;
        }
    }

    public bool Night { get; private set; }

    /// <summary>The chart filter's percentages, clamped.</summary>
    public (int Contrast, int Saturation, int Brightness) Filter { get; private set; } =
        (ChartFilter.DefaultPercent, ChartFilter.DefaultPercent, ChartFilter.DefaultPercent);

    /// <summary>Takes night mode from the engine's
    /// <see cref="ChartTheme"/>.</summary>
    public void FollowTheme()
    {
        if (Night != _host.Theme.IsNight) SetNight(_host.Theme.IsNight);
    }

    /// <summary>Night mode on or off; the slots follow at once.</summary>
    public void SetNight(bool night)
    {
        Night = night;
        Apply();
    }

    /// <summary>The chart filter's percentages (clamped as
    /// <see cref="ChartFilter.Format"/> clamps them); the chart slots follow
    /// at once.</summary>
    public void SetFilter(int contrastPct, int saturationPct, int brightnessPct)
    {
        Filter = (ChartFilter.ClampContrastSaturation(contrastPct), ChartFilter.ClampContrastSaturation(saturationPct),
            ChartFilter.ClampBrightness(brightnessPct));
        Apply();
    }

    /// <summary>Writes the chart slots' chain (filter, then night) into
    /// <paramref name="chain"/>.</summary>
    public void ChartChain(ColorChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        var (c, s, b) = Filter;
        chain.Clear().Contrast(c / 100.0).Saturate(s / 100.0).Brightness(b / 100.0);
        if (Night) AppendNight(chain);
    }

    /// <summary>Writes the weather and radar slots' chain (night only) into
    /// <paramref name="chain"/>.</summary>
    public void NightOnlyChain(ColorChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        chain.Clear();
        if (Night) AppendNight(chain);
    }

    /// <summary>Appends the Leaflet chart's night filter: <c>brightness(0.35)
    /// sepia(1) hue-rotate(-30deg) saturate(3)</c>.</summary>
    public static ColorChain AppendNight(ColorChain chain) =>
        chain.Brightness(0.35).Sepia(1).HueRotate(-30).Saturate(3);

    private void Apply()
    {
        ChartChain(_chain);
        int length = _chain.CopyTo(_scratch);
        Send(SceneSlot.BaseCharts, length);
        Send(SceneSlot.ChartOverlays, length);
        NightOnlyChain(_chain);
        length = _chain.CopyTo(_scratch);
        Send(SceneSlot.WeatherTiles, length);
        Send(SceneSlot.RadarSweep, length);
    }

    private void Send(SceneSlot slot, int length)
    {
        var chain = _scratch.AsSpan(0, length);
        var sent = _sent[(int)slot];
        if (_sentLength[(int)slot] == length && chain.SequenceEqual(sent.AsSpan(0, length))) return;
        _host.SetSlotColorMatrix(slot, chain);
        chain.CopyTo(sent);
        _sentLength[(int)slot] = length;
    }
}

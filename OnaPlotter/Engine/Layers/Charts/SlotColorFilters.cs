using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The chart filter and night mode of the chart as slot colour chains:
/// <list type="bullet">
/// <item><b>The chart filter</b> (<see cref="ChartFilter"/>'s contrast,
/// saturation and brightness) is on the chart slots,
/// <see cref="SceneSlot.BaseCharts"/> and
/// <see cref="SceneSlot.ChartOverlays"/>, never on the weather or the
/// radar. The base charts take it within the
/// <see cref="ChartFilterLimits"/> of the look and of what is among them
/// (<see cref="SetContent"/>).</item>
/// <item><b>Night mode</b> (the <see cref="AppendNight"/> chain) is on
/// <see cref="SceneSlot.BaseCharts"/>, <see cref="SceneSlot.WeatherTiles"/>,
/// <see cref="SceneSlot.ChartOverlays"/> and
/// <see cref="SceneSlot.RadarSweep"/>, after the chart filter, so it
/// red-shifts the picture the helm has set. Icons, labels and tracks keep
/// their C# night palettes, so no alarm colour is ever filtered.</item>
/// <item><b>The night wash</b> (<see cref="AppendNightWash"/>, a colour
/// multiplied into the base charts at night) is on
/// <see cref="SceneSlot.BaseCharts"/> alone, between the two. Only a chart
/// built with it has it.</item>
/// </list>
/// Each chain is composed by <see cref="ColorChain"/> (exact against the
/// same chain of CSS filters, clamps included) and sent only when its floats change.
/// Allocates nothing. Not thread safe.
/// </summary>
public sealed class SlotColorFilters
{
    /// <summary>The slots night mode filters, in the order they are set.</summary>
    public static ReadOnlySpan<SceneSlot> NightSlots =>
        [SceneSlot.BaseCharts, SceneSlot.WeatherTiles, SceneSlot.ChartOverlays, SceneSlot.RadarSweep];

    private readonly GlEngineHost _host;
    private readonly bool _nightWash;
    private readonly ColorChain _chain = new();
    private readonly float[] _scratch = new float[ColorMatrixLayout.MaxLength];
    // What each slot was last sent, and its length; of the slots up to the
    // last of NightSlots, the others included.
    private readonly float[][] _sent = new float[(int)SceneSlot.RadarSweep + 1][];
    private readonly int[] _sentLength = new int[(int)SceneSlot.RadarSweep + 1];

    /// <param name="host">The chart's engine.</param>
    /// <param name="nightWash">Whether night mode also washes the base
    /// charts, as on the chart page. The History page takes the night filter
    /// alone.</param>
    public SlotColorFilters(GlEngineHost host, bool nightWash)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _nightWash = nightWash;
        // The renderer starts every slot at the identity.
        for (int i = 0; i < _sent.Length; i++)
        {
            _sent[i] = new float[ColorMatrixLayout.MaxLength];
            ColorMatrixLayout.Identity.CopyTo(_sent[i]);
            _sentLength[i] = ColorMatrixLayout.Length;
        }
    }

    public bool Night { get; private set; }

    /// <summary>The chart filter's percentages, clamped.</summary>
    public ChartFilter Filter { get; private set; } = ChartFilter.None;

    // What is among the base charts (SetContent).
    private bool _depths, _palettes;
    // The theme's version the slots were last set in, and its look.
    private long _themeVersion;
    private ChartThemeKind _look;

    /// <summary>The limits of the chart filter on the base charts in the
    /// chart's theme.</summary>
    public ChartFilterLimits Limits => ChartFilterLimits.For(_host.Theme.Kind, _depths, _palettes);

    /// <summary>Takes night mode and the look from the engine's
    /// <see cref="ChartTheme"/>.</summary>
    public void FollowTheme()
    {
        var theme = _host.Theme;
        if (Night != theme.IsNight || _themeVersion != theme.Version) SetNight(theme.IsNight);
    }

    /// <summary>Night mode on or off; the slots follow at once.</summary>
    public void SetNight(bool night)
    {
        Night = night;
        Apply();
    }

    /// <summary>Takes the chart filter, clamped; the chart slots follow at
    /// once.</summary>
    public void SetFilter(ChartFilter filter)
    {
        Filter = filter.Clamped();
        Apply();
    }

    /// <summary>A chart came or went: whether an electronic chart and whether
    /// a vector chart is among the base charts, which follow at once.</summary>
    public void SetContent(bool depths, bool palettes)
    {
        if (depths == _depths && palettes == _palettes) return;
        (_depths, _palettes) = (depths, palettes);
        Apply();
    }

    /// <summary>Appends the night wash: <c>#b05a40</c> multiplied in.</summary>
    public static ColorChain AppendNightWash(ColorChain chain) =>
        chain.Multiply(0xb0 / 255.0, 0x5a / 255.0, 0x40 / 255.0);

    /// <summary>Appends the night filter: <c>brightness(0.35)
    /// sepia(1) hue-rotate(-30deg) saturate(3)</c>.</summary>
    public static ColorChain AppendNight(ColorChain chain) =>
        chain.Brightness(0.35).Sepia(1).HueRotate(-30).Saturate(3);

    /// <summary>How a colour of a base chart looks on the screen with the chart
    /// filter, and at <paramref name="night"/> the wash and the night filter. The
    /// night is the caller's, as the slots follow it only at the next frame.</summary>
    public Rgba OnBaseChart(Rgba color, bool night)
    {
        ComposeChain(BaseFilter(night ? ChartThemeKind.Night : _host.Theme.Kind), wash: _nightWash, night);
        return _chain.Apply(color);
    }

    private void Apply()
    {
        _themeVersion = _host.Theme.Version;
        _look = _host.Theme.Kind;
        Send(SceneSlot.BaseCharts, Compose(BaseFilter(Night ? ChartThemeKind.Night : _look), _nightWash));
        Send(SceneSlot.ChartOverlays, Compose(Filter, wash: false));
        int length = Compose(ChartFilter.None, wash: false);
        Send(SceneSlot.WeatherTiles, length);
        Send(SceneSlot.RadarSweep, length);
    }

    private ChartFilter BaseFilter(ChartThemeKind look) => ChartFilterLimits.For(look, _depths, _palettes).Apply(Filter);

    // The chain of a slot into _scratch. Returns its length.
    private int Compose(ChartFilter filter, bool wash)
    {
        ComposeChain(filter, wash, Night);
        return _chain.CopyTo(_scratch);
    }

    // The chart filter, then at night the wash and the night filter.
    private void ComposeChain(ChartFilter filter, bool wash, bool night)
    {
        _chain.Clear();
        var (c, s, b) = filter;
        _chain.Contrast(c / 100.0).Saturate(s / 100.0).Brightness(b / 100.0);
        if (night)
        {
            if (wash) AppendNightWash(_chain);
            AppendNight(_chain);
        }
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

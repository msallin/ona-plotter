using OnaPlotter.Engine.Interop;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// The theme one chart is drawn in: the colours of its CSS tokens and the
/// <see cref="Kind"/> of look. One per engine
/// (<see cref="GlEngineHost.Theme"/>). The page says when its own theme, night
/// mode or the helm's choice for the chart changed (<see cref="Refresh"/>,
/// <see cref="SetNight"/>, <see cref="SetChoice"/>); everything drawn in its
/// colours follows <see cref="Version"/>, a layer through
/// <see cref="Layers.ThemeColors"/>. A colour costs the page a computed
/// style, so each is read once per version, whoever asks.
/// </summary>
public sealed class ChartTheme
{
    private readonly IGlBridge _bridge;
    private readonly Dictionary<string, Rgba> _colors = new(StringComparer.Ordinal);
    // The page's own look, night mode aside; null until asked.
    private ChartThemeKind? _page;
    // What the canvas was last told to take its colours as.
    private ChartThemeKind? _sent;

    public ChartTheme(IGlBridge bridge) => _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));

    /// <summary>Counts the changes.</summary>
    public long Version { get; private set; }

    /// <summary>The look the chart is drawn in: the night one in night mode,
    /// else the helm's <see cref="Choice"/>, which may be the page's
    /// (<see cref="IGlBridge.PageTheme"/>). The one place
    /// that decides it; the canvas is told before the answer is given, so a
    /// colour read after it is the look's.</summary>
    public ChartThemeKind Kind
    {
        get
        {
            var kind = Resolve();
            if (_sent != kind)
            {
                _bridge.SetChartTheme(kind);
                _sent = kind;
            }
            return kind;
        }
    }

    /// <summary>The helm's theme for the chart, as last
    /// <see cref="SetChoice">set</see>.</summary>
    public ChartThemeChoice Choice { get; private set; } = ChartThemeChoices.Default;

    /// <summary>Night mode, as last <see cref="SetNight">set</see>.</summary>
    public bool IsNight { get; private set; }

    /// <summary>Whether a chart of images lies under what is drawn, as last
    /// <see cref="SetRaster">set</see>.</summary>
    public bool IsOnRaster { get; private set; }

    /// <summary>The theme changed, directly after <see cref="Version"/>.</summary>
    public event Action? Changed;

    /// <summary>The colour <paramref name="css"/> has in the theme, e.g. of
    /// <c>var(--map-accent, #38bdf8)</c>.</summary>
    public Rgba Color(string css)
    {
        if (_colors.TryGetValue(css, out var color)) return color;
        // The canvas takes the look before its first colour is read.
        _ = Kind;
        color = Rgba.FromPacked(_bridge.ResolveColor(css));
        _colors.Add(css, color);
        return color;
    }

    /// <summary>The page's theme changed: its colours are read again.</summary>
    public void Refresh()
    {
        _page = null;
        Recolor();
    }

    /// <summary>The helm's theme for the chart. Night mode, and a choice that
    /// looks as the chart does now, change nothing on it.</summary>
    public void SetChoice(ChartThemeChoice choice)
    {
        if (choice == Choice) return;
        var previous = Choice;
        Choice = choice;
        ChartThemeKind kind;
        try
        {
            kind = Resolve();
        }
        catch
        {
            // Unchanged, so that the same choice asked again is taken.
            Choice = previous;
            throw;
        }
        // Against what the canvas carries: what is drawn was drawn in that.
        if (kind != _sent) Recolor();
    }

    /// <summary>A chart of images came to lie under what is drawn, or the
    /// last one went, which changes what a theme needs to be read on it (the
    /// lines' casing). No change is no refresh.</summary>
    public void SetRaster(bool raster)
    {
        if (raster == IsOnRaster) return;
        _bridge.SetChartRaster(raster);
        IsOnRaster = raster;
        Refresh();
    }

    /// <summary>Night mode on or off, which redefines colours too.</summary>
    public void SetNight(bool night)
    {
        IsNight = night;
        Refresh();
    }

    // The page is asked for its theme only where the look is the page's.
    private ChartThemeKind Resolve() => IsNight ? ChartThemeKind.Night : Choice switch
    {
        ChartThemeChoice.SameAsApp => _page ??= _bridge.PageTheme(),
        ChartThemeChoice.Dark => ChartThemeKind.Dark,
        ChartThemeChoice.Light => ChartThemeKind.Light,
        ChartThemeChoice.HighContrast => ChartThemeKind.HighContrast,
        _ => throw new ArgumentOutOfRangeException(nameof(Choice), Choice, "unknown chart theme"),
    };

    private void Recolor()
    {
        _colors.Clear();
        // Counted first: should the look not be readable now, whoever compares
        // Version still reads the colours again.
        Version++;
        // At once: the background follows the canvas, colour read or not.
        try
        {
            _ = Kind;
        }
        finally
        {
            // Whoever listens hears of every Version.
            Changed?.Invoke();
        }
    }
}

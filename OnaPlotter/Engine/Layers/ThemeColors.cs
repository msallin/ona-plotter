using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The theme colours a layer draws in, kept in step with the chart's theme
/// (<see cref="ChartTheme"/>): read when made and in the first frame after
/// each change, before the sprites are built and the layers drawn. The
/// layer is told only when one of them changed. The colours change together
/// or, when one cannot be resolved, not at all.
/// </summary>
internal sealed class ThemeColors : IFrameStage, IDisposable
{
    private readonly GlEngineHost _host;
    private readonly Action _changed;
    private readonly string[] _tokens;
    private Rgba[] _colors;
    // Where they are resolved to, before they take the place of the others.
    private Rgba[] _next;
    private long _version;
    // A colour changed and the layer was not told yet.
    private bool _untold;

    /// <param name="host">The chart's engine.</param>
    /// <param name="changed">Called when a colour changed, in the
    /// <see cref="FramePhase.Input"/> phase of the frame that draws it.</param>
    /// <param name="tokens">CSS colours, e.g. <c>var(--map-accent, #38bdf8)</c>.</param>
    public ThemeColors(GlEngineHost host, Action changed, params string[] tokens)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        _tokens = tokens;
        _colors = new Rgba[tokens.Length];
        _next = new Rgba[tokens.Length];
        Resolve();
        _untold = false;
        host.AddStage(FramePhase.Input, this);
    }

    /// <summary>The colour of the token given at <paramref name="index"/>.</summary>
    public Rgba this[int index] => _colors[index];

    void IFrameStage.Run(double t)
    {
        if (_host.Theme.Version != _version) Resolve();
        if (!_untold) return;
        // Told once it was: a layer that fails on it is told in the next frame.
        _changed();
        _untold = false;
    }

    private void Resolve()
    {
        var theme = _host.Theme;
        for (int i = 0; i < _tokens.Length; i++) _next[i] = theme.Color(_tokens[i]);
        _version = theme.Version;
        if (_next.AsSpan().SequenceEqual(_colors)) return;
        (_colors, _next) = (_next, _colors);
        _untold = true;
    }

    public void Dispose() => _host.RemoveStage(FramePhase.Input, this);
}

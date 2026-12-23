using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The theme colours a layer draws in, kept in step with the page's theme:
/// resolved when made, whenever the label atlas was rebuilt
/// (<see cref="GlyphAtlas.Version"/>) and on <see cref="Refresh"/>. A theme
/// change rebuilds the atlas (<see cref="Facades.GlLabelStyle"/>), and so
/// does a new label now and then: resolving again tells the layer nothing
/// unless a colour changed. A token crosses to the page, so no other frame
/// resolves any. The colours change together or, when one cannot be
/// resolved, not at all.
/// </summary>
internal sealed class ThemeColors : IFrameStage, IDisposable
{
    private readonly GlEngineHost _host;
    private readonly GlyphAtlas _glyphs;
    private readonly Action _changed;
    private readonly string[] _tokens;
    private Rgba[] _colors;
    // Where they are resolved to, before they take the place of the others.
    private Rgba[] _next;
    private long _version;
    // A colour changed and the layer was not told yet.
    private bool _untold;

    /// <param name="host">The chart's engine.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="changed">Called when a colour changed; the next frame is
    /// asked for.</param>
    /// <param name="tokens">CSS colours, e.g. <c>var(--sk-accent, #38bdf8)</c>.</param>
    public ThemeColors(GlEngineHost host, GlyphAtlas glyphs, Action changed, params string[] tokens)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _glyphs = glyphs ?? throw new ArgumentNullException(nameof(glyphs));
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        _tokens = tokens;
        _colors = new Rgba[tokens.Length];
        _next = new Rgba[tokens.Length];
        _version = glyphs.Version;
        Resolve();
        _untold = false;
        // The Labels phase, after the atlas took the frame's rebuild.
        host.AddStage(FramePhase.Labels, this);
    }

    /// <summary>The colour of the token given at <paramref name="index"/>.</summary>
    public Rgba this[int index] => _colors[index];

    void IFrameStage.Run(double t)
    {
        if (_glyphs.Version != _version)
        {
            Resolve();
            _version = _glyphs.Version;
        }
        if (!_untold) return;
        Tell();
        // The layer has drawn this frame already.
        _host.RequestFrame();
    }

    /// <summary>Resolves the colours now, and tells the layer when one
    /// changed.</summary>
    public void Refresh()
    {
        Resolve();
        if (!_untold) return;
        _host.RequestFrame();
        Tell();
    }

    // Told once it was: a layer that fails on it is told in the next frame.
    private void Tell()
    {
        _changed();
        _untold = false;
    }

    private void Resolve()
    {
        for (int i = 0; i < _tokens.Length; i++) _next[i] = Rgba.FromPacked(_host.Bridge.ResolveColor(_tokens[i]));
        if (_next.AsSpan().SequenceEqual(_colors)) return;
        (_colors, _next) = (_next, _colors);
        _untold = true;
    }

    public void Dispose() => _host.RemoveStage(FramePhase.Labels, this);
}

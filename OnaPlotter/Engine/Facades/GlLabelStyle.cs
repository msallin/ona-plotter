using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The GL chart's label looks, kept in step with the page as the Leaflet
/// chart's CSS is: the light or dark theme (<c>theme-effective-light</c>,
/// read through <see cref="IGlBridge.IsLightTheme"/>) and big type
/// (<c>.map-container.big-type</c>) pick the
/// <see cref="LabelLooks.For">looks</see>, and a theme or night-mode change
/// also re-resolves their colour tokens (<c>--sev-danger</c>,
/// <c>--sev-warn</c>), which the night palette redefines. Every label of
/// the chart follows, whichever layer offers it. A change is a rebuild of the
/// <see cref="GlyphAtlas"/> in the next frame (with no label offered, a
/// rebuild sends nothing); big type set to the size it has is none.
/// </summary>
public sealed class GlLabelStyle : ILabelStyleLayer
{
    private readonly GlyphAtlas _glyphs;
    private readonly IGlBridge _bridge;
    private bool _light;
    private bool _bigType;

    /// <summary>Reads the theme now, so the first labels draw in it.</summary>
    public GlLabelStyle(GlyphAtlas glyphs, IGlBridge bridge)
    {
        _glyphs = glyphs ?? throw new ArgumentNullException(nameof(glyphs));
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _light = bridge.IsLightTheme();
        Apply();
    }

    public Task SetBigTypeAsync(bool enabled)
    {
        _bigType = enabled;
        Apply();
        return Task.CompletedTask;
    }

    public Task RefreshPaletteAsync()
    {
        _light = _bridge.IsLightTheme();
        Apply();
        // The same looks may stand over new token values (night mode).
        _glyphs.ThemeChanged();
        return Task.CompletedTask;
    }

    private void Apply() => _glyphs.SetLooks(LabelLooks.For(_light, _bigType));
}

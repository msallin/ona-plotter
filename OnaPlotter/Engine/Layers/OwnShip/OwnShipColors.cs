using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.OwnShip;

/// <summary>
/// The own ship's colours, resolved against the live theme from the same
/// <c>--map-*</c> tokens the Leaflet chart reads (<c>readMapColors</c> in
/// <c>leafletInterop.js</c>), so a theme or night-mode change recolours both
/// engines alike (<see cref="ThemeColors"/>).
/// </summary>
internal sealed class OwnShipColors(GlEngineHost host, GlyphAtlas glyphs, Action changed) : IDisposable
{
    /// <summary>The own boat, its COG vector and the vector's tip
    /// (<c>MapColors.own</c>).</summary>
    public const string OwnToken = "var(--map-own, #ec4899)";

    /// <summary>The current arrow (<c>MapColors.current</c>).</summary>
    public const string CurrentToken = "var(--map-current, #a78bfa)";

    /// <summary>The course line, its arrival ring and the destination pulse
    /// (<c>MapColors.bearing</c>).</summary>
    public const string BearingToken = "var(--map-bearing, #06b6d4)";

    /// <summary>The starboard-tack laylines (<c>MapColors.anchorOk</c>).</summary>
    public const string StarboardToken = "var(--map-anchor-ok, #22c55e)";

    /// <summary>The port-tack laylines (<c>MapColors.mob</c>).</summary>
    public const string PortToken = "var(--map-mob, #ef4444)";

    /// <summary>The distance rings, a fixed grey (<c>aisLayer.js</c>).</summary>
    public const string RingToken = "#888";

    private readonly ThemeColors _theme = new(host, glyphs, changed, OwnToken, CurrentToken, BearingToken, StarboardToken,
        PortToken, RingToken);

    public Rgba Own => _theme[0];
    public Rgba Current => _theme[1];
    public Rgba Bearing => _theme[2];
    public Rgba Starboard => _theme[3];
    public Rgba Port => _theme[4];
    public Rgba Ring => _theme[5];

    /// <inheritdoc cref="ThemeColors.Refresh"/>
    public void Refresh() => _theme.Refresh();

    public void Dispose() => _theme.Dispose();
}

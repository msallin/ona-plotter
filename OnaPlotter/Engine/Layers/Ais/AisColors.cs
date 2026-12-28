using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>
/// The AIS layer's colours, resolved against the live theme: the colour roles of <see cref="AisTone"/>
/// and the CPA overlay's lines and crosses.
/// The light theme's darker crosses (<c>#b91c1c</c>, <c>#b45309</c>) are
/// what <c>--sev-danger</c> and <c>--sev-warn</c> hold under
/// <c>.theme-effective-light</c>, so the tokens give them.
/// They follow the theme (<see cref="ThemeColors"/>). The ship-type colours
/// (<see cref="AisPalette"/>) keep their hue in every theme; a light chart
/// darkens them on the COG vectors, which have no edge of their own
/// (<see cref="VectorScale"/>).
/// </summary>
internal sealed class AisColors(GlEngineHost host, Action changed) : IDisposable
{
    // The tokens with app.css :root's values as the fallback.
    internal const string BuddyToken = "var(--map-buddy, #e9c46a)";
    internal const string DangerToken = "var(--map-danger, #c4453e)";
    internal const string RadarToken = "var(--map-radar, #b08d5a)";
    internal const string AlarmLineToken = "var(--map-mob, #ef4444)";
    internal const string WarnLineToken = "var(--sev-warn, #f59e0b)";
    internal const string AlarmCrossToken = "var(--sev-danger, #ef4444)";

    internal const string TrailToken = "var(--map-ais-trail, #94a3b8)";
    internal const double TrailOpacity = 0.5;

    internal const double PulseRingOpacity = 0.9;

    private readonly ThemeColors _theme = new(host, changed, BuddyToken, DangerToken, RadarToken, AlarmLineToken,
        WarnLineToken, AlarmCrossToken, TrailToken);

    private readonly GlEngineHost _host = host;

    public Rgba Buddy => _theme[0];
    public Rgba Danger => _theme[1];
    public Rgba Radar => _theme[2];

    /// <summary>The CPA alarm overlay's lines (<c>--map-mob</c>), also the
    /// leader of a moved Danger label.</summary>
    public Rgba AlarmLine => _theme[3];

    /// <summary>The CPA warning overlay's lines and cross
    /// (<c>--sev-warn</c>).</summary>
    public Rgba WarnLine => _theme[4];

    /// <summary>The CPA alarm cross (<c>--sev-danger</c>).</summary>
    public Rgba AlarmCross => _theme[5];

    /// <summary>The trail, see-through.</summary>
    public Rgba Trail => _theme[6].WithOpacity(TrailOpacity);

    /// <summary>The pulse ring's border.</summary>
    public Rgba PulseRing => AlarmLine.WithOpacity(PulseRingOpacity);

    /// <summary>What a ship-type colour's red, green and blue are multiplied
    /// by on a COG vector: 1 on a dark chart and at night, less the lighter
    /// the chart.</summary>
    public double VectorScale => _host.Theme.Kind switch
    {
        ChartThemeKind.Light => 0.45,
        ChartThemeKind.HighContrast => 0.3,
        _ => 1,
    };

    /// <summary>A vector's colour: the role's, a ship-type colour scaled by
    /// <paramref name="scale"/> (<see cref="VectorScale"/>).</summary>
    public Rgba Vector(AisTone tone, Rgba shipColor, double scale) =>
        tone != AisTone.Ship || scale == 1 ? Tone(tone, shipColor) : Scaled(shipColor, scale);

    /// <summary>A colour with its red, green and blue multiplied by
    /// <paramref name="scale"/>.</summary>
    internal static Rgba Scaled(Rgba color, double scale) => new((byte)Math.Round(color.R * scale),
        (byte)Math.Round(color.G * scale), (byte)Math.Round(color.B * scale), color.A);

    /// <summary>The colour of a role:
    /// <see cref="AisTone.Ship"/> is the vessel's ship-type colour.</summary>
    public Rgba Tone(AisTone tone, Rgba shipColor) => tone switch
    {
        AisTone.Buddy => Buddy,
        AisTone.Danger => Danger,
        AisTone.Radar => Radar,
        _ => shipColor,
    };

    public void Dispose() => _theme.Dispose();
}

using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>
/// The AIS layer's colours, resolved against the live theme: the colour roles of <see cref="AisTone"/>
/// and the CPA overlay's lines and crosses.
/// The light theme's darker crosses (<c>#b91c1c</c>, <c>#b45309</c>) are
/// what <c>--sev-danger</c> and <c>--sev-warn</c> hold under
/// <c>.theme-effective-light</c>, so the tokens give them.
/// They follow the theme (<see cref="ThemeColors"/>). The pulse red and the
/// ship-type colours (<see cref="AisPalette"/>) are fixed.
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

    /// <summary>The pulse ring's border, <c>rgba(239, 68, 68, 0.9)</c>.</summary>
    public static readonly Rgba PulseRing = new(239, 68, 68, 230);

    private readonly ThemeColors _theme = new(host, changed, BuddyToken, DangerToken, RadarToken, AlarmLineToken,
        WarnLineToken, AlarmCrossToken, TrailToken);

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

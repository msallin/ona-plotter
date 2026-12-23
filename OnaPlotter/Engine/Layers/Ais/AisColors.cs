using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>
/// The AIS layer's colours, resolved against the live theme the way
/// <c>aisLayer.js</c> reads them (<c>leafletInterop.js</c> <c>MapColors</c>
/// and the <c>.cpa-x</c> rules): the colour roles of <see cref="AisTone"/>,
/// the CPA overlay's lines and crosses, and each vessel's ship-type colour.
/// The light theme's darker crosses (<c>#b91c1c</c>, <c>#b45309</c>) are
/// what <c>--sev-danger</c> and <c>--sev-warn</c> hold under
/// <c>.theme-effective-light</c>, so the tokens give them.
/// They follow the theme (<see cref="ThemeColors"/>). The trail grey and the
/// pulse red are fixed in the Leaflet layer too.
/// </summary>
internal sealed class AisColors(GlEngineHost host, Action changed) : IDisposable
{
    // The tokens with app.css :root's values as the fallback, as
    // readMapColors keeps them.
    internal const string BuddyToken = "var(--map-buddy, #e9c46a)";
    internal const string DangerToken = "var(--map-danger, #c4453e)";
    internal const string RadarToken = "var(--map-radar, #b08d5a)";
    internal const string AlarmLineToken = "var(--map-mob, #ef4444)";
    internal const string WarnLineToken = "var(--sev-warn, #f59e0b)";
    internal const string AlarmCrossToken = "var(--sev-danger, #ef4444)";

    /// <summary>The trail: <c>#94a3b8</c> at 0.5 (<c>renderTrail</c>).</summary>
    public static readonly Rgba Trail = new Rgba(0x94, 0xa3, 0xb8, 255).WithOpacity(0.5);

    /// <summary>The pulse ring's border, <c>rgba(239, 68, 68, 0.9)</c>
    /// (<c>.boat-icon.cpa-pulse::after</c>).</summary>
    public static readonly Rgba PulseRing = new(239, 68, 68, 230);

    private readonly ThemeColors _theme = new(host, changed, BuddyToken, DangerToken, RadarToken, AlarmLineToken,
        WarnLineToken, AlarmCrossToken);

    public Rgba Buddy => _theme[0];
    public Rgba Danger => _theme[1];
    public Rgba Radar => _theme[2];

    /// <summary>The CPA alarm overlay's lines (<c>colors.mob</c>), also the
    /// leader of a moved Danger label.</summary>
    public Rgba AlarmLine => _theme[3];

    /// <summary>The CPA warning overlay's lines and cross
    /// (<c>colors.guardWarn</c>, <c>--sev-warn</c>).</summary>
    public Rgba WarnLine => _theme[4];

    /// <summary>The CPA alarm cross (<c>--sev-danger</c>).</summary>
    public Rgba AlarmCross => _theme[5];

    /// <summary>The colour of a role (<c>aisLayer.js</c> <c>toneColor</c>):
    /// <see cref="AisTone.Ship"/> is the vessel's ship-type colour.</summary>
    public Rgba Tone(AisTone tone, string shipColor) => tone switch
    {
        AisTone.Buddy => Buddy,
        AisTone.Danger => Danger,
        AisTone.Radar => Radar,
        _ => host.Theme.Color(shipColor),
    };

    public void Dispose() => _theme.Dispose();
}

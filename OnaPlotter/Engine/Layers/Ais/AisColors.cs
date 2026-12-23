using OnaPlotter.Engine.Interop;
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
/// <see cref="Refresh"/> reads the tokens again (a theme or night-mode flip);
/// a ship colour is resolved once per distinct string and theme. The trail
/// grey and the pulse red are fixed in the Leaflet layer too.
/// </summary>
internal sealed class AisColors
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

    private readonly IGlBridge _bridge;
    private readonly Dictionary<string, Rgba> _ship = new(StringComparer.Ordinal);

    public AisColors(IGlBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        Refresh();
    }

    public Rgba Buddy { get; private set; }
    public Rgba Danger { get; private set; }
    public Rgba Radar { get; private set; }

    /// <summary>The CPA alarm overlay's lines (<c>colors.mob</c>), also the
    /// leader of a moved Danger label.</summary>
    public Rgba AlarmLine { get; private set; }

    /// <summary>The CPA warning overlay's lines and cross
    /// (<c>colors.guardWarn</c>, <c>--sev-warn</c>).</summary>
    public Rgba WarnLine { get; private set; }

    /// <summary>The CPA alarm cross (<c>--sev-danger</c>).</summary>
    public Rgba AlarmCross { get; private set; }

    /// <summary>Reads every token against the theme as it is now.</summary>
    public void Refresh()
    {
        Buddy = Resolve(BuddyToken);
        Danger = Resolve(DangerToken);
        Radar = Resolve(RadarToken);
        AlarmLine = Resolve(AlarmLineToken);
        WarnLine = Resolve(WarnLineToken);
        AlarmCross = Resolve(AlarmCrossToken);
        _ship.Clear();
    }

    /// <summary>The colour of a role (<c>aisLayer.js</c> <c>toneColor</c>):
    /// <see cref="AisTone.Ship"/> is the vessel's ship-type colour.</summary>
    public Rgba Tone(AisTone tone, string shipColor) => tone switch
    {
        AisTone.Buddy => Buddy,
        AisTone.Danger => Danger,
        AisTone.Radar => Radar,
        _ => Ship(shipColor),
    };

    /// <summary>A ship-type colour (an <see cref="Utilities.AisPalette"/>
    /// string), resolved once per string and theme.</summary>
    public Rgba Ship(string css)
    {
        if (_ship.TryGetValue(css, out var color)) return color;
        color = Resolve(css);
        _ship.Add(css, color);
        return color;
    }

    private Rgba Resolve(string css) => Rgba.FromPacked(_bridge.ResolveColor(css));
}

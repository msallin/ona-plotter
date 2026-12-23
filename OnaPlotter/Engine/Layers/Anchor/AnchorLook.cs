using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Anchor;

/// <summary>The pin's looks: a fresh pin (Leaflet's default edge 3), one
/// marked incomplete (amber, edge 2), one armed after being incomplete
/// (edge 1), the weights <c>setAnchorIncomplete</c> leaves.</summary>
internal enum PinLook
{
    Fresh = 0,
    Armed = 1,
    Incomplete = 2,
}

/// <summary>
/// How the anchor watch looks in each of its states, the
/// <c>anchorLayer.js</c> styles, as pure functions of the layer's state
/// (<see cref="AnchorLayer"/>) rather than of the order the styles were
/// set in:
/// <list type="bullet">
/// <item><b>Armed:</b> the pin and the rode line and trail in
/// <c>--map-anchor-ok</c>; the circle 2 px dashed 6 4, filled at 0.06, in
/// <c>--map-anchor-ok</c> with the boat inside it and
/// <c>--map-anchor-drag</c> outside it (the alarm look).</item>
/// <item><b>Incomplete</b> (dropped, no alarm radius): the pin, the line and
/// the trail amber (<see cref="Amber"/>), the circle hidden, so nothing reads
/// as a watch; while the Set-radius panel previews a radius, the circle in
/// amber 1.5 px dashed 2 8, filled at 0.04.</item>
/// <item><b>Raising</b> (waiting for the server): the pin's edge at 0.35 and
/// its fill at 0.4, the armed circle at 0.35 dashed 4 6 filled at 0.02, the
/// line at 0.3. The incomplete circle (hidden or previewing) is not
/// dimmed, and the trail never is.</item>
/// </list>
/// </summary>
internal static class AnchorLook
{
    public const string OkToken = "var(--map-anchor-ok, #22c55e)";
    public const string DragToken = "var(--map-anchor-drag, #ef4444)";

    /// <summary>The incomplete amber, not a palette colour (<c>INCOMPLETE_COLOR</c>).</summary>
    public static readonly Rgba Amber = new(0xf5, 0x9e, 0x0b, 255);

    /// <summary>The pin's diameter (<c>circleMarker</c> radius 5).</summary>
    public const float PinDiameterPx = 10;

    /// <summary>The pin's edge: Leaflet's default 3 for a fresh pin, 2 once
    /// marked incomplete, 1 once armed after that (the weights
    /// <c>setAnchorIncomplete</c> sets).</summary>
    public const float FreshPinStrokePx = 3;
    public const float IncompletePinStrokePx = 2;
    public const float ArmedPinStrokePx = 1;

    public const double RaisingPinStrokeOpacity = 0.35;
    public const double RaisingPinFillOpacity = 0.4;

    public const float RingWidthPx = 2;
    public const float RingDashPx = 6;
    public const float RingGapPx = 4;
    public const double RingFillOpacity = 0.06;
    public const float RaisingRingDashPx = 4;
    public const float RaisingRingGapPx = 6;
    public const double RaisingRingOpacity = 0.35;
    public const double RaisingRingFillOpacity = 0.02;
    public const float PreviewRingWidthPx = 1.5f;
    public const float PreviewRingDashPx = 2;
    public const float PreviewRingGapPx = 8;
    public const double PreviewRingFillOpacity = 0.04;

    public const float LineWidthPx = 1.5f;
    public const float LineDashPx = 4;
    public const float LineGapPx = 3;
    public const double LineOpacity = 0.7;
    public const double RaisingLineOpacity = 0.3;

    public const float TrailWidthPx = 2;
    public const float TrailDashPx = 2;
    public const float TrailGapPx = 4;
    public const double TrailOpacity = 0.55;

    /// <summary>The move handle (<c>.anchor-move-handle-dot</c>): a 30 px
    /// amber ring (2 px border) over an amber 0.25 fill, a 2 px dark
    /// <c>box-shadow</c> round it and an 8 px amber dot in the middle.</summary>
    public const float HandleDiameterPx = 30;
    public const float HandleBorderPx = 2;
    public const float HandleShadowPx = 2;
    public const float HandleDotPx = 8;

    /// <summary>The "Radius not set" label's text (Leaflet's permanent tooltip).</summary>
    public const string IncompleteText = "Radius not set";

    /// <summary>The label's bottom edge above the pin's centre, CSS px: the
    /// top tooltip's 6 px margin.</summary>
    public const float IncompleteLabelGapPx = 6;

    /// <summary>The colour of the rode line and the trail.</summary>
    public static Rgba OverlayColor(bool incomplete, Rgba ok) => incomplete ? Amber : ok;

    /// <summary>The circle for the state; <paramref name="inside"/> null
    /// (no fix measured yet) draws it as inside, as Leaflet does until the
    /// first fix.</summary>
    public static RingStyle Ring(bool incomplete, bool previewing, bool raising, bool? inside, Rgba ok, Rgba drag)
    {
        if (incomplete)
        {
            return previewing
                ? new RingStyle(true, Amber, PreviewRingWidthPx, PreviewRingDashPx, PreviewRingGapPx, 1, PreviewRingFillOpacity)
                : default;
        }
        var color = inside == false ? drag : ok;
        return raising
            ? new RingStyle(true, color, RingWidthPx, RaisingRingDashPx, RaisingRingGapPx, RaisingRingOpacity, RaisingRingFillOpacity)
            : new RingStyle(true, color, RingWidthPx, RingDashPx, RingGapPx, 1, RingFillOpacity);
    }

    /// <summary>The pin's edge, CSS px, for its look.</summary>
    public static float StrokePx(PinLook look) => look switch
    {
        PinLook.Fresh => FreshPinStrokePx,
        PinLook.Armed => ArmedPinStrokePx,
        _ => IncompletePinStrokePx,
    };

    /// <summary>The pin's sprite for its look and the raising dim: the
    /// incomplete pin amber, the others in <paramref name="ok"/>.</summary>
    public static SpriteSpec Pin(PinLook look, bool raising, Rgba ok) =>
        Pin(look == PinLook.Incomplete ? Amber : ok, StrokePx(look), raising);

    /// <summary>The pin's sprite for its colour, edge and the raising dim.</summary>
    public static SpriteSpec Pin(Rgba color, float strokePx, bool raising) => raising
        ? new SpriteSpec(SpriteShape.Circle, PinDiameterPx, strokePx, color.WithOpacity(RaisingPinFillOpacity),
            color.WithOpacity(RaisingPinStrokeOpacity))
        : new SpriteSpec(SpriteShape.Circle, PinDiameterPx, strokePx, color, color);

    /// <summary>The handle's three sprites, bottom to top: the shadow ring,
    /// the bordered disc, the dot.</summary>
    public static SpriteSpec HandleShadow => new(SpriteShape.Circle, HandleDiameterPx + HandleShadowPx, HandleShadowPx,
        Rgba.Transparent, new Rgba(0, 0, 0, 89));

    public static SpriteSpec HandleDisc => new(SpriteShape.Circle, HandleDiameterPx - HandleBorderPx, HandleBorderPx,
        Amber.WithOpacity(0.25), Amber);

    public static SpriteSpec HandleDot => new(SpriteShape.Circle, HandleDotPx, 0, Amber, Amber);
}

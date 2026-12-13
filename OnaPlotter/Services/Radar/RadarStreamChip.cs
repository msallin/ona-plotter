namespace OnaPlotter.Services.Radar;

/// <summary>A chip beside a radar's status telling the helm why an open
/// overlay shows no picture. <see cref="CssSuffix"/> completes the
/// <c>radar-status-</c> class.</summary>
public sealed record RadarStreamChipInfo(string Label, string CssSuffix, string Title);

/// <summary>
/// Maps an overlay's spoke-stream state (<see cref="SpokeStreamState"/>)
/// to the chip the radar HUD card and the Layers panel show. One rule for
/// both surfaces, so they never disagree:
/// <list type="bullet">
///   <item><c>stale</c> / <c>closed</c>: NO DATA (warning ink). No usable
///   spokes reach the plotter: radar warming or in standby, the stream
///   dropped, or every spoke refused (e.g. a spoke count that doesn't
///   match the capabilities). The canvas is cleared.</item>
///   <item><c>noHeading</c>: NO HDG (danger ink). Spokes arrive but can't
///   be placed north-up. The canvas is cleared.</item>
///   <item><c>connecting</c>, <c>live</c>, unknown or none: no chip. A first
///   connect is brief; the manager keeps a reconnect after a dead stream
///   as stale / closed.</item>
/// </list>
/// </summary>
public static class RadarStreamChip
{
    private static readonly RadarStreamChipInfo NoData = new(
        "NO DATA", "nodata",
        "No radar picture: no usable spokes are arriving (radar warming or in standby, or the stream dropped)");

    private static readonly RadarStreamChipInfo NoHeading = new(
        "NO HDG", "nohdg",
        "No radar picture: the overlay needs a true heading "
        + "(navigation.headingTrue, or headingMagnetic + magneticVariation)");

    /// <summary>The chip for the overlay of <paramref name="radarId"/>, or
    /// null when it needs none (no overlay open, or it paints).</summary>
    public static RadarStreamChipInfo? For(string radarId, IReadOnlyDictionary<string, string> states) =>
        states.TryGetValue(radarId, out var state) ? For(state) : null;

    /// <summary>The chip for one spoke-stream state; null when it needs
    /// none.</summary>
    public static RadarStreamChipInfo? For(string? state) => state switch
    {
        SpokeStreamState.Stale or SpokeStreamState.Closed => NoData,
        SpokeStreamState.NoHeading => NoHeading,
        _ => null,
    };
}

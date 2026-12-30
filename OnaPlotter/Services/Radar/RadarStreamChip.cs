using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
namespace OnaPlotter.Services.Radar;

/// <summary>The pill beside a radar's name. <see cref="CssSuffix"/>
/// completes the <c>radar-status-</c> class; <see cref="Title"/> is the
/// tooltip.</summary>
public sealed record RadarChipInfo(string Label, string CssSuffix, string Title);

/// <summary>
/// The one chip the radar HUD card and the Layers panel show beside a
/// radar's name. One rule for both surfaces, so they never disagree, and
/// one chip, so the narrow HUD card keeps its title readable.
/// <para>When the overlay's spoke stream (<see cref="RadarStreamState"/>)
/// says why the chart shows no picture, that chip replaces the power
/// status chip; its tooltip still names the status:</para>
/// <list type="bullet">
///   <item><c>Stale</c> / <c>Closed</c>: NO DATA (warning ink). No usable
///   spokes reach the plotter: radar warming or in standby, the stream
///   dropped, or every spoke refused (e.g. a spoke count that doesn't
///   match the capabilities).</item>
///   <item><c>NoHeading</c>: NO HDG (danger ink). Spokes arrive but can't
///   be placed north-up.</item>
///   <item><c>NoFix</c>: NO FIX (danger ink, the NO HDG style). Spokes
///   arrive but nothing says where the boat is. The picture is off the chart
///   and keeps painting.</item>
///   <item><c>NoGpu</c>: NO OVERLAY (warning ink). Spokes arrive but the
///   chart's engine cannot draw the picture on this device's GPU; the
///   tooltip says so.</item>
///   <item><c>Connecting</c>, <c>Live</c> or no stream: the status
///   chip (TRANSMIT, STANDBY, ...). A first connect is brief; the manager
///   keeps a reconnect after a dead stream as stale / closed.</item>
/// </list>
/// </summary>
public static class RadarStreamChip
{
    private static readonly RadarChipInfo NoGpu = new(
        "NO OVERLAY", "nodata",
        "No radar picture: this device's graphics memory cannot hold the radar picture");

    private static readonly RadarChipInfo NoData = new(
        "NO DATA", "nodata",
        "No radar picture: no usable spokes are arriving (radar warming or in standby, or the stream dropped)");

    private static readonly RadarChipInfo NoHeading = new(
        "NO HDG", "nohdg",
        "No radar picture: the overlay needs a true heading "
        + "(navigation.headingTrue, or headingMagnetic + magneticVariation)");

    private static readonly RadarChipInfo NoFix = new(
        "NO FIX", "nohdg",
        "No radar picture: the overlay needs a live own position (the GPS fix is stale)");

    /// <summary>The chip to show for a radar with power
    /// <paramref name="status"/> (null while unknown): its stream chip
    /// when its overlay paints nothing, else its status chip; null when
    /// there is neither.</summary>
    /// <example>
    /// status "transmit", stream Stale -> NO DATA, nodata,
    /// "Status: transmit. No radar picture: no usable spokes ...".
    /// status "transmit", stream Live  -> TRANSMIT, transmit, "transmit".
    /// </example>
    public static RadarChipInfo? ForRadar(
        string radarId, string? status, IReadOnlyDictionary<string, RadarStreamState> states)
    {
        var stream = For(radarId, states);
        if (status is null) return stream;
        if (stream is null) return new(status.ToUpperInvariant(), StatusClassSuffix(status), status);
        return stream with { Title = $"Status: {status}. {stream.Title}" };
    }

    /// <summary>The stream chip for the overlay of
    /// <paramref name="radarId"/>, or null when it needs none (no overlay
    /// open, or it paints).</summary>
    public static RadarChipInfo? For(string radarId, IReadOnlyDictionary<string, RadarStreamState> states) =>
        states.TryGetValue(radarId, out var state) ? For(state) : null;

    /// <summary>The stream chip for one spoke-stream state; null when it
    /// needs none.</summary>
    public static RadarChipInfo? For(RadarStreamState state) => state switch
    {
        RadarStreamState.Stale or RadarStreamState.Closed => NoData,
        RadarStreamState.NoHeading => NoHeading,
        RadarStreamState.NoFix => NoFix,
        RadarStreamState.NoGpu => NoGpu,
        RadarStreamState.Connecting or RadarStreamState.Live => null,
    };

    /// <summary>CSS suffix for a power status, whitelisted to the spec's
    /// values so a hostile server string (e.g. "transmit hidden") can't
    /// smuggle extra class tokens that visually neutralise the chip. The
    /// free-form string still shows as the chip's text and tooltip.</summary>
    public static string StatusClassSuffix(string status) =>
        status.Trim().ToLowerInvariant() switch
        {
            RadarStatus.Transmit => RadarStatus.Transmit,
            RadarStatus.Standby => RadarStatus.Standby,
            RadarStatus.Off => RadarStatus.Off,
            RadarStatus.Warming => RadarStatus.Warming,
            RadarStatus.Preparing => RadarStatus.Preparing,
            _ => "unknown",
        };
}

namespace OnaPlotter.Models;

/// <summary>
/// The boat's last fix, held once for <see cref="NavigationData"/> and the
/// states behind it that measure from it. Only <see cref="NavigationData"/>
/// writes it, under its lock.
/// </summary>
internal sealed class OwnFix(InstrumentReadings instruments)
{
    /// <summary>In degrees, stale or not; null before the first one.</summary>
    public (double Lat, double Lon)? Position { get; set; }

    /// <inheritdoc cref="InstrumentReadings.IsLive"/>
    public bool IsLive => instruments.IsLive(InstrumentChannel.Position);
}

namespace OnaPlotter.Models;

/// <summary>
/// A buddy entry from sbender9/signalk-buddylist-plugin. The URN is a SignalK
/// vessel identifier (typically <c>urn:mrn:imo:mmsi:&lt;MMSI&gt;</c>); the name
/// is the friendly label the captain assigned.
/// </summary>
public sealed record SignalkBuddy(string Urn, string Name)
{
    /// <summary>The URN's MMSI, null without one; matches a buddy to its AIS
    /// target.</summary>
    public string? Mmsi => Utilities.Mmsi.Of(Urn);
}

namespace OnaPlotter.Utilities;

/// <summary>The MMSI in a Signal K identifier.</summary>
public static class Mmsi
{
    private const string Marker = "mmsi:";

    /// <summary>The MMSI of a context or URN, null when it carries none.
    /// <code>
    /// "vessels.urn:mrn:imo:mmsi:211234567" -> "211234567"
    /// "urn:mrn:imo:mmsi:211234567"         -> "211234567"
    /// "vessels.urn:mrn:signalk:uuid:c0d7"  -> null
    /// "vessels.urn:mrn:imo:mmsi:"          -> null
    /// </code>
    /// </summary>
    public static string? Of(string urnOrContext)
    {
        int at = urnOrContext.LastIndexOf(Marker, StringComparison.Ordinal);
        if (at < 0) return null;
        int start = at + Marker.Length;
        return start < urnOrContext.Length ? urnOrContext[start..] : null;
    }
}

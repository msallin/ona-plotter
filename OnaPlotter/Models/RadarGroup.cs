namespace OnaPlotter.Models;

/// <summary>
/// Groups the radar ids that belong to one physical radar. A dual-range
/// radar is listed once per range, with ids that differ only in a
/// trailing letter after the serial number; the auto-toggle paints one
/// overlay per group so two pictures of the same antenna don't stack.
/// </summary>
public static class RadarGroup
{
    /// <summary>The id with one trailing ASCII uppercase letter removed
    /// when that letter follows a digit and the id is at least three
    /// characters long; any other id is its own group.
    /// <code>
    ///   "nav0231A" -> "nav0231"
    ///   "nav0231B" -> "nav0231"
    ///   "garmin-1" -> "garmin-1"
    ///   "radarA"   -> "radarA"
    ///   "1A"       -> "1A"
    /// </code></summary>
    public static string KeyOf(string id)
    {
        if (id.Length < 3) return id;
        char last = id[^1];
        return last is >= 'A' and <= 'Z' && char.IsAsciiDigit(id[^2]) ? id[..^1] : id;
    }
}

namespace OnaPlotter.Services.ServerNotifications;

/// <summary>
/// The paths of the Signal K Collision Alerts plugin's per-target
/// notifications, and the mapping between their target ids and this
/// plotter's target keys, both ways.
/// </summary>
public static class CollisionAlertPaths
{
    /// <summary>Path prefix of the plugin's per-target notifications;
    /// the target id follows, colons kept
    /// (<c>notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567</c>).</summary>
    public const string Prefix = "notifications.navigation.closestApproach.";

    /// <summary>True for a path of one of the plugin's notifications.</summary>
    public static bool Owns(string path) => path.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// The plugin's notification path for one of this plotter's targets,
    /// or null when there is no reliable one. Vessels are keyed by their
    /// vessel key, colons kept; a Mayara ARPA target
    /// (<c>radars.&lt;rid&gt;.targets.&lt;n&gt;</c>, here
    /// <c>radar.&lt;rid&gt;.&lt;n&gt;</c>) is <c>targets.radar:&lt;rid&gt;-&lt;n&gt;</c>
    /// to the plugin, as the Mayara plugin publishes it:
    /// <code>
    /// vessels.urn:mrn:imo:mmsi:211234567 -> ...closestApproach.urn:mrn:imo:mmsi:211234567
    /// radar.nav1034A.17                  -> ...closestApproach.radar:nav1034A-17
    /// radar.192.168.1.42.17              -> null (Mayara's ids have no dots)
    /// </code>
    /// </summary>
    public static string? PathFor(string context)
    {
        const string vesselsPrefix = "vessels.";
        if (context.StartsWith(vesselsPrefix, StringComparison.Ordinal))
            return string.Concat(Prefix, context.AsSpan(vesselsPrefix.Length));
        if (RadarTargetIds.FromRadarContext(context) is { } ids)
            return $"{Prefix}radar:{ids.RadarId}-{ids.TargetNumber}";
        return null;
    }

    /// <summary>This plotter's key for the target of one of the plugin's
    /// notifications (<see cref="LocalTargetKey"/> of its target
    /// reference).</summary>
    public static string TargetKeyOf(ServerNotification n)
        => LocalTargetKey(n.TargetRef ?? TargetRefFromPath(n.Path));

    /// <summary>
    /// The key this plotter uses for the plugin's target, so snooze,
    /// dismiss and the vessel lookup line up with the local CPA rule.
    /// Vessels keep their path; a Mayara ARPA target maps to this
    /// plotter's radar context:
    /// <code>
    /// vessels.urn:mrn:imo:mmsi:211234567 -> vessels.urn:mrn:imo:mmsi:211234567
    /// targets.radar:nav1034A-17          -> radar.nav1034A.17
    /// targets.camera:c1                  -> targets.camera:c1
    /// </code>
    /// </summary>
    public static string LocalTargetKey(string targetRef)
    {
        const string targetsPrefix = "targets.";
        if (targetRef.StartsWith(targetsPrefix, StringComparison.Ordinal)
            && RadarTargetIds.FromPluginId(targetRef[targetsPrefix.Length..]) is { } ids)
            return RadarTargetIds.ToRadarContext(ids);
        return targetRef;
    }

    /// <summary>
    /// Target reference for a notification that names its target nowhere
    /// else. The plugin keys vessels by their vessel key and sensor targets
    /// by <c>type:id</c>; only the sensor types below go to
    /// <c>targets.</c>, anything else is taken for a vessel key:
    /// <code>
    /// ...closestApproach.urn:mrn:imo:mmsi:211234567 -> vessels.urn:mrn:imo:mmsi:211234567
    /// ...closestApproach.mmsi:211234567            -> vessels.mmsi:211234567
    /// ...closestApproach.radar:nav1034A-17         -> targets.radar:nav1034A-17
    /// </code>
    /// When the plugin learns a new sensor type, add it to
    /// <see cref="SensorTargetTypes"/>.
    /// </summary>
    public static string TargetRefFromPath(string path)
    {
        string id = path[Prefix.Length..];
        int colon = id.IndexOf(':');
        bool sensor = colon > 0 && SensorTargetTypes.Contains(id[..colon]);
        return (sensor ? "targets." : "vessels.") + id;
    }

    /// <summary>Sensor types the plugin reads from <c>targets.&lt;type&gt;:&lt;id&gt;</c>.</summary>
    private static readonly HashSet<string> SensorTargetTypes = new(StringComparer.Ordinal) { "radar", "camera" };
}

/// <summary>
/// Mapping between this plotter's radar contexts and the Signal K
/// <c>targets.*</c> ids the Mayara plugin publishes for the same ARPA
/// target. Mayara numbers its targets, so the last <c>-</c> of a plugin id
/// separates the radar id from the target number, and its radar ids
/// contain no dots.
/// <code>
/// "radar.nav1034A.17"         &lt;-> "radar:nav1034A-17"
/// "radar.nav-1.3"             &lt;-> "radar:nav-1-3"
/// "radar.192.168.1.42.17"      -> null (dotted radar id)
/// "radar.r1.T001"              -> null (target id not a number)
/// </code>
/// </summary>
internal static class RadarTargetIds
{
    public readonly record struct Ids(string RadarId, string TargetNumber);

    /// <summary>From OnaPlotter's <c>radar.&lt;rid&gt;.&lt;n&gt;</c> context.</summary>
    public static Ids? FromRadarContext(string context)
    {
        if (!context.StartsWith(AisStore.RadarContextPrefix, StringComparison.Ordinal)) return null;
        var rest = context.AsSpan(AisStore.RadarContextPrefix.Length);
        int dot = rest.IndexOf('.');
        if (dot <= 0 || rest[(dot + 1)..].IndexOf('.') >= 0) return null;
        var radar = rest[..dot];
        var number = rest[(dot + 1)..];
        if (!IsNumber(number)) return null;
        return new Ids(radar.ToString(), number.ToString());
    }

    /// <summary>From the plugin's target id (<c>radar:&lt;rid&gt;-&lt;n&gt;</c>,
    /// the part after <c>targets.</c> or after the notification prefix).</summary>
    public static Ids? FromPluginId(string id)
    {
        const string prefix = "radar:";
        if (!id.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = id.AsSpan(prefix.Length);
        int dash = rest.LastIndexOf('-');
        if (dash <= 0 || rest[..dash].IndexOf('.') >= 0) return null;
        var number = rest[(dash + 1)..];
        if (!IsNumber(number)) return null;
        return new Ids(rest[..dash].ToString(), number.ToString());
    }

    /// <summary>OnaPlotter's context for the ids.</summary>
    public static string ToRadarContext(Ids ids) => $"{AisStore.RadarContextPrefix}{ids.RadarId}.{ids.TargetNumber}";

    private static bool IsNumber(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return false;
        foreach (char c in s)
            if (!char.IsAsciiDigit(c)) return false;
        return true;
    }
}

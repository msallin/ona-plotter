using System.Text.Json;

namespace OnaPlotter.Services.ServerNotifications;

/// <summary>
/// The <c>data</c> block the Signal K Collision Alerts plugin attaches to
/// each <c>notifications.navigation.closestApproach.&lt;targetId&gt;</c>
/// notification. Everything the banner needs to show the threat in
/// OnaPlotter's own CPA format, without re-deriving it from the message
/// text. SI units throughout, as on the wire. Source, range, course and
/// speed are here because they make two blocks differ: a refresh that
/// repeats the CPA and TCPA but moves the range restarts the countdown
/// (<see cref="ServerNotificationStore.DataChangedAtUtc"/>).
/// <para>Wire example:</para>
/// <code>
/// "data": { "targetRef": "vessels.urn:mrn:imo:mmsi:211234567",
///           "source": "ais", "cpa": 778, "tcpa": 360, "range": 4100,
///           "targetCog": 1.57, "targetSog": 5.2, "cpaPositions": {...} }
/// -> CollisionAlertData("vessels.urn:mrn:imo:mmsi:211234567", "ais",
///                       778, 360, 4100, 1.57, 5.2)
/// </code>
/// </summary>
/// <param name="TargetRef">Signal K path of the target, e.g.
/// <c>vessels.urn:mrn:imo:mmsi:211234567</c> for AIS or
/// <c>targets.radar:nav1034A-17</c> for a radar target. Equals the AIS
/// context OnaPlotter keys vessels by, so it unifies with the local CPA
/// rule's target key (snooze, dismiss).</param>
/// <param name="Source">Sensor that saw the target ("ais", "radar", ...);
/// null when the plugin omitted it.</param>
/// <param name="CpaMetres">Predicted closest approach distance.</param>
/// <param name="TcpaSeconds">Seconds to the closest approach at the time
/// the plugin raised or last refreshed the notification.</param>
/// <param name="RangeMetres">Current distance to the target; null when
/// absent.</param>
/// <param name="TargetCogRad">Target course over ground, radians true;
/// null when the target is stopped or the field is absent.</param>
/// <param name="TargetSogMs">Target speed over ground, m/s; null when
/// absent.</param>
public sealed record CollisionAlertData(
    string TargetRef,
    string? Source,
    double CpaMetres,
    double TcpaSeconds,
    double? RangeMetres,
    double? TargetCogRad,
    double? TargetSogMs)
{
    /// <summary>Path prefix of the plugin's per-target notifications;
    /// the target id follows, colons kept
    /// (<c>notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567</c>).</summary>
    public const string NotificationPathPrefix = "notifications.navigation.closestApproach.";

    /// <summary>Parses the plugin's <c>data</c> object. Requires a
    /// non-empty <c>targetRef</c> and finite <c>cpa</c> / <c>tcpa</c>
    /// numbers; anything else returns false so the caller falls back to
    /// the notification's message text. Optional numbers that are missing,
    /// null or non-finite read as null.</summary>
    public static bool TryParse(JsonElement data, out CollisionAlertData? result)
    {
        result = null;
        if (data.ValueKind != JsonValueKind.Object) return false;
        if (!data.TryGetProperty("targetRef", out var refEl)
            || refEl.ValueKind != JsonValueKind.String
            || refEl.GetString() is not { Length: > 0 } targetRef)
            return false;
        if (ReadFinite(data, "cpa") is not { } cpa || ReadFinite(data, "tcpa") is not { } tcpa)
            return false;
        string? source = data.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.String
            ? srcEl.GetString()
            : null;
        result = new CollisionAlertData(
            targetRef, source, cpa, tcpa,
            ReadFinite(data, "range"),
            ReadFinite(data, "targetCog"),
            ReadFinite(data, "targetSog"));
        return true;
    }

    private static double? ReadFinite(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el)
        && el.ValueKind == JsonValueKind.Number
        && el.TryGetDouble(out var d)
        && double.IsFinite(d)
            ? d
            : null;
}

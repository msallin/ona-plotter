using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Routes self-context <c>notifications.*</c> deltas into the
/// <see cref="ServerNotificationStore"/>. The SignalK value is one of:
/// <list type="bullet">
/// <item>Object: <c>{ "state": "alarm"|"warn"|..., "method": [...], "message": "...",
/// "location": "Engine Room" }</c> (armed)</item>
/// <item>JSON null OR object with state="normal" (cleared)</item>
/// </list>
/// Unknown shapes (numbers, strings, arrays) fail safe to a clear - no
/// point flapping the alarm stack on a malformed message.
/// <para>On the Collision Alerts plugin's path prefix
/// (<c>notifications.navigation.closestApproach.*</c>) only the plugin's own
/// notifications keep their path as the store key
/// (<see cref="ClosestApproachPublishers.IsCollisionAlertsNotification"/>);
/// another publisher's (SK Derived Data) goes under
/// <see cref="ClosestApproachPublishers.OtherPublisherKey"/>, so the two
/// neither overwrite each other nor let Derived Data stand in for the
/// plugin.</para>
/// <para>An NMEA 2000 alert has a key per device
/// (<see cref="NmeaAlerts"/>).</para>
/// </summary>
internal sealed class ServerNotificationDeltaHandler
{
    private readonly ServerNotificationStore _store;
    private readonly NmeaAlertRepeats _nmeaRepeats;

    public ServerNotificationDeltaHandler(ServerNotificationStore store, TimeProvider time)
    {
        _store = store;
        _nmeaRepeats = new NmeaAlertRepeats(time);
    }

    /// <summary>Applies one notification value published by
    /// <paramref name="source"/> (the update's <c>$source</c>) at
    /// <paramref name="stampedUtc"/> (its timestamp). Returns true
    /// when the store changed (caller fires OnDataChanged so AlarmManager
    /// re-evaluates promptly).</summary>
    public bool Route(string path, DeltaValue rawValue, string? source, DateTime? stampedUtc)
    {
        bool closestApproach = CollisionAlertPaths.Owns(path);

        bool isNmeaAlert = NmeaAlerts.Is(path);
        string sourceKey = isNmeaAlert ? NmeaAlerts.KeyFor(path, source) : path;
        if (isNmeaAlert)
        {
            if (IsCleared(rawValue)) return EndNmeaAlert(sourceKey, stampedUtc);
            _nmeaRepeats.Stated(sourceKey, stampedUtc);
        }

        // JSON null on the value: server cleared the notification. On the
        // plugin's prefix a null carries no payload to tell publishers
        // apart; one through the Notifications API clears whichever of
        // the plugin's and another API publisher's it may be.
        if (rawValue.IsNull)
        {
            if (!closestApproach || ClosestApproachPublishers.IsCollisionAlerts(source))
                return _store.Clear(path, source: source);
            bool cleared = _store.Clear(ClosestApproachPublishers.OtherPublisherKey(path, source));
            if (string.Equals(source, ClosestApproachPublishers.NotificationsApiSource, StringComparison.Ordinal))
                cleared |= _store.Clear(path);
            return cleared;
        }

        // Bare bool true: rare legacy form ("we have a notification");
        // treat as armed. Numbers, strings, false: clear, so a malformed
        // delta doesn't latch.
        if (!rawValue.IsObject)
        {
            string key = closestApproach && !ClosestApproachPublishers.IsCollisionAlerts(source)
                ? ClosestApproachPublishers.OtherPublisherKey(path, source)
                : sourceKey;
            return rawValue.TryGetBool(out var armed) && armed
                ? _store.Apply(key, new NotificationValue { State = "alarm", Source = source })
                : _store.Clear(key, source: source);
        }

        // A flat {latitude, longitude} object is still an object
        // without a state, i.e. armed; give it the same parse.
        if (!rawValue.TryGetElement(out var el))
        {
            el = rawValue.ToJsonElement();
        }

        var value = Parse(el, MobPath.Is(path)) with { Source = source };
        return closestApproach
            ? ApplyClosestApproach(path, el, value)
            : _store.Apply(sourceKey, value);
    }

    /// <summary>Applies an alarm of the server's list, whose
    /// <paramref name="value"/> is that of its delta. It counts as raised
    /// through the Notifications API: only of those can the stream leave one
    /// out. The list does not name the <c>$source</c>, so what has it in its
    /// store key is left to the stream, which would show it a second time: an
    /// NMEA 2000 alert and another plugin's CPA alarm.</summary>
    public bool RouteListed(string path, JsonElement value)
    {
        bool hasSourceInKey = NmeaAlerts.Is(path)
            || (CollisionAlertPaths.Owns(path) && !(value.TryGetProperty("data", out var data) && IsPluginData(data)));
        return !hasSourceInKey && Route(path, value, ClosestApproachPublishers.NotificationsApiSource, stampedUtc: null);
    }

    /// <summary>The Collision Alerts plugin's data block names its target even
    /// when its numbers are unusable:
    /// <c>{"targetRef":"vessels.urn:...", ...}</c>.</summary>
    private static bool IsPluginData(JsonElement data) => data.TextOf("targetRef") is { Length: > 0 };

    /// <summary>Reads the object form. Every part is optional; SignalK 2.21
    /// added <c>id</c> and <c>status</c>.</summary>
    private static NotificationValue Parse(JsonElement el, bool isMob)
    {
        var (latitude, longitude) = ReadPosition(el, isMob);
        return new NotificationValue
        {
            // An object without a state is armed: most plugins send one only
            // while armed, and it is safer to surface than to drop.
            State = el.TextOf("state") ?? "alarm",
            Message = el.TextOf("message"),
            Id = el.TextOf("id"),
            Status = ReadStatus(el),
            Latitude = latitude,
            Longitude = longitude,
            CreatedAt = SignalkTimestamp.TryParseUtc(el.TextOf("createdAt"), out var createdAt) ? createdAt : null,
            MethodIncludesSound = ReadMethodIncludesSound(el),
            Location = el.TextOf("location"),
        };
    }

    /// <summary>Where a safety alarm (MOB, fire, collision) is, when the
    /// server had a fix. On a MOB <c>position</c> is where the boat was when
    /// the server heard of it; the plotter that raised it says where the
    /// person is in <c>data</c>.</summary>
    private static (double? Latitude, double? Longitude) ReadPosition(JsonElement el, bool isMob)
    {
        if (isMob && el.TryGetProperty("data", out var data) && data.TryGetLatLon(out var lat, out var lon))
            return (lat, lon);
        if (el.TryGetProperty("position", out var position) && position.TryGetLatLon(out lat, out lon))
            return (lat, lon);
        return (null, null);
    }

    /// <summary>The <c>status</c> object. A flag that is missing or not
    /// <c>true</c> is false: if in doubt, the action is not
    /// supported.</summary>
    private static NotificationStatus? ReadStatus(JsonElement el)
    {
        if (!el.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object) return null;
        return new NotificationStatus(
            Silenced: Flag(status, "silenced"),
            Acknowledged: Flag(status, "acknowledged"),
            CanSilence: Flag(status, "canSilence"),
            CanAcknowledge: Flag(status, "canAcknowledge"));

        static bool Flag(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    }

    /// <summary><c>["visual", "sound"]</c> on a fresh alarm, <c>["visual"]</c>
    /// once silenced, <c>[]</c> once acknowledged; null without such an
    /// array.</summary>
    private static bool? ReadMethodIncludesSound(JsonElement el)
    {
        if (!el.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.Array) return null;
        foreach (var entry in method.EnumerateArray())
        {
            if (string.Equals(entry.TextOrNull(), "sound", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>A value on the Collision Alerts plugin's prefix: the plugin's
    /// own keeps its path and carries the numbers the banner shows in
    /// OnaPlotter's CPA format. Another publisher's data block is not
    /// read.</summary>
    private bool ApplyClosestApproach(string path, JsonElement el, NotificationValue value)
    {
        el.TryGetProperty("data", out var data);
        bool matchesPluginEntry = value.Id is not null
            && _store.TryGet(path, out var held)
            && string.Equals(held.Id, value.Id, StringComparison.Ordinal);
        string key = path;
        CollisionAlertData? collision = null;
        if (ClosestApproachPublishers.IsCollisionAlertsNotification(value.Source, IsPluginData(data), matchesPluginEntry))
            CollisionAlertData.TryParse(data, out collision);
        else
            key = ClosestApproachPublishers.OtherPublisherKey(path, value.Source);
        // Servers without notification management get the target's path in
        // `other` as well; it names the target when the data block is missing
        // or malformed.
        return _store.Apply(key, value with
        {
            Collision = collision,
            TargetRef = collision?.TargetRef ?? ReadTargetRef(el, "other"),
        });
    }

    /// <summary>Whether the value states that there is no alarm: null, a
    /// state such as "normal", or what is neither an object nor true.</summary>
    private static bool IsCleared(DeltaValue value)
    {
        if (!value.IsObject) return !(value.TryGetBool(out var armed) && armed);
        return value.TryGetElement(out var el)
            && el.TextOf("state") is { } state
            && ServerNotificationStore.MapSeverity(state) is null;
    }

    /// <summary>Ends the alert at <paramref name="key"/>, and what is left of
    /// the same device under its CAN name
    /// (<see cref="NmeaAlerts.MayBeNameBehind"/>): one that fell silent with
    /// it. An alert another device still repeats stays.</summary>
    private bool EndNmeaAlert(string key, DateTime? endedUtc)
    {
        List<string>? over = null;
        foreach (var n in _store.ActiveView)
        {
            if (n.Path == key || (NmeaAlerts.MayBeNameBehind(n.Path, key) && _nmeaRepeats.WasSilentAt(n.Path, endedUtc)))
                (over ??= []).Add(n.Path);
        }
        if (over is null) return false;
        foreach (var ended in over)
        {
            _store.Clear(ended);
            _nmeaRepeats.Forget(ended);
        }
        return true;
    }

    /// <summary>A Signal K target path from a string field:
    /// <c>"vessels.urn:mrn:imo:mmsi:211234567"</c> or
    /// <c>"targets.radar:r1-7"</c>; anything else (free text) is null.</summary>
    private static string? ReadTargetRef(JsonElement obj, string name) =>
        obj.TextOf(name) is { Length: > 8 } s
        && (s.StartsWith("vessels.", StringComparison.Ordinal) || s.StartsWith("targets.", StringComparison.Ordinal))
        && s.IndexOf(' ') < 0
            ? s
            : null;

    /// <summary>Drops every cached notification but the MOBs. While disconnected we
    /// can't see the server clear one, and a stale "ANCHOR DRAGGING"
    /// banner from before the drop would mislead; the server
    /// re-publishes the active set on reconnect.</summary>
    public void Reset()
    {
        _store.Reset();
        _nmeaRepeats.Reset();
    }
}

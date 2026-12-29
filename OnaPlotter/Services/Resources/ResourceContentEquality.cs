using System.Runtime.InteropServices;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Resources;

/// <summary>
/// Whether two versions of one resource are the same. The JSON the server
/// stored decides: the models are read from it, and it has what they leave
/// out. Only a waypoint can be the app's own version of it
/// (<see cref="SameWaypoint"/>).
/// </summary>
internal static class ResourceContentEquality
{
    /// <summary>True when the server holds the same resource for both,
    /// however each spells its numbers. An edit writes the stored JSON back, so
    /// another client's change to any field counts, or the edit would undo it.
    /// The server's stamps do not: the REST read carries them, a delta may
    /// not. One without that JSON is the same only as itself.</summary>
    public static bool SameStored(IStoredResource a, IStoredResource b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Stored is not { } x || b.Stored is not { } y) return false;
        try { return EqualsBesidesStamps(x, y); }
        catch (InvalidOperationException) { return false; }   // a field name that is no valid Unicode
    }

    /// <summary><see cref="SameStored"/> for a waypoint, which may be a MOB pin
    /// as the app has it (<c>MobPins</c>): one the server never sent has no
    /// JSON, and one set inactive here keeps that of the active pin.</summary>
    public static bool SameWaypoint(SignalkWaypoint a, SignalkWaypoint b) =>
        a.IsMobActive == b.IsMobActive
        && a.MobAlarmId == b.MobAlarmId
        && (SameStored(a, b) || (a.Stored is null && b.Stored is null && SameOwnPin(a, b)));

    private static bool SameOwnPin(SignalkWaypoint a, SignalkWaypoint b) =>
        a.Name == b.Name
        && a.Description == b.Description
        && a.Latitude == b.Latitude
        && a.Longitude == b.Longitude
        && a.CreatedAt == b.CreatedAt
        && a.IsMob == b.IsMob;

    private static bool EqualsBesidesStamps(JsonElement x, JsonElement y)
    {
        if (x.ValueKind != JsonValueKind.Object || y.ValueKind != JsonValueKind.Object)
            return JsonContentEquals(x, y);
        foreach (var p in x.EnumerateObject())
        {
            if (ResourceBodyMerge.IsServerStamp(p.Name)) continue;
            if (!y.TryGetProperty(p.Name, out var other) || !JsonContentEquals(p.Value, other)) return false;
        }
        // By name, not by number: JSON may have a name twice.
        foreach (var p in y.EnumerateObject())
        {
            if (!ResourceBodyMerge.IsServerStamp(p.Name) && !x.TryGetProperty(p.Name, out _)) return false;
        }
        return true;
    }

    /// <summary>By content, so 1.0 and 1.00 are equal. The same bytes are
    /// the same content; most comparisons end there, and it is many times
    /// faster than <see cref="JsonElement.DeepEquals"/>. That one throws on
    /// text that is no valid Unicode and on a number whose exponent does
    /// not fit an int. Both count as a change: one such resource must not
    /// stop the refresh of the others.</summary>
    private static bool JsonContentEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        if (JsonMarshal.GetRawUtf8Value(a).SequenceEqual(JsonMarshal.GetRawUtf8Value(b))) return true;
        try { return JsonElement.DeepEquals(a, b); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException) { return false; }
    }
}

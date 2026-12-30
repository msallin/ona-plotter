using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Routes the deltas of fixed AIS stations into <see cref="AtonStore"/>,
/// never into <see cref="AisStore"/>, whose targets the collision alarms
/// judge: Aids to Navigation (context <c>atons.urn:mrn:imo:mmsi:NNN</c>) and
/// base stations (<c>shore.basestations.urn:mrn:imo:mmsi:NNN</c>, or
/// <c>atons.*</c> with the AIS class <c>BASE</c>).
/// </summary>
internal sealed class AtonDeltaHandler
{
    private const string AtonPrefix = "atons.";
    private const string BaseStationPrefix = "shore.basestations.";

    private readonly AtonStore _atons;
    private readonly ServerTime _serverTime;

    /// <param name="atons">Where the stations go.</param>
    /// <param name="serverTime">Places a station's timestamp on the client
    /// clock.</param>
    public AtonDeltaHandler(AtonStore atons, ServerTime serverTime)
    {
        _atons = atons;
        _serverTime = serverTime;
    }

    /// <summary>True when the delta context is an AtoN's or a base
    /// station's. Neither ever matches the self context, which is only ever set
    /// from a <c>vessels.*</c> URN.</summary>
    internal static bool IsAtonContext(string? context) =>
        context is not null
        && (context.StartsWith(AtonPrefix, StringComparison.Ordinal) || IsBaseStationContext(context));

    private static bool IsBaseStationContext(string context) =>
        context.StartsWith(BaseStationPrefix, StringComparison.Ordinal);

    public void Apply(SignalkDelta delta)
    {
        // One key for a station that two parsers put under either context,
        // or the chart would draw it twice:
        // "shore.basestations.urn:mrn:imo:mmsi:002442103" -> "atons.urn:mrn:imo:mmsi:002442103"
        string context = delta.Context!;
        bool isBaseStation = IsBaseStationContext(context);
        if (isBaseStation) context = string.Concat(AtonPrefix, context.AsSpan(BaseStationPrefix.Length));

        foreach (var update in delta.Updates!)
        {
            if (update.Values is null) continue;
            var seen = HeardAt(update);
            foreach (var val in update.Values)
            {
                if (val.Path is null) continue;
                _atons.Apply(context, val.Path, val.Value, seen);
            }
            // The context alone says it, whether the class came or not.
            if (isBaseStation) _atons.Apply(context, SkPaths.Sensors.AisClass, Aton.BaseStationClass, seen);
        }
    }

    // Null, thus now, when no timestamp tells the age.
    private DateTime? HeardAt(SignalkUpdate update) =>
        SignalkTimestamp.TryParseUtc(update.Timestamp, out var serverUtc)
        && _serverTime.Place(serverUtc) is { IsUndated: false } heard
            ? heard.Utc
            : null;

    /// <summary>Drops every AtoN. The server re-broadcasts the active set
    /// on reconnect (each AtoN sends Type 21 every ~3 min anyway), so a
    /// stale buoy 100 nm astern is just noise while disconnected.</summary>
    public void Reset() => _atons.Reset();
}

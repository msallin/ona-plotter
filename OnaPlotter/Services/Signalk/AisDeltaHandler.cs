using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Routes other-vessel deltas and radar ARPA targets into
/// <see cref="AisStore"/>. Radar targets arrive under the self context
/// (<c>radars.&lt;rid&gt;.targets.&lt;tid&gt;...</c>) and are stored under a
/// synthesised <c>radar.&lt;rid&gt;.&lt;tid&gt;</c> context so the alarm /
/// CPA pipeline treats them uniformly with AIS vessels.
/// </summary>
internal sealed class AisDeltaHandler
{
    private readonly AisStore _ais;

    public AisDeltaHandler(AisStore ais)
    {
        _ais = ais;
    }

    /// <summary>Places a server-clock instant on the client clock
    /// (<see cref="AisStore.Place"/>), for self values that are aged the
    /// same way as AIS fixes.</summary>
    public Observation Place(DateTime? serverUtc) => _ais.Place(serverUtc);

    /// <inheritdoc cref="AisStore.AgeOf"/>
    public TimeSpan AgeOf(DateTime serverUtc) => _ais.AgeOf(serverUtc);

    /// <summary>Applies a delta whose context is another vessel or, under
    /// <c>sar.*</c>, a distress beacon (<see cref="AisSart.TrackedContext"/>).</summary>
    public void Apply(SignalkDelta delta)
    {
        if (AisSart.TrackedContext(delta.Context!) is not { } context) return;
        foreach (var update in delta.Updates!)
        {
            if (update.Values is null)
                continue;

            // Parse the wire timestamp once per update (e.g.
            // "2024-01-01T12:00:00.000Z"). When absent or malformed, leave
            // null so AisVessel.Apply falls back to delta-arrival time.
            DateTime? skTs = SignalkTimestamp.TryParseUtc(update.Timestamp, out var parsedTs)
                ? parsedTs
                : null;

            // Only the Collision Alerts plugin's closest approach tells
            // which targets it judges. SK Derived Data publishes the same
            // path for every vessel in range, so a closest approach from any
            // other (or no) $source is dropped rather than taken for the
            // plugin's.
            bool fromCollisionAlerts = ClosestApproachPublishers.IsCollisionAlerts(update.Source);

            foreach (var val in update.Values)
            {
                if (val.Path is null)
                    continue;
                if (!fromCollisionAlerts
                    && string.Equals(val.Path, SkPaths.Navigation.ClosestApproach, StringComparison.Ordinal))
                    continue;

                _ais.Apply(context, val.Path, val.Value, skTs);
            }
        }
    }

    /// <summary>
    /// Routes a radar-target delta. Two wire shapes seen in the wild,
    /// both handled:
    /// <list type="number">
    ///   <item>Spec (v3.1): <c>radars.&lt;rid&gt;.targets.&lt;tid&gt;</c>
    ///     with the whole target object (id, status, position, motion) as
    ///     value. <c>value: null</c> signals target deletion.</item>
    ///   <item>Per-field (early Mayara):
    ///     <c>radars.&lt;rid&gt;.targets.&lt;tid&gt;.&lt;field&gt;</c>
    ///     with per-field values (position / course / speed).</item>
    /// </list>
    /// Malformed / unknown shapes drop silently - the receive loop must
    /// stay alive no matter what the server emits.
    /// </summary>
    /// <param name="skTimestamp">The update's <c>timestamp</c> (server
    /// clock; the server fills in its own when the radar's plugin sends
    /// none): what waited in a queue is no fresh fix.</param>
    public void ApplyRadar(string path, DeltaValue value, DateTime? skTimestamp)
    {
        if (TryParseRadarTargetPath(path) is not { } target) return;
        // Per field value of every radar target: one allocation for the
        // context key, none for the parse.
        string ctx = target.BuildContext();

        // Spec shape: value is the whole target object (or null for
        // deletion). No field because the path stops at target id.
        if (!target.HasField)
        {
            if (value.IsNull)
            {
                _ais.RemoveContext(ctx, skTimestamp);
                return;
            }
            if (value.TryGetElement(out var targetEl) && targetEl.ValueKind == JsonValueKind.Object)
            {
                // The radar gave the target up: gone, like a null.
                if (IsLost(targetEl))
                {
                    _ais.RemoveContext(ctx, skTimestamp);
                    return;
                }
                // Translate into the field-keyed shape AisVessel.Apply
                // understands. Position first so the vessel has
                // coordinates on the first delta; motion fields follow
                // and update what's already in the store.
                if (targetEl.TryGetProperty("position", out var pos)
                    && pos.ValueKind == JsonValueKind.Object)
                {
                    _ais.Apply(ctx, "position", pos, skTimestamp);
                }
                if (targetEl.TryGetProperty("motion", out var motion)
                    && motion.ValueKind == JsonValueKind.Object)
                {
                    if (motion.TryGetProperty("course", out var cog)
                        && cog.ValueKind == JsonValueKind.Number)
                        _ais.Apply(ctx, "course", cog, skTimestamp);
                    if (motion.TryGetProperty("speed", out var sog)
                        && sog.ValueKind == JsonValueKind.Number)
                        _ais.Apply(ctx, "speed", sog, skTimestamp);
                }
            }
            return;
        }

        // Per-field shape: value is the field's primitive; pass through.
        // A "status" of "lost" ends the target, like the whole-object
        // shape's.
        if (target.Field.SequenceEqual("status")
            && value.TryGetString(out var status) && status == LostStatus)
        {
            _ais.RemoveContext(ctx, skTimestamp);
            return;
        }
        _ais.Apply(ctx, FieldName(target.Field), value, skTimestamp);
    }

    // ARPA target status: "acquiring" / "tracking" / "lost". A lost target
    // is no longer tracked; the mayara plugin deletes it the same way.
    // Input:  {"status":"lost","position":{...}}  -> true
    private static bool IsLost(JsonElement target) =>
        target.TryGetProperty("status", out var status) && IsLostStatus(status);

    private static bool IsLostStatus(JsonElement status) =>
        status.ValueKind == JsonValueKind.String && status.ValueEquals(LostStatus);

    private const string LostStatus = "lost";

    // The fields AisVessel.Apply knows come back as literals, so the
    // common per-field shape allocates nothing for the field name.
    private static string FieldName(ReadOnlySpan<char> field) => field switch
    {
        "position" => "position",
        "course" => "course",
        "speed" => "speed",
        _ => field.ToString(),
    };

    /// <summary>
    /// Parses a radar-target delta path. Splits on the literal
    /// <c>.targets.</c> separator so radar ids containing dots
    /// (IPv4-style hardware identifiers) still parse:
    /// <code>
    /// "radars.r1.targets.t1"                       -> ("r1", "t1", null)       spec shape
    /// "radars.r1.targets.t1.position"              -> ("r1", "t1", "position")
    /// "radars.192.168.1.42.targets.T001.position"  -> ("192.168.1.42", "T001", "position")
    /// "radars.r1.status", "radars..targets.t1"     -> null
    /// </code>
    /// </summary>
    internal static RadarTargetPath? TryParseRadarTargetPath(string path)
    {
        if (!path.StartsWith(RadarTargetPath.Prefix, StringComparison.Ordinal)) return null;

        const string sep = ".targets.";
        int sepIdx = path.IndexOf(sep, StringComparison.Ordinal);
        if (sepIdx <= RadarTargetPath.Prefix.Length) return null;

        int targetStart = sepIdx + sep.Length;
        if (targetStart >= path.Length) return null;

        int dot = path.IndexOf('.', targetStart);
        if (dot < 0)
        {
            // Spec shape: path stops at the target id; value carries
            // the whole target object (or null for delete).
            return new RadarTargetPath(path, sepIdx, targetStart, path.Length);
        }
        if (dot == targetStart || dot == path.Length - 1) return null;
        return new RadarTargetPath(path, sepIdx, targetStart, dot);
    }

    /// <summary>A parsed radar-target path as offsets into the path, so
    /// the parse allocates nothing.</summary>
    internal readonly record struct RadarTargetPath(string Path, int RadarEnd, int TargetStart, int TargetEnd)
    {
        public const string Prefix = "radars.";

        public ReadOnlySpan<char> RadarId => Path.AsSpan(Prefix.Length, RadarEnd - Prefix.Length);
        public ReadOnlySpan<char> TargetId => Path.AsSpan(TargetStart, TargetEnd - TargetStart);
        /// <summary>False for the spec shape (path ends at the target id).</summary>
        public bool HasField => TargetEnd < Path.Length;
        public ReadOnlySpan<char> Field => HasField ? Path.AsSpan(TargetEnd + 1) : default;

        /// <summary><c>radar.&lt;rid&gt;.&lt;tid&gt;</c>, the AIS-store context.</summary>
        public string BuildContext()
        {
            int radarLen = RadarEnd - Prefix.Length;
            int targetLen = TargetEnd - TargetStart;
            return string.Create(
                AisStore.RadarContextPrefix.Length + radarLen + 1 + targetLen, this,
                static (dst, p) =>
                {
                    AisStore.RadarContextPrefix.AsSpan().CopyTo(dst);
                    dst = dst[AisStore.RadarContextPrefix.Length..];
                    p.RadarId.CopyTo(dst);
                    dst = dst[p.RadarId.Length..];
                    dst[0] = '.';
                    p.TargetId.CopyTo(dst[1..]);
                });
        }
    }
}

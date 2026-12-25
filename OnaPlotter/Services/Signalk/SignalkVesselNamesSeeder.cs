using System.Text.Json;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// REST fetch of <c>/signalk/v1/api/vessels</c> and
/// <c>/signalk/v1/api/sar</c> (distress beacons), walking the
/// trees for every target the server knows about and feeding the
/// static-data leaves (name / mmsi / callsign / ship type / state / position)
/// into <see cref="AisStore"/> as if they had arrived on the delta
/// stream.
///
/// <para>For servers that do not send the values they already hold when a
/// client subscribes: a vessel whose name they know from before would
/// show as a bare MMSI.</para>
/// </summary>
public sealed class SignalkVesselNamesSeeder
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly AisStore _ais;
    private readonly ILogger<SignalkVesselNamesSeeder> _logger;

    public SignalkVesselNamesSeeder(
        HttpClient http,
        ISignalKBaseUrl baseUrl,
        AisStore ais,
        ILogger<SignalkVesselNamesSeeder> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _ais = ais;
        _logger = logger;
    }

    /// <summary>
    /// Walk both trees and apply each target's static leaves to
    /// <see cref="AisStore"/>. Best-effort: a failure (logged by
    /// <see cref="ResourceHttp"/>) leaves names to trickle in via live
    /// deltas instead. True when it named a target the store tracked
    /// without a name; null when a tree could not be read. One the server
    /// does not have (404: it heard no beacon) names nobody.
    /// </summary>
    public async Task<bool?> SeedAsync(CancellationToken ct)
    {
        try
        {
            // Side by side: a beacon must not wait for the names of a busy
            // harbour.
            var sar = SeedTreeAsync("sar", ct);
            var vessels = SeedTreeAsync("vessels", ct);
            await Task.WhenAll(sar, vessels);
            var (inSar, inVessels) = (await sar, await vessels);
            if (inSar == true || inVessels == true) return true;
            return inSar is null || inVessels is null ? null : false;
        }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary><see cref="SeedAsync"/> for one tree of the full model,
    /// <paramref name="root"/> being the first segment of its contexts;
    /// null when it could not be read.</summary>
    private async Task<bool?> SeedTreeAsync(string root, CancellationToken ct)
    {
        var url = _baseUrl.Combine("/signalk/v1/api/" + root);
        var result = await ResourceHttp.GetJsonAsync(_http, url, _logger, static json => json.Clone(), ct);
        if (result.StatusCode == 404) return false;
        if (!result.Success)
        {
            _logger.LogDebug("AIS tree {Url} failed: {Status} {Error}", url, result.StatusCode, result.Error);
            return null;
        }

        var tree = result.Value;
        if (tree.ValueKind != JsonValueKind.Object) return null;

        int seeded = 0;
        bool hasNamed = false;
        string prefix = root + ".";
        foreach (var vesselProp in tree.EnumerateObject())
        {
            if (ct.IsCancellationRequested) break;
            // Each property key is the short vessel id ("urn:mrn:imo:mmsi:...");
            // contexts on the delta stream have the root before it.
            string wireContext = vesselProp.Name.StartsWith(prefix, StringComparison.Ordinal)
                ? vesselProp.Name
                : prefix + vesselProp.Name;
            if (AisSart.TrackedContext(wireContext) is not { } context) continue;
            bool wasUnnamed = _ais.IsUnnamedAisVessel(context);
            if (!ApplyRestVesselTree(context, vesselProp.Value)) continue;
            seeded++;
            hasNamed |= wasUnnamed && !_ais.IsUnnamedAisVessel(context);
        }
        if (seeded > 0)
            _logger.LogInformation("Seeded static data for {Count} targets from the REST snapshot of {Root}", seeded, root);
        return hasNamed;
    }

    /// <summary>
    /// Walks the value tree for a single vessel and forwards the leaves
    /// <see cref="OnaPlotter.Models.AisVessel.Apply"/> understands, each with its own
    /// <c>timestamp</c> so the store ages it correctly: the snapshot holds
    /// whatever the server last heard, possibly hours ago, and must not
    /// read as a fresh fix. A vessel the store doesn't track yet is skipped
    /// when its newest leaf is past the AIS-remove window. Returns true if
    /// any leaf was applied so the caller can count "interesting" vessels.
    /// <code>
    /// { "name": { "value": "SALTY", "timestamp": "2025-01-01T11:58:00Z" },
    ///   "navigation": { "position": { "value": { "latitude": 47.1, "longitude": 8.5 },
    ///                                 "timestamp": "2025-01-01T11:59:30Z" } } }
    /// -> name @ 11:58:00, navigation.position @ 11:59:30 (server clock)
    /// </code>
    /// </summary>
    private bool ApplyRestVesselTree(string context, JsonElement vessel)
    {
        if (vessel.ValueKind != JsonValueKind.Object) return false;
        var leaves = new List<(string Path, JsonElement Value, DateTime? Timestamp)>(6);

        // SignalK wraps leaf values as { "value": ..., "timestamp": ... }
        // - so "name" might be under vessel.name.value or vessel.name
        // depending on the server. Try both shapes.
        CollectString(leaves, "name", vessel, "name");
        CollectString(leaves, "mmsi", vessel, "mmsi");
        if (vessel.TryGetProperty("communication", out var comm)
            && comm.ValueKind == JsonValueKind.Object)
        {
            CollectString(leaves, "communication.callsignVhf", comm, "callsignVhf");
        }
        if (vessel.TryGetProperty("design", out var design)
            && design.ValueKind == JsonValueKind.Object
            && design.TryGetProperty("aisShipType", out var typeWrap))
        {
            var typeVal = SignalkDraftSeeder.UnwrapValue(typeWrap);
            if (typeVal.ValueKind != JsonValueKind.Undefined && typeVal.ValueKind != JsonValueKind.Null)
                leaves.Add(("design.aisShipType", typeVal, LeafTimestamp(typeWrap)));
        }
        bool hasNavigation = vessel.TryGetProperty("navigation", out var nav) && nav.ValueKind == JsonValueKind.Object;
        // The server keeps the MMSI without a time, so of a beacon without
        // a position this alone tells that it was just heard.
        if (hasNavigation && nav.TryGetProperty("state", out var stateWrap) && LeafTimestamp(stateWrap) is not null)
            CollectString(leaves, SkPaths.Navigation.State, nav, "state");
        if (hasNavigation && nav.TryGetProperty("position", out var posWrap))
        {
            var posVal = SignalkDraftSeeder.UnwrapValue(posWrap);
            // A position without a timestamp has no knowable age; live
            // deltas deliver it if the target is still transmitting.
            if (posVal.ValueKind == JsonValueKind.Object && LeafTimestamp(posWrap) is { } posTs)
                leaves.Add((OnaPlotter.Utilities.SkPaths.Navigation.Position, posVal, posTs));
        }
        if (leaves.Count == 0) return false;

        DateTime? newest = null;
        foreach (var leaf in leaves)
        {
            if (leaf.Timestamp is { } ts && (newest is null || ts > newest)) newest = ts;
        }
        if (!_ais.ShouldSeed(context, newest)) return false;

        foreach (var leaf in leaves)
        {
            // An undated identity leaf still fills the name; MinValue keeps
            // it from counting as fresh AIS evidence.
            _ais.Apply(context, leaf.Path, leaf.Value, leaf.Timestamp ?? DateTime.MinValue, cached: true);
        }
        return true;
    }

    private static void CollectString(List<(string, JsonElement, DateTime?)> leaves,
        string path, JsonElement parent, string key)
    {
        if (!parent.TryGetProperty(key, out var wrap)) return;
        var val = SignalkDraftSeeder.UnwrapValue(wrap);
        if (val.ValueKind != JsonValueKind.String) return;
        leaves.Add((path, val, LeafTimestamp(wrap)));
    }

    /// <summary>The <c>timestamp</c> of a <c>{value, timestamp}</c> leaf
    /// envelope; null for a bare scalar or an unparsable stamp.</summary>
    private static DateTime? LeafTimestamp(JsonElement wrap) =>
        wrap.ValueKind == JsonValueKind.Object
        && wrap.TryGetProperty("timestamp", out var tsEl)
        && tsEl.ValueKind == JsonValueKind.String
        && OnaPlotter.Utilities.SignalkTimestamp.TryParseUtc(tsEl.GetString(), out var ts)
            ? ts
            : null;
}

using System.Runtime.CompilerServices;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Map;

/// <summary>
/// One AtoN as the chart draws it: symbol kind and side resolved through
/// <see cref="AtonTypeCatalog"/>, popup text pre-built. <see cref="Name"/> is
/// the mark's own name, without the MMSI or "AtoN" a nameless title falls
/// back to: what the chart labels it with (none when null).
/// </summary>
public sealed record AtonPayload(
    string Context,
    double Lat,
    double Lon,
    string Symbol,
    string Side,
    bool Virtual,
    string Title,
    string? Subtitle,
    string? Detail,
    string? Name = null);

/// <summary>
/// Builds the AtoN snapshot from <see cref="AtonStore"/> and pushes it
/// to <see cref="IAtonLayer"/>.
///
/// <para>Coalesced: <see cref="AtonStore.OnAtonsUpdated"/> fires per
/// delta, and a reconnect replays every AtoN, so pushing per event costs
/// O(N) per delta, O(N^2) per replay. The page calls
/// <see cref="MarkDirty"/> from the event and <see cref="PushIfDirty"/>
/// once per AIS tick, so a burst becomes one push.</para>
///
/// Lifecycle: instantiated by Map.razor once the chart exists;
/// <see cref="Push"/> once after init.
/// </summary>
public sealed class AtonLayerController
{
    private readonly IMapLayerSource _map;
    private readonly AtonStore _atonStore;
    private readonly ILogger<AtonLayerController> _logger;
    // One push per changed mark rebuilds the whole snapshot, so each mark
    // keeps its payload; weak, so it goes with the mark.
    private readonly ConditionalWeakTable<Aton, Built> _built = [];
    private bool _dirty;
    private int _lastPushedVersion = -1;

    public AtonLayerController(IMapLayerSource map, AtonStore atonStore, ILogger<AtonLayerController> logger)
    {
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _atonStore = atonStore ?? throw new ArgumentNullException(nameof(atonStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The store changed; the next <see cref="PushIfDirty"/>
    /// pushes. Cheap enough to call from every store event.</summary>
    public void MarkDirty() => _dirty = true;

    /// <summary>Pushes when something changed since the last push.</summary>
    public void PushIfDirty()
    {
        if (_dirty) Push();
    }

    /// <summary>
    /// Builds and pushes the current snapshot, unless the store version is
    /// the one already pushed. A failed push leaves the service dirty so
    /// the next tick retries.
    /// </summary>
    public void Push()
    {
        _dirty = false;
        // GetAtons may prune, which bumps the version: read it after.
        var atons = _atonStore.GetAtons();
        int version = _atonStore.Version;
        if (version == _lastPushedVersion) return;
        try
        {
            _map.Layers.Aton.SetAtons(BuildSnapshot(atons, _built));
            _lastPushedVersion = version;
        }
        catch (Exception ex)
        {
            // As for the AIS push: a mark the chart cannot take must not end
            // the tick, nor the page's start.
            _dirty = true;
            _logger.LogWarning(ex, "[aton] the marks were not drawn; the next tick sends them again");
        }
    }

    /// <param name="atons">The marks; those without a position are left out.</param>
    /// <param name="cache">The payloads of the last build, or null to build
    /// all anew.</param>
    internal static AtonPayload[] BuildSnapshot(
        IReadOnlyList<Aton> atons, ConditionalWeakTable<Aton, Built>? cache = null)
    {
        var result = new List<AtonPayload>(atons.Count);
        foreach (var a in atons)
        {
            if (a.Latitude is not double lat || a.Longitude is not double lon) continue;
            var key = new PayloadKey(lat, lon, a.Name, a.Mmsi, a.TypeId, a.TypeName, a.AisClass, a.Virtual);
            Built? built = null;
            if (cache?.TryGetValue(a, out built) != true || built!.Key != key)
            {
                built = new Built(key, BuildPayload(a, lat, lon));
                cache?.AddOrUpdate(a, built);
            }
            result.Add(built.Payload);
        }
        return result.ToArray();
    }

    /// <summary>What a payload is built from, its context aside.</summary>
    internal readonly record struct PayloadKey(
        double Lat, double Lon, string? Name, string? Mmsi,
        int? TypeId, string? TypeName, string? AisClass, bool? Virtual);

    internal sealed record Built(PayloadKey Key, AtonPayload Payload);

    private static AtonPayload BuildPayload(Aton a, double lat, double lon)
    {
        var info = AtonTypeCatalog.For(a);
        bool isBaseStation = info.Symbol == AtonTypeCatalog.AtonSymbol.BaseStation;
        // Prefer the AtoN's own virtual flag; fall back to the
        // catalog's "types 20-25 are virtual" hint for plugins that
        // omit it, so the mark still renders dashed. A base station is
        // always real.
        bool isVirtual = !isBaseStation && (a.Virtual ?? info.VirtualHint);
        return new AtonPayload(
            Context: a.Context,
            Lat: lat,
            Lon: lon,
            Symbol: info.Symbol.ToString(),
            Side: info.Side.ToString(),
            Virtual: isVirtual,
            Title: Title(a.Name, a.Mmsi, isVirtual),
            Subtitle: isBaseStation ? "AIS base station"
                : !string.IsNullOrEmpty(a.TypeName) ? a.TypeName
                : a.TypeId is int id ? $"Type {id}" : null,
            Detail: !string.IsNullOrEmpty(a.Name) && !string.IsNullOrEmpty(a.Mmsi)
                ? $"MMSI {a.Mmsi}" : null,
            Name: string.IsNullOrEmpty(a.Name) ? null : a.Name);
    }

    /// <summary>Popup title: name, else MMSI, else "AtoN"; virtual marks
    /// say so, since there is nothing in the water to look for.</summary>
    internal static string Title(string? name, string? mmsi, bool isVirtual)
    {
        string title = !string.IsNullOrEmpty(name) ? name
            : !string.IsNullOrEmpty(mmsi) ? mmsi
            : "AtoN";
        return isVirtual ? title + " (virtual)" : title;
    }
}

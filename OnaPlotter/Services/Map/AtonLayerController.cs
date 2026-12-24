using OnaPlotter.Models;
using OnaPlotter.Services.Js;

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
/// through <see cref="IMapAisJs"/> (AtoNs share the AIS surface
/// because the same marker pipeline renders them).
///
/// <para>Coalesced: <see cref="AtonStore.OnAtonsUpdated"/> fires per
/// delta, and a reconnect replays every AtoN, so pushing per event costs
/// O(N) per delta, O(N^2) per replay. The page calls
/// <see cref="MarkDirty"/> from the event and <see cref="PushIfDirtyAsync"/>
/// once per AIS tick, so a burst becomes one push.</para>
///
/// Lifecycle: instantiated by Map.razor once the chart's surfaces
/// exist; <see cref="PushAsync"/> once after init;
/// <see cref="ResetAsync"/> when the chart engine lost its state.
/// </summary>
public sealed class AtonLayerController
{
    private readonly IMapAisJs _aisJs;
    private readonly AtonStore _atonStore;
    private readonly ILogger<AtonLayerController> _logger;
    private bool _dirty;
    private int _lastPushedVersion = -1;

    public AtonLayerController(IMapAisJs aisJs, AtonStore atonStore, ILogger<AtonLayerController> logger)
    {
        _aisJs = aisJs ?? throw new ArgumentNullException(nameof(aisJs));
        _atonStore = atonStore ?? throw new ArgumentNullException(nameof(atonStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The store changed; the next <see cref="PushIfDirtyAsync"/>
    /// pushes. Cheap enough to call from every store event.</summary>
    public void MarkDirty() => _dirty = true;

    /// <summary>Pushes when something changed since the last push.</summary>
    public Task PushIfDirtyAsync() => _dirty ? PushAsync() : Task.CompletedTask;

    /// <summary>
    /// The renderer lost what it drew: pushes the current snapshot even
    /// though the store version is the one already pushed. The store is
    /// the record of what is drawn, so nothing extra is retained; the
    /// snapshot is the only allocation. Idempotent. The layer's visibility
    /// flag is the page's (<see cref="IMapAisJs.SetAtonsVisibleAsync"/>
    /// from Settings) and is re-pushed by the page.
    /// </summary>
    public Task ResetAsync()
    {
        _lastPushedVersion = -1;
        return PushAsync();
    }

    /// <summary>
    /// Builds and pushes the current snapshot, unless the store version is
    /// the one already pushed. A failed push leaves the service dirty so
    /// the next tick retries.
    /// </summary>
    public async Task PushAsync()
    {
        _dirty = false;
        // GetAtons may prune, which bumps the version: read it after.
        var atons = _atonStore.GetAtons();
        int version = _atonStore.Version;
        if (version == _lastPushedVersion) return;
        try
        {
            await _aisJs.SetAtonsAsync(BuildSnapshot(atons));
            _lastPushedVersion = version;
        }
        catch (Microsoft.JSInterop.JSException ex)
        {
            _dirty = true;
            _logger.LogWarning(ex, "[aton] the marks were not drawn; the next tick sends them again");
        }
    }

    internal static AtonPayload[] BuildSnapshot(IReadOnlyList<Aton> atons)
    {
        var result = new List<AtonPayload>(atons.Count);
        foreach (var a in atons)
        {
            if (a.Latitude is not double lat || a.Longitude is not double lon) continue;
            var info = AtonTypeCatalog.Lookup(a.TypeId);
            // Prefer the AtoN's own virtual flag; fall back to the
            // catalog's "types 20-25 are virtual" hint for plugins that
            // omit it, so the mark still renders dashed.
            bool isVirtual = a.Virtual ?? info.VirtualHint;
            result.Add(new AtonPayload(
                Context: a.Context,
                Lat: lat,
                Lon: lon,
                Symbol: info.Symbol.ToString(),
                Side: info.Side.ToString(),
                Virtual: isVirtual,
                Title: Title(a.Name, a.Mmsi, isVirtual),
                Subtitle: !string.IsNullOrEmpty(a.TypeName) ? a.TypeName
                    : a.TypeId is int id ? $"Type {id}" : null,
                Detail: !string.IsNullOrEmpty(a.Name) && !string.IsNullOrEmpty(a.Mmsi)
                    ? $"MMSI {a.Mmsi}" : null,
                Name: string.IsNullOrEmpty(a.Name) ? null : a.Name));
        }
        return result.ToArray();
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

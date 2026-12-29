using System.Runtime.CompilerServices;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// One AtoN as the chart draws it: symbol kind and side resolved through
/// <see cref="AtonTypeCatalog"/>, popup text pre-built. <see cref="Name"/> is
/// what the chart labels it with (none when null): the mark's own name,
/// without the MMSI or "AtoN" a nameless title falls back to, and that it is off
/// its position. <see cref="RegionB"/> has the lateral marks in the colours of
/// IALA Region B (<see cref="IalaRegion"/>).
/// </summary>
public sealed record AtonPayload(
    string Context,
    double Lat,
    double Lon,
    AtonTypeCatalog.AtonSymbol Symbol,
    AtonTypeCatalog.AtonSide Side,
    bool Virtual,
    string Title,
    string? Subtitle,
    string? Detail,
    string? Name = null,
    bool RegionB = false);

/// <summary>
/// Pushes the AtoN snapshot of <see cref="AtonStore"/> to
/// <see cref="IAtonLayer"/> when the store's version tells that it changed.
/// The page calls <see cref="Push"/> once per AIS tick, so the burst of a
/// reconnect, which replays every AtoN, is one push.
/// </summary>
public sealed class AtonLayerController
{
    private readonly IMapLayerSource _map;
    private readonly AtonStore _atonStore;
    private readonly ILogger<AtonLayerController> _logger;
    // One push per changed mark rebuilds the whole snapshot, so each mark
    // keeps its payload; weak, so it goes with the mark.
    private readonly ConditionalWeakTable<Aton, Built> _built = [];
    private int _lastPushedVersion = -1;

    public AtonLayerController(IMapLayerSource map, AtonStore atonStore, ILogger<AtonLayerController> logger)
    {
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _atonStore = atonStore ?? throw new ArgumentNullException(nameof(atonStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Builds and pushes the current snapshot, unless the store version is
    /// the one already pushed. The next call tries a failed push again.
    /// </summary>
    public void Push()
    {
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
            var key = new PayloadKey(lat, lon, a.Name, a.Mmsi, a.TypeId, a.TypeName, a.AisClass, a.Virtual, a.OffPosition);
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
        int? TypeId, string? TypeName, string? AisClass, bool? Virtual, bool? OffPosition);

    internal sealed record Built(PayloadKey Key, AtonPayload Payload);

    private static AtonPayload BuildPayload(Aton a, double lat, double lon)
    {
        var info = AtonTypeCatalog.For(a);
        bool isBaseStation = info.Symbol == AtonTypeCatalog.AtonSymbol.BaseStation;
        // A base station is always real.
        bool isVirtual = !isBaseStation && a.Virtual == true;
        bool offPosition = !isBaseStation && a.OffPosition == true && !AtonTypeCatalog.IsFixed(a.TypeId);
        return new AtonPayload(
            Context: a.Context,
            Lat: lat,
            Lon: lon,
            Symbol: info.Symbol,
            Side: info.Side,
            Virtual: isVirtual,
            Title: Title(a.Name, a.Mmsi, isVirtual, offPosition),
            Subtitle: isBaseStation ? "AIS base station"
                : !string.IsNullOrEmpty(a.TypeName) ? a.TypeName
                : a.TypeId is int id ? $"Type {id}" : null,
            Detail: !string.IsNullOrEmpty(a.Name) && !string.IsNullOrEmpty(a.Mmsi)
                ? $"MMSI {a.Mmsi}" : null,
            Name: Label(a.Name, offPosition),
            RegionB: IalaRegion.IsB(lat, lon));
    }

    /// <summary>Popup title: name, else MMSI, else "AtoN"; virtual marks
    /// say so, since there is nothing in the water to look for, and so does one
    /// that is off its position.</summary>
    internal static string Title(string? name, string? mmsi, bool isVirtual, bool offPosition)
    {
        string title = !string.IsNullOrEmpty(name) ? name
            : !string.IsNullOrEmpty(mmsi) ? mmsi
            : "AtoN";
        if (isVirtual) title += " (virtual)";
        return offPosition ? $"{title} ({OffPosition})" : title;
    }

    // The warning stands beside the mark without a tap, also when it has no name.
    private static string? Label(string? name, bool offPosition) =>
        string.IsNullOrEmpty(name) ? (offPosition ? OffPosition : null)
        : offPosition ? $"{name} ({OffPosition})" : name;

    private const string OffPosition = "OFF POSITION";
}

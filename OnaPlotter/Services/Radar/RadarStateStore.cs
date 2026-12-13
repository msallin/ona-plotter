using OnaPlotter.Models;

namespace OnaPlotter.Services.Radar;

/// <summary>One radar's live state as the Signal K stream last reported
/// it. <see cref="UpdatedUtc"/> is the client-clock instant of the last
/// power or range value for this radar.</summary>
public sealed record RadarLiveEntry(string? Status, int? Range, DateTime UpdatedUtc);

/// <summary>
/// The radar status and range learnt from the <c>radars.*.controls.power</c>
/// and <c>radars.*.controls.range</c> stream values (the mayara plugin
/// relays them onto the host server's v1 stream). The only place
/// stream-derived radar state lives; <see cref="RadarOverlayManager"/>
/// merges it into the radar list it publishes and uses
/// <see cref="IsLive"/> to decide whether REST polling is needed.
/// <para>Written by the delta dispatcher, read by the manager; both run
/// on the Blazor WASM synchronization context, so no locking.
/// <see cref="Entries"/> is replaced on every mutation so a reader
/// holding the previous dictionary never sees it change.</para>
/// </summary>
public sealed class RadarStateStore
{
    private readonly TimeProvider _time;
    private Dictionary<string, RadarLiveEntry> _entries = new(StringComparer.Ordinal);

    public RadarStateStore(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>Live state per radar id. Entries are never pruned: a
    /// radar that disappears keeps a few bytes here until reload.</summary>
    public IReadOnlyDictionary<string, RadarLiveEntry> Entries => _entries;

    /// <summary>Client-clock instant of the last radar power or range
    /// value from the stream, for any radar; null before the first.</summary>
    public DateTime? LastUpdateUtc { get; private set; }

    /// <summary>Raised when a radar's status or range changes (not on a
    /// repeat of the same value).</summary>
    public event Action? OnChanged;

    /// <summary>Records a raw <c>power</c> value. A value outside the
    /// power enum still proves the stream is alive but changes no
    /// status.</summary>
    public void ApplyPower(string radarId, int power)
    {
        var now = Touch();
        if (RadarStatus.FromPower(power) is not string status) return;
        _entries.TryGetValue(radarId, out var prev);
        Store(radarId, new RadarLiveEntry(status, prev?.Range, now), changed: prev?.Status != status);
    }

    /// <summary>Records the <c>range</c> control's value in metres.</summary>
    public void ApplyRange(string radarId, int metres)
    {
        var now = Touch();
        _entries.TryGetValue(radarId, out var prev);
        Store(radarId, new RadarLiveEntry(prev?.Status, metres, now), changed: prev?.Range != metres);
    }

    /// <summary>True when any radar value arrived within
    /// <paramref name="window"/> of now.</summary>
    public bool IsLive(TimeSpan window) =>
        LastUpdateUtc is DateTime last && UtcNow() - last <= window;

    private DateTime Touch()
    {
        var now = UtcNow();
        LastUpdateUtc = now;
        return now;
    }

    private void Store(string radarId, RadarLiveEntry entry, bool changed)
    {
        _entries = new Dictionary<string, RadarLiveEntry>(_entries, StringComparer.Ordinal)
        {
            [radarId] = entry,
        };
        if (changed) OnChanged?.Invoke();
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}

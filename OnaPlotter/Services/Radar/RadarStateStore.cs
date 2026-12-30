using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Radar;

/// <summary>One radar's live state as the Signal K stream last reported
/// it. Each field carries its own client-clock instant
/// (<see cref="StatusUtc"/>, <see cref="RangeUtc"/>, ...): the update's Signal K
/// timestamp mapped onto the client clock, or the arrival time when the
/// update carried none. Null together with its value.</summary>
public sealed record RadarLiveEntry(string? Status, DateTime? StatusUtc, int? Range, DateTime? RangeUtc,
    double? AntennaForward = null, DateTime? AntennaForwardUtc = null,
    double? AntennaStarboard = null, DateTime? AntennaStarboardUtc = null)
{
    /// <summary>Nothing reported yet.</summary>
    public static readonly RadarLiveEntry Unknown = new(null, null, null, null);
}

/// <summary>
/// The radar status, range and antenna offset learnt from the
/// <c>radars.*.controls.power</c>, <c>range</c>, <c>antennaForward</c> and
/// <c>antennaStarboard</c> stream values (the mayara plugin
/// relays them onto the host server's v1 stream). The only place
/// stream-derived radar state lives; <see cref="RadarOverlayManager"/>
/// merges it into the radar list it publishes.
/// <para><b>Timestamps.</b> mayara publishes a control only when its
/// value changes and leaves the update's timestamp empty, so
/// signalk-server stamps it on receipt and caches that stamp. On every
/// (re)subscribe the server replays its cached values with those
/// original stamps, so a replayed value keeps its age instead of looking
/// fresh. A value older than the field's current stamp is ignored.</para>
/// <para><b>Coverage.</b> A radar is covered (<see cref="Covers"/>) once a
/// power or range value for it arrived on the current stream connection: the
/// server holds relayed state for it, and every later change reaches the
/// subscription, so an old value of a covered radar is still current.
/// <see cref="ResetCoverage"/> forgets this when the connection drops; the
/// server's replay on resubscribe restores it.</para>
/// <para>Written by the delta dispatcher, read by the manager; both run
/// on the Blazor WASM synchronization context, so no locking.
/// <see cref="Entries"/> is replaced on every mutation so a reader
/// holding the previous dictionary (or a previous entry) never sees it
/// change.</para>
/// </summary>
public sealed class RadarStateStore
{
    private readonly TimeProvider _time;
    private Dictionary<string, RadarLiveEntry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _covered = new(StringComparer.Ordinal);

    /// <param name="baseUrl">The server the values are of. Watched for the
    /// store's lifetime, the app's: the address can change before anything
    /// reads them.</param>
    public RadarStateStore(TimeProvider time, ISignalKBaseUrl baseUrl)
    {
        _time = time;
        baseUrl.OnBaseUrlChanged += Clear;
    }

    /// <summary>Live state per radar id. A radar the list drops is forgotten
    /// (<see cref="Forget"/>), unless the stream has a newer value.</summary>
    public IReadOnlyDictionary<string, RadarLiveEntry> Entries => _entries;

    /// <summary>Raised when one of a radar's fields changes, or the same
    /// value arrives with a newer timestamp (it may now outrank a REST
    /// read). Not raised for a replay of a value already held.</summary>
    public event Action? OnChanged;

    /// <summary>Test hook: how many handlers listen to
    /// <see cref="OnChanged"/>.</summary>
    internal int ChangeSubscriberCount => OnChanged?.GetInvocationList().Length ?? 0;

    /// <summary>True when a power or range value for
    /// <paramref name="radarId"/> arrived since the last
    /// <see cref="ResetCoverage"/>.</summary>
    public bool Covers(string radarId) => _covered.Contains(radarId);

    /// <summary>The stream connection dropped: no radar is covered until
    /// the next connection replays its values.</summary>
    public void ResetCoverage()
    {
        _covered.Clear();
        Losses++;
    }

    /// <summary>How often the stream connection dropped. What was read at a
    /// lower count may have changed unseen since.</summary>
    public int Losses { get; private set; }

    /// <summary>The radar is gone from the server: one of the same id later
    /// may be another.</summary>
    public void Forget(string radarId)
    {
        _covered.Remove(radarId);
        if (!_entries.ContainsKey(radarId)) return;
        _entries = new Dictionary<string, RadarLiveEntry>(_entries, StringComparer.Ordinal);
        _entries.Remove(radarId);
    }

    // Another server has other radars, also where the ids are the same.
    private void Clear()
    {
        _covered.Clear();
        _entries = new Dictionary<string, RadarLiveEntry>(StringComparer.Ordinal);
    }

    /// <summary>Records a raw <c>power</c> value observed at
    /// <paramref name="observedUtc"/> (client clock; null = now). A value
    /// outside the power enum still covers the radar but changes no
    /// status.</summary>
    public void ApplyPower(string radarId, int power, DateTime? observedUtc = null)
    {
        _covered.Add(radarId);
        if (RadarStatus.FromPower(power) is not string status) return;
        Record(radarId, observedUtc, e => e.StatusUtc, (e, at) => e with { Status = status, StatusUtc = at });
    }

    /// <summary>Records the <c>range</c> control's value in metres,
    /// observed at <paramref name="observedUtc"/> (client clock; null =
    /// now).</summary>
    public void ApplyRange(string radarId, int metres, DateTime? observedUtc = null)
    {
        _covered.Add(radarId);
        Record(radarId, observedUtc, e => e.RangeUtc, (e, at) => e with { Range = metres, RangeUtc = at });
    }

    /// <summary>Records the <c>antennaForward</c> control's value: metres
    /// the antenna sits forward of the GPS, observed at
    /// <paramref name="observedUtc"/> (client clock; null = now). It covers
    /// no radar: it says nothing of whether that transmits.</summary>
    public void ApplyAntennaForward(string radarId, double metres, DateTime? observedUtc = null) =>
        Record(radarId, observedUtc, e => e.AntennaForwardUtc,
            (e, at) => e with { AntennaForward = metres, AntennaForwardUtc = at });

    /// <summary>Records the <c>antennaStarboard</c> control's value, as
    /// <see cref="ApplyAntennaForward"/>.</summary>
    public void ApplyAntennaStarboard(string radarId, double metres, DateTime? observedUtc = null) =>
        Record(radarId, observedUtc, e => e.AntennaStarboardUtc,
            (e, at) => e with { AntennaStarboard = metres, AntennaStarboardUtc = at });

    // One field's value: `set` puts it and its instant into the entry,
    // `heldAt` reads the instant of the one held. Neither an older value nor
    // a replay of the held one is news.
    private void Record(string radarId, DateTime? observedUtc, Func<RadarLiveEntry, DateTime?> heldAt,
                        Func<RadarLiveEntry, DateTime, RadarLiveEntry> set)
    {
        var at = observedUtc ?? UtcNow();
        var prev = _entries.GetValueOrDefault(radarId, RadarLiveEntry.Unknown);
        var next = set(prev, at);
        if (heldAt(prev) is DateTime held && (at < held || next == prev)) return;
        Store(radarId, next);
    }

    private void Store(string radarId, RadarLiveEntry entry)
    {
        _entries = new Dictionary<string, RadarLiveEntry>(_entries, StringComparer.Ordinal)
        {
            [radarId] = entry,
        };
        OnChanged?.Invoke();
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}

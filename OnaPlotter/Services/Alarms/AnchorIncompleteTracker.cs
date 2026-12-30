using System.Text.Json;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.Startup;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Remembers since when the anchor has been dropped without an alarm
/// radius (<c>NavigationData.AnchorIncomplete</c>), for the ANCHOR NOT
/// ARMED alarm.
///
/// <para>The stamp is the moment this plotter first saw the state for
/// the current pin. It is persisted per pin (<see cref="StorageKey"/>)
/// so a reload mid-gap keeps counting: reloading at minute 4 of a 5 min
/// window still fires at minute 5, not minute 9. A stored stamp is only
/// adopted for the same pin (<see cref="AnchorIdentity.IsSamePin"/>), when
/// it is older than the live one (one in the future is not: the clock moved
/// back) and at most <see cref="MaxAdoptedAge"/> old. Only its age at the
/// read comes from the wall clock alone; from then on a clock that is set
/// back delays nothing (<see cref="ClockMoment"/>). The record is also
/// dropped once settled data shows no anchor at all (the gap ended while
/// this plotter was closed). Each plotter keeps its own clock; the plugin's own Incomplete
/// Anchor Alarm is the cross-device backstop.</para>
///
/// <para>A singleton observing <see cref="ISignalkClient.OnDataChanged"/>
/// itself, not the rule: the alarm manager does not ask a disabled rule,
/// and switching the rule back on must not restart the clock.
/// Persistence failures are logged and tolerated (the stamp then lives
/// for this session only).</para>
/// </summary>
public sealed class AnchorIncompleteTracker
{
    internal const string StorageKey = "anchor.incompleteSince.v1";

    /// <summary>Oldest stored stamp a reload may adopt. Adoption exists for
    /// a reload inside one gap (minutes). The window tops out at 60 min and
    /// escalates to Danger at twice that, so a stamp older than 120 min is
    /// almost surely from a gap this plotter never saw end (app closed,
    /// anchor raised elsewhere) and would fire a false Danger the moment a
    /// new pin lands on the same spot; a fresh stamp still alarms within
    /// the window. Also bounds a clock that jumped forward.</summary>
    internal static readonly TimeSpan MaxAdoptedAge = TimeSpan.FromMinutes(120);

    /// <summary>How long after the socket connects the self data counts as
    /// settled: the server's initial replay has landed, so "own position
    /// but no anchor" means there is no anchor, not "not here yet".
    /// Measured from socket open, so long enough for a slow Pi, or an iPad
    /// that resumes: a late pin replay must not drop the stored stamp and
    /// restart the not-armed clock.</summary>
    internal static readonly TimeSpan SettleAfterConnect = TimeSpan.FromSeconds(25);

    private readonly ISignalkClient _client;
    private readonly IKeyValueStore _kv;
    private readonly TimeProvider _time;
    private readonly ILogger<AnchorIncompleteTracker> _logger;

    // The pin without a radius that is there now, since when.
    private Sighting? _gap;
    // The record as read, or as last written here, and its exact text: the
    // only one this tracker may remove. Same-origin tabs share the key, so
    // another tab's newer drop must survive this tab ending an older gap.
    private Sighting? _stored;
    private string? _storedJson;
    // Until the stored record has been read, nothing is written: a write
    // before the read would replace the earlier stamp with "now".
    private bool _loaded;
    // When the socket last connected; null while disconnected. On the running
    // clock alone: no replay lands while the device sleeps.
    private long? _connectedAt;

    public AnchorIncompleteTracker(ISignalkClient client, IKeyValueStore kv, TimeProvider time,
        ILogger<AnchorIncompleteTracker> logger)
    {
        _client = client;
        _kv = kv;
        _time = time;
        _logger = logger;
        _client.OnDataChanged += Observe;
        _client.OnConnectionChanged += OnConnectionChanged;
        OnConnectionChanged();
        Loaded = LoadAsync();
    }

    /// <summary>Completes once the persisted stamp has been read (or the
    /// read failed). Tests await it; production never needs to.</summary>
    internal Task Loaded { get; }

    /// <summary>How long ago this plotter first saw the current pin without
    /// a radius; null while the anchor is armed or not dropped.</summary>
    public TimeSpan? IncompleteFor => _gap?.AgeAt(ClockMoment.Now(_time), _time);

    private void OnConnectionChanged() =>
        _connectedAt = _client.IsConnected ? _time.GetTimestamp() : null;

    /// <summary>Reconciles with the client's current data. Runs on every
    /// data change; the alarm rule also calls it before reading, so the
    /// rule never pairs a fresh pin with the previous pin's stamp when
    /// the evaluation driver happens to see a delta first.</summary>
    public void Observe()
    {
        var data = _client.Data;
        // An armed anchor ends any gap, a stored one too. "No anchor data
        // yet" right after start must NOT: the pin may still be on its way.
        if (data.AnchorIncomplete) Track(data.AnchorLatitude!.Value, data.AnchorLongitude!.Value);
        else if (_gap is not null || data.AnchorActive || IsSettledWithoutAnchor) End();
    }

    /// <summary>While there is no anchor: whether that is known, not only not
    /// told yet.</summary>
    private bool IsSettledWithoutAnchor => _client.Data.Position is not null
        && _connectedAt is { } connected
        && _time.GetElapsedTime(connected) >= SettleAfterConnect;

    private void Track(double lat, double lon)
    {
        var now = ClockMoment.Now(_time);
        if (_gap is not { } gap || !gap.Record.IsAt(lat, lon))
            _gap = gap = new Sighting(new AnchorIncompleteRecord(lat, lon, now.Utc.UtcDateTime), now, TimeSpan.Zero);
        if (!_loaded) return;
        // The same drop, seen before a reload.
        if (_stored is { } seen && seen.Record.IsAt(lat, lon)
            && seen.AgeAt(now, _time) is var age && age > gap.AgeAt(now, _time) && age <= MaxAdoptedAge)
            _gap = gap = seen with { Record = gap.Record with { SinceUtc = seen.Record.SinceUtc } };
        if (gap.Record == _stored?.Record) return;
        _stored = gap;
        string json = _storedJson = JsonSerializer.Serialize(gap.Record, OnaJsonContext.Default.AnchorIncompleteRecord);
        BackgroundKick.Run(() => _kv.SetAsync(StorageKey, json), _logger, "Store anchor-not-armed stamp");
    }

    /// <summary>Forgets the gap here and in the store, there only while the
    /// record is still the one this tracker knows, in one store call: another
    /// tab may have written a newer drop under the same key.</summary>
    private void End()
    {
        string? known = _storedJson;
        _gap = _stored = null;
        _storedJson = null;
        if (known is not null)
            BackgroundKick.Run(() => _kv.ReplaceIfEqualsAsync(StorageKey, known, null), _logger, "Clear anchor-not-armed stamp");
    }

    private async Task LoadAsync()
    {
        AnchorIncompleteRecord? rec = null;
        string? json = null;
        try
        {
            json = await _kv.GetAsync(StorageKey).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(json))
                rec = JsonSerializer.Deserialize(json, OnaJsonContext.Default.AnchorIncompleteRecord);
        }
        catch (JsonException ex)
        {
            // Corrupt or old-shape record: start clean, the next edge rewrites it.
            _logger.LogWarning(ex, "Ignoring unreadable anchor-not-armed stamp in {Key}", StorageKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reading the anchor-not-armed stamp from {Key} failed", StorageKey);
        }
        var now = ClockMoment.Now(_time);
        _stored = rec is null ? null : new Sighting(rec, now, now.Utc.UtcDateTime - rec.SinceUtc);
        _storedJson = rec is null ? null : json;
        _loaded = true;
        // Reconcile against whatever data arrived while the read ran
        // (adopts the stored stamp, or persists the live one).
        Observe();
    }

    /// <summary>A record with its age at one moment, so that it ages on both
    /// clocks from then on.</summary>
    private readonly record struct Sighting(AnchorIncompleteRecord Record, ClockMoment At, TimeSpan AgeThen)
    {
        public TimeSpan AgeAt(ClockMoment now, TimeProvider time) => AgeThen + now.Since(At, time);
    }
}

/// <summary>Persisted first sighting of an anchor pin without an alarm
/// radius. Example: <c>{"Latitude":54.1,"Longitude":11.2,"SinceUtc":"2026-12-20T18:04:00Z"}</c>.</summary>
public sealed record AnchorIncompleteRecord(double Latitude, double Longitude, DateTime SinceUtc)
{
    public bool IsAt(double lat, double lon) => AnchorIdentity.IsSamePin(Latitude, Longitude, lat, lon);
}

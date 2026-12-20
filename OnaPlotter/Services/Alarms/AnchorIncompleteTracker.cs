using System.Text.Json;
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
/// adopted for the same pin (within <see cref="SamePinMeters"/>), when
/// it is earlier than the live one, not in the future (clock moved
/// back) and at most <see cref="MaxAdoptedAge"/> old. The record is also
/// dropped once settled data shows no anchor at all (the gap ended while
/// this plotter was closed). Each plotter keeps its own clock; the plugin's own Incomplete
/// Anchor Alarm is the cross-device backstop.</para>
///
/// <para>A singleton observing <see cref="ISignalkClient.OnDataChanged"/>
/// itself, not the rule: the alarm manager skips a disabled rule's
/// Check, and switching the rule back on must not restart the clock.
/// Persistence failures are logged and tolerated (the stamp then lives
/// for this session only).</para>
/// </summary>
public sealed class AnchorIncompleteTracker
{
    internal const string StorageKey = "anchor.incompleteSince.v1";

    /// <summary>Two pins closer than this are the same drop (GPS jitter);
    /// farther apart is a new drop with a fresh clock.</summary>
    internal const double SamePinMeters = 1.0;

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
    /// Measured from socket open, before the subscribe frames and the
    /// SelfSlow tier's replay, so it spans two slow periods plus margin:
    /// on a slow Pi or an iPad resume a late pin replay must not drop the
    /// stored stamp and restart the not-armed clock.</summary>
    internal static readonly TimeSpan SettleAfterConnect =
        TimeSpan.FromMilliseconds(2 * SignalkClient.SlowSubscriptionPeriodMs + 5_000);

    private readonly ISignalkClient _client;
    private readonly IKeyValueStore _kv;
    private readonly TimeProvider _time;
    private readonly ILogger<AnchorIncompleteTracker> _logger;
    private readonly object _lock = new();

    private (double Lat, double Lon)? _pin;
    private DateTime? _since;
    // Loaded record waiting to be matched against the first pin seen.
    private AnchorIncompleteRecord? _stored;
    // Until the stored record has been read, nothing is written: a write
    // before the read would replace the earlier stamp with "now".
    private bool _loaded;
    // A stamp was taken while the read was pending and not written yet.
    private bool _unsaved;
    // The record this tracker last wrote (or adopted): the only one it may
    // remove. Same-origin tabs share the key, so another tab's newer drop
    // must survive this tab ending an older gap.
    private AnchorIncompleteRecord? _persisted;
    // When the socket last connected; null while disconnected.
    private DateTime? _connectedSinceUtc;

    public AnchorIncompleteTracker(ISignalkClient client, IKeyValueStore kv, TimeProvider time,
        ILogger<AnchorIncompleteTracker> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _kv = kv ?? throw new ArgumentNullException(nameof(kv));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _client.OnDataChanged += Observe;
        _client.OnConnectionChanged += OnConnectionChanged;
        OnConnectionChanged();
        Loaded = LoadAsync();
    }

    /// <summary>Completes once the persisted stamp has been read (or the
    /// read failed). Tests await it; production never needs to.</summary>
    internal Task Loaded { get; }

    /// <summary>When this plotter first saw the current pin without a
    /// radius; null while the anchor is armed or not dropped.</summary>
    public DateTime? IncompleteSinceUtc
    {
        get { lock (_lock) return _since; }
    }

    /// <summary>Reconciles with the client's current data. Runs on every
    /// data change; the alarm rule also calls it before reading, so the
    /// rule never pairs a fresh pin with the previous pin's stamp when
    /// the evaluation driver happens to see a delta first.</summary>
    private void OnConnectionChanged()
    {
        lock (_lock)
            _connectedSinceUtc = _client.IsConnected ? _time.GetUtcNow().UtcDateTime : null;
    }

    public void Observe()
    {
        var data = _client.Data;
        bool ownFix = data.Latitude is not null && data.Longitude is not null;
        bool incomplete = data.AnchorIncomplete;
        double? lat = data.AnchorLatitude;
        double? lon = data.AnchorLongitude;
        bool armed = data.AnchorActive && !incomplete;
        AnchorIncompleteRecord? write = null;
        AnchorIncompleteRecord? remove = null;

        lock (_lock)
        {
            if (!incomplete || lat is not double pinLat || lon is not double pinLon)
            {
                // The gap ended (radius set or anchor raised) if we were
                // tracking it. An armed anchor also ends any stored gap.
                // "No anchor data yet" right after start must NOT drop
                // the stored stamp: the pin may still be on its way. Once
                // the data has settled with no anchor at all, the stored
                // gap is over.
                bool settledWithoutAnchor = !data.AnchorActive && ownFix
                    && _connectedSinceUtc is DateTime connected
                    && _time.GetUtcNow().UtcDateTime - connected >= SettleAfterConnect;
                if (_pin is not null || (_stored is not null && (armed || settledWithoutAnchor)))
                {
                    remove = _pin is not null ? _persisted : _stored;
                    _pin = null;
                    _since = null;
                    _stored = null;
                    _persisted = null;
                    _unsaved = false;
                }
            }
            else
            {
                var now = _time.GetUtcNow().UtcDateTime;
                if (_pin is not { } pin || !SamePin(pin.Lat, pin.Lon, pinLat, pinLon))
                {
                    _pin = (pinLat, pinLon);
                    _since = now;
                    write = new AnchorIncompleteRecord(pinLat, pinLon, now);
                }
                if (_loaded && _stored is { } rec)
                {
                    _stored = null;
                    if (SamePin(rec.Latitude, rec.Longitude, pinLat, pinLon)
                        && rec.SinceUtc < _since && rec.SinceUtc <= now
                        && now - rec.SinceUtc <= MaxAdoptedAge)
                    {
                        _since = rec.SinceUtc;
                    }
                    write = new AnchorIncompleteRecord(pinLat, pinLon, _since!.Value);
                }
                if (!_loaded)
                {
                    // Hold the write until the stored record has been read;
                    // remember that the live stamp still needs saving.
                    if (write is not null) _unsaved = true;
                    write = null;
                }
                else if (write is null && _unsaved)
                {
                    write = new AnchorIncompleteRecord(pinLat, pinLon, _since!.Value);
                }
                if (write is not null)
                {
                    _unsaved = false;
                    _persisted = write;
                }
            }
        }

        if (remove is { } r) BackgroundKick.Run(() => RemoveIfStillAsync(r), _logger, "Clear anchor-not-armed stamp");
        else if (write is { } w) Persist(w);
    }

    /// <summary>Removes the stored record only while it is still
    /// <paramref name="expected"/>: another tab may have written a newer
    /// drop under the same key since.</summary>
    private async Task RemoveIfStillAsync(AnchorIncompleteRecord expected)
    {
        var json = await _kv.GetAsync(StorageKey).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json)) return;
        AnchorIncompleteRecord? current;
        try
        {
            current = JsonSerializer.Deserialize(json, OnaPlotter.Services.Json.OnaJsonContext.Default.AnchorIncompleteRecord);
        }
        catch (JsonException)
        {
            // Unreadable: not ours to judge; the next drop overwrites it and
            // a load ignores it.
            return;
        }
        if (current == expected) await _kv.RemoveAsync(StorageKey).ConfigureAwait(false);
    }

    private async Task LoadAsync()
    {
        AnchorIncompleteRecord? rec = null;
        try
        {
            var json = await _kv.GetAsync(StorageKey).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(json))
                rec = JsonSerializer.Deserialize(json, OnaPlotter.Services.Json.OnaJsonContext.Default.AnchorIncompleteRecord);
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
        lock (_lock)
        {
            _stored = rec;
            _loaded = true;
        }
        // Reconcile against whatever data arrived while the read ran
        // (adopts the stored stamp, or persists the live one).
        Observe();
    }

    private void Persist(AnchorIncompleteRecord record)
    {
        var json = JsonSerializer.Serialize(record, OnaPlotter.Services.Json.OnaJsonContext.Default.AnchorIncompleteRecord);
        BackgroundKick.Run(() => _kv.SetAsync(StorageKey, json), _logger, "Store anchor-not-armed stamp");
    }

    private static bool SamePin(double lat1, double lon1, double lat2, double lon2) =>
        GeoMath.HaversineMeters(lat1, lon1, lat2, lon2) <= SamePinMeters;
}

/// <summary>Persisted first sighting of an anchor pin without an alarm
/// radius. Example: <c>{"Latitude":54.1,"Longitude":11.2,"SinceUtc":"2026-12-20T18:04:00Z"}</c>.</summary>
public sealed record AnchorIncompleteRecord(double Latitude, double Longitude, DateTime SinceUtc);

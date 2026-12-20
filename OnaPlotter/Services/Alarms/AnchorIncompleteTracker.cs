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
/// it is earlier than the live one and not in the future (clock moved
/// back). Each plotter keeps its own clock; the plugin's own Incomplete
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

    public AnchorIncompleteTracker(ISignalkClient client, IKeyValueStore kv, TimeProvider time,
        ILogger<AnchorIncompleteTracker> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _kv = kv ?? throw new ArgumentNullException(nameof(kv));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _client.OnDataChanged += Observe;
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
    public void Observe()
    {
        var data = _client.Data;
        bool incomplete = data.AnchorIncomplete;
        double? lat = data.AnchorLatitude;
        double? lon = data.AnchorLongitude;
        bool armed = data.AnchorActive && !incomplete;
        AnchorIncompleteRecord? write = null;
        bool remove = false;

        lock (_lock)
        {
            if (!incomplete || lat is not double pinLat || lon is not double pinLon)
            {
                // The gap ended (radius set or anchor raised) if we were
                // tracking it. An armed anchor also ends any stored gap.
                // "No anchor data yet" right after start must NOT drop
                // the stored stamp: the pin may still be on its way.
                if (_pin is not null || (armed && _stored is not null))
                {
                    _pin = null;
                    _since = null;
                    _stored = null;
                    remove = _loaded;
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
                        && rec.SinceUtc < _since && rec.SinceUtc <= now)
                    {
                        _since = rec.SinceUtc;
                    }
                    write = new AnchorIncompleteRecord(pinLat, pinLon, _since!.Value);
                }
                if (!_loaded) write = null;
            }
        }

        if (remove) BackgroundKick.Run(() => _kv.RemoveAsync(StorageKey), _logger, "Clear anchor-not-armed stamp");
        else if (write is { } w) Persist(w);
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

using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// REST round-trips that fill in what the delta stream can't replay on
/// connect. SignalK subscriptions only deliver changes, so state that
/// was already settled before the socket opened (vessel names, the
/// self URN, an active route, the design draft, the Collision Alerts
/// pause flag) is fetched once per connect; vessel names are read
/// again, ever less often, while any target is unnamed, and the tide
/// forecast is refreshed while a tide plugin publishes.
/// Every call is fire-and-forget and best-effort: a failure leaves the
/// value to arrive through live deltas. Only the course and the standing alarms
/// are asked for until the server answers.
/// </summary>
internal sealed class SignalkConnectSeeding
{
    /// <summary>
    /// First wait before the server's AIS targets
    /// (<see cref="SignalkVesselsSeeder"/>) are read again for
    /// the names of unnamed ones. The answer holds every vessel the
    /// server knows, and many small craft never send a name, so each read
    /// that names nobody doubles the wait, up to
    /// <see cref="VesselNamesLongestWait"/>. A read that named a target, or
    /// a time without unnamed ones, brings the first wait back. A new
    /// unnamed target does not: in a busy harbour one shows up all the
    /// time, and its name normally comes with the stream.
    /// </summary>
    private static readonly TimeSpan VesselNamesFirstWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan VesselNamesLongestWait = TimeSpan.FromMinutes(16);

    /// <summary>Wait before what got no answer is asked for again.</summary>
    internal static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(10);

    private readonly AisStore _ais;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SignalkDraftSeeder _draft;
    private readonly SignalkIdentitySeeder _identity;
    private readonly SignalkSelfContextSeeder _selfContext;
    private readonly SignalkVesselsSeeder _vessels;
    private readonly SignalkCourseSeeder _course;
    private readonly SignalkCollisionAlertsSeeder _collisionAlerts;
    private readonly SignalkTideForecastSeeder _tideForecast;
    private readonly SignalkNotificationsSeeder _notifications;

    // The other seeders are constructed here rather than registered in DI
    // because their callbacks bind to this connection's client; each
    // still gets its own category logger from the factory.
    public SignalkConnectSeeding(HttpClient http, ISignalKBaseUrl baseUrl, NavigationData data,
        AisStore ais, Action<string?> setSelfContext, Action<VesselIdentity> seedIdentity, Action onDataChanged,
        SignalkNotificationsSeeder notifications, ILoggerFactory loggerFactory, TimeProvider time)
    {
        _notifications = notifications;
        _ais = ais;
        _time = time;
        _logger = loggerFactory.CreateLogger<SignalkConnectSeeding>();
        _draft = new SignalkDraftSeeder(http, baseUrl, data,
            loggerFactory.CreateLogger<SignalkDraftSeeder>(), onDataChanged);
        _identity = new SignalkIdentitySeeder(http, baseUrl,
            loggerFactory.CreateLogger<SignalkIdentitySeeder>(), seedIdentity);
        _selfContext = new SignalkSelfContextSeeder(http, baseUrl,
            loggerFactory.CreateLogger<SignalkSelfContextSeeder>(), setSelfContext);
        _vessels = new SignalkVesselsSeeder(http, baseUrl, ais,
            loggerFactory.CreateLogger<SignalkVesselsSeeder>());
        _course = new SignalkCourseSeeder(http, baseUrl, data,
            loggerFactory.CreateLogger<SignalkCourseSeeder>(), onDataChanged);
        _collisionAlerts = new SignalkCollisionAlertsSeeder(http, baseUrl, data,
            loggerFactory.CreateLogger<SignalkCollisionAlertsSeeder>(), onDataChanged);
        _tideForecast = new SignalkTideForecastSeeder(http, baseUrl, data,
            loggerFactory.CreateLogger<SignalkTideForecastSeeder>(), onDataChanged, time);
    }

    /// <summary>Starts every seed for a freshly opened socket. The tasks
    /// are not awaited: WASM is single-threaded, so <c>Task.Run</c> would
    /// only hide continuations, and a bare discard still surfaces an
    /// unhandled fault on <c>TaskScheduler.UnobservedTaskException</c>.
    /// <paramref name="ct"/> is the connection's token; the periodic
    /// name loop ends with it.</summary>
    public void StartOnConnect(CancellationToken ct)
    {
        // Not every server replays the static AIS identity it holds from
        // before we connected; without this vessels show a bare MMSI
        // there on first paint.
        _ = _vessels.SeedAsync(ct);

        // Some servers update a vessel's name in their tree without
        // re-emitting a name delta; keep re-seeding while any vessel is
        // unnamed so a name that reaches SK later still reaches the chart.
        _ = PeriodicVesselNamesReseedAsync(ct);

        // Identify ourselves so own-boat is filtered out of the AIS list
        // even on servers that never send a hello with "self".
        _ = _selfContext.SeedAsync(ct);

        // A route activated before our socket opened (another plotter, a
        // previous session) never arrives on the delta stream.
        // Until the answer an earlier connection's word counts for whether the
        // server moves routes on (NavigationData.ServerAutoAdvance). If this is
        // another version of the server by now, nobody does.
        _ = SeedUntilAnsweredAsync(_course.SeedAsync, ct);

        // An alarm behind a cleared one at the same path is not on the
        // stream.
        _ = SeedUntilAnsweredAsync(_notifications.SeedAsync, ct);

        _ = _draft.SeedAsync(ct);

        // Who this boat is, for what the helm shares.
        _ = _identity.SeedAsync(ct);

        // The Collision Alerts plugin publishes its pause flag only on
        // start and on change; Settings reads it to tell the plugin is
        // installed.
        _ = _collisionAlerts.SeedAsync(ct);

        // The tides resource holds the lows past the next one, for the
        // ANCHOR TIDE look-ahead; refreshed while the connection lives.
        _ = _tideForecast.RunAsync(ct);
    }

    /// <summary>Runs the course seed on its own; exposed for tests that
    /// drive it with a mock HttpClient.</summary>
    internal Task SeedCourseAsync(CancellationToken ct) => _course.SeedAsync(ct);

    private async Task SeedUntilAnsweredAsync(Func<CancellationToken, Task<bool>> seed, CancellationToken ct)
    {
        try
        {
            while (!await seed(ct)) await Task.Delay(RetryWait, _time, ct);
        }
        catch (OperationCanceledException) { }
    }

    private async Task PeriodicVesselNamesReseedAsync(CancellationToken ct)
    {
        var wait = VesselNamesFirstWait;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(wait, _time, ct);
                bool? isWorthReadingSoon = !_ais.HasUnnamedAisVessels() ? true : await _vessels.SeedAsync(ct);
                // A failed read (null) says nothing about the names the
                // server has: the wait stays.
                if (isWorthReadingSoon is { } soon) wait = soon ? VesselNamesFirstWait : Longer(wait);
            }
            catch (OperationCanceledException)
            {
                // Reconnect or dispose; a new loop starts on the next connect.
                return;
            }
            catch (Exception ex)
            {
                // A transient failure (network blip, REST 5xx) must not
                // end the re-seed for the rest of the session.
                _logger.LogWarning(ex,
                    "Periodic AIS-name re-seed failed; will retry on next interval");
            }
        }
    }

    private static TimeSpan Longer(TimeSpan wait) =>
        wait * 2 < VesselNamesLongestWait ? wait * 2 : VesselNamesLongestWait;
}

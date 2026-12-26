using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// Default <see cref="INavigationAverages"/>. Subscribes to
/// <see cref="SignalkClient.OnDataChanged"/>; on each tick samples
/// the live values from <see cref="SignalkClient.Data"/> and feeds
/// them into the rolling buffers below.
///
/// <para>One singleton for the whole app - buffers live for the
/// lifetime of the WASM process. Disposed at host shutdown so the
/// event subscription doesn't leak across hot-reloads in dev.</para>
/// </summary>
public sealed class NavigationAverages : INavigationAverages, IDisposable
{
    /// <summary>SOG threshold below which COG samples are dropped
    /// (~0.5 kn). When a boat is drifting in a current with the
    /// engine off, the GPS noise floor produces COG that flips
    /// 360° per fix; including those poisons the rolling mean.</summary>
    public const double StationarySogMs = 0.25;

    /// <summary>Wind-buffer retention (minutes) for TWS / AWS / TWD /
    /// AWA. Matches the Wind page's longest unified history window
    /// (24 h) so the helm can scrub the full day without falling off
    /// the back of the buffer.</summary>
    public const int WindRetentionMin = 1440;

    /// <summary>Period between live sample additions for the four
    /// 24 h-retention wind channels (Tws / Aws / Twd / Awa). SignalK
    /// publishes wind deltas at 5-10 Hz on a well-instrumented vessel,
    /// which would push 432 000+ samples per channel into the 24 h
    /// buffer in a day and bloat the Wind page's per-render sample-set
    /// walk past the throttled render budget. 5 s matches the seed
    /// fetch's resolution so the chart's "N samples" reading stays
    /// stable instead of growing with the delta rate; chips and stats
    /// still compute over enough samples (12/min × window) for
    /// meaningful gust / lull / sigma. TWA (HUD dial only, 5 min
    /// retention) uses the faster <see cref="LiveMotionSamplePeriodMs"/>
    /// gate instead: dial smoothness matters more than memory there.</summary>
    public const int LiveWindSamplePeriodMs = 5_000;

    /// <summary>Period between live sample additions for the 5 min
    /// boat-motion channels (SOG with its COG companions, TWA).
    /// Self deltas arrive in bursts of 25-35 per second, unevenly spread
    /// across paths; sampling every delta would weight each mean by how
    /// bursty the feed happened to be. One sample per second makes the
    /// 30 s / 1 min means time-weighted and caps each 5 min buffer at
    /// 300 entries.</summary>
    public const int LiveMotionSamplePeriodMs = 1_000;

    private readonly ISignalkClient? _client;
    private readonly TimeProvider _time;
    private bool _disposed;

    // Per-channel timestamps of the last accepted live add, for the
    // 5 s gate on the four long-retention wind channels. Per-channel
    // (not a single shared gate) so that a delta carrying only AWS
    // doesn't starve TWS the next time its delta arrives within the
    // window.
    private DateTime _twsGateUtc = DateTime.MinValue;
    private DateTime _awsGateUtc = DateTime.MinValue;
    private DateTime _twdGateUtc = DateTime.MinValue;
    private DateTime _awaGateUtc = DateTime.MinValue;
    private DateTime _sogGateUtc = DateTime.MinValue;
    private DateTime _twaGateUtc = DateTime.MinValue;

    public RollingScalarSeries Tws { get; }
    public RollingScalarSeries Aws { get; }
    public RollingDirectionSeries Twd { get; }
    public RollingDirectionSeries Awa { get; }
    public RollingDirectionSeries Twa { get; }
    public RollingScalarSeries Sog { get; }
    /// <summary>Per-axis COG buffers. Sample directly off the raw
    /// <c>CourseOverGroundTrue</c> / <c>CourseOverGroundMagnetic</c>
    /// fields so the helm's CogReadoutSource / OwnCogVectorSource
    /// pick can mix true-smoothed and magnetic-smoothed without one
    /// buffer's pre-flip samples poisoning the other after a pick
    /// change.</summary>
    public RollingDirectionSeries CogTrue { get; }
    public RollingDirectionSeries CogMagnetic { get; }

    /// <summary>The live data the convenience means are gated on; null in
    /// the test seam without one (means then never gate).</summary>
    private readonly NavigationData? _live;

    public NavigationAverages(ISignalkClient client, TimeProvider time)
        : this(time, (client ?? throw new ArgumentNullException(nameof(client))).Data)
    {
        _client = client;
        _client.OnDataChanged += HandleDataChanged;
    }

    /// <summary>Test seam: buffers and sampling without a SignalK
    /// subscription; tests drive <see cref="SampleForTest"/>. With
    /// <paramref name="live"/> the convenience means gate on it as in
    /// production.</summary>
    internal NavigationAverages(TimeProvider? time, NavigationData? live = null)
    {
        _time = time ?? TimeProvider.System;
        _live = live;

        // Wind: 1440 min (24 h) retention - covers the Wind page's
        // longest unified history window. Same retention for AWA so
        // an apparent-direction chart can be backfilled from server
        // history (WindSeed includes environment.wind.angleApparent).
        Tws = new RollingScalarSeries(TimeSpan.FromMinutes(WindRetentionMin), _time);
        Aws = new RollingScalarSeries(TimeSpan.FromMinutes(WindRetentionMin), _time);
        Twd = new RollingDirectionSeries(TimeSpan.FromMinutes(WindRetentionMin), _time);
        Awa = new RollingDirectionSeries(TimeSpan.FromMinutes(WindRetentionMin), _time);

        // Boat motion: 5 min retention. The HUD wants 30 s smoothing;
        // 5 min leaves room for a future "what's my last 5 min mean"
        // chip without re-instrumenting the sampler.
        Sog = new RollingScalarSeries(TimeSpan.FromMinutes(5), _time);
        // Per-axis, 5 min retention; sampled off the raw True / Magnetic
        // fields independently of the helm's PreferMagneticCourse pick.
        CogTrue = new RollingDirectionSeries(TimeSpan.FromMinutes(5), _time);
        CogMagnetic = new RollingDirectionSeries(TimeSpan.FromMinutes(5), _time);

        // TWA stays HUD-only: bow-relative true wind angle for the
        // dial arrow smoothing, no history-chart consumer.
        Twa = new RollingDirectionSeries(TimeSpan.FromMinutes(5), _time);
    }

    /// <summary>Test seam: feed a NavigationData snapshot directly
    /// without going through SignalkClient. Production callers
    /// should not use this - the OnDataChanged subscription
    /// handles sampling automatically.</summary>
    internal void SampleForTest(NavigationData data) => Sample(data);

    // ---- Convenience props -------------------------------------
    // Each mean stands in for a live reading (`Avg.SogMean30Sec ??
    // Data.SpeedOverGround`), so it exists only while that reading is
    // live: a dead sensor's last 30 s of samples (or a history seed)
    // must not keep the HUD showing a number. The buffers themselves
    // keep their history for the charts.

    public double? TwsMean1Min => WhileLive(_live?.WindSpeedTrue, Tws, TimeSpan.FromMinutes(1));
    public double? AwsMean1Min => WhileLive(_live?.WindSpeedApparent, Aws, TimeSpan.FromMinutes(1));
    public double? SogMean30Sec => WhileLive(_live?.SpeedOverGround, Sog, TimeSpan.FromSeconds(30));
    public double? CogTrueMean30Sec => WhileLive(_live?.CourseOverGroundTrue, CogTrue, TimeSpan.FromSeconds(30));
    public double? CogMagneticMean30Sec => WhileLive(_live?.CourseOverGroundMagnetic, CogMagnetic, TimeSpan.FromSeconds(30));
    public double? CogTrueSettled => Settled(_live?.CourseOverGroundTrue, CogTrue);
    public double? CogMagneticSettled => Settled(_live?.CourseOverGroundMagnetic, CogMagnetic);
    public double? AwaMean30Sec => WhileLive(_live?.WindAngleApparent, Awa, TimeSpan.FromSeconds(30));
    public double? TwaMean30Sec => WhileLive(_live?.WindAngleTrue, Twa, TimeSpan.FromSeconds(30));

    /// <summary>The mean over <paramref name="window"/> while the reading
    /// it smooths is live (<paramref name="live"/> non-null); always the
    /// mean without live data to gate on.</summary>
    private double? WhileLive(double? live, RollingScalarSeries series, TimeSpan window) =>
        _live is null || live is not null ? series.Mean(window) : null;

    private double? WhileLive(double? live, RollingDirectionSeries series, TimeSpan window) =>
        _live is null || live is not null ? series.Mean(window) : null;

    // Long enough that the yaw of a boat running before a sea and the noise of
    // its GPS cancel out, and that a turn of a minute shows as a turn.
    private static readonly TimeSpan SettledSpan = TimeSpan.FromSeconds(10);
    private const double SettledWithinRad = 6 * GeoMath.DegToRad;

    private double? Settled(double? live, RollingDirectionSeries series) =>
        _live is null || live is not null ? series.Settled(SettledSpan, SettledWithinRad) : null;

    // ---- Sampling pipeline -------------------------------------

    private void HandleDataChanged()
    {
        if (_disposed || _client is null) return;
        Sample(_client.Data);
    }

    private void Sample(NavigationData d)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (d.WindSpeedTrue is double tws && WindGatePassed(_twsGateUtc, now))
        {
            Tws.Add(tws);
            _twsGateUtc = now;
        }
        if (d.WindSpeedApparent is double aws && WindGatePassed(_awsGateUtc, now))
        {
            Aws.Add(aws);
            _awsGateUtc = now;
        }
        if (d.WindDirectionTrue is double twd && WindGatePassed(_twdGateUtc, now))
        {
            Twd.Add(twd);
            _twdGateUtc = now;
        }
        if (d.WindAngleApparent is double awa && WindGatePassed(_awaGateUtc, now))
        {
            Awa.Add(awa);
            _awaGateUtc = now;
        }
        if (d.WindAngleTrue is double twa && GatePassed(_twaGateUtc, now, LiveMotionSamplePeriodMs))
        {
            Twa.Add(twa);
            _twaGateUtc = now;
        }
        if (d.SpeedOverGround is double sog && GatePassed(_sogGateUtc, now, LiveMotionSamplePeriodMs))
        {
            _sogGateUtc = now;
            Sog.Add(sog);
            // COG only contributes when actually moving - zero-weight
            // sample below the stationary threshold so the buffer
            // entry exists (for warmup coverage) but doesn't pull
            // the mean toward the GPS-noise direction. Same weight
            // applied to all three buffers (combined + per-axis).
            var weight = sog >= StationarySogMs ? 1.0 : 0.0;
            if (d.CourseOverGroundTrue is double cogTrue) CogTrue.Add(cogTrue, weight);
            if (d.CourseOverGroundMagnetic is double cogMag) CogMagnetic.Add(cogMag, weight);
        }
    }

    private static bool WindGatePassed(DateTime last, DateTime now) =>
        GatePassed(last, now, LiveWindSamplePeriodMs);

    private static bool GatePassed(DateTime last, DateTime now, int periodMs) =>
        (now - last).TotalMilliseconds >= periodMs;

    /// <inheritdoc/>
    public Task<TrackPoint[]?> SeedWindAsync(
        ITrackApi trackApi,
        TimeSpan? window = null,
        string resolution = "5s",
        CancellationToken ct = default)
    {
        if (_disposed) return Task.FromResult<TrackPoint[]?>(null);
        return SeedWindBuffersAsync(
            Aws, Tws, Twd, Awa,
            trackApi,
            window ?? TimeSpan.FromHours(1),
            resolution,
            ct);
    }

    /// <summary>Production + test entry point: fetch wind history,
    /// feed the supplied buffers, and return the parsed points so the
    /// caller (WindRose) can render the polar scatter from the same
    /// fetch without a second round-trip. Static so unit tests can
    /// drive the pipeline with their own buffers + a stub
    /// <see cref="ITrackApi"/> without standing up a full
    /// <see cref="SignalkClient"/>.</summary>
    internal static async Task<TrackPoint[]?> SeedWindBuffersAsync(
        RollingScalarSeries aws,
        RollingScalarSeries tws,
        RollingDirectionSeries twd,
        RollingDirectionSeries awa,
        ITrackApi trackApi,
        TimeSpan window,
        string resolution,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(trackApi);

        // History API expects relative shorthand (3h / 30m / 5s); the
        // request side hands this off to TrackApi.ToIsoDuration which
        // produces PT3H etc.
        string timespan = ToShorthand(window);

        TrackPoint[]? points;
        try
        {
            points = await trackApi.GetServerTrackPointsAsync(
                from: null, to: null,
                timespan: timespan,
                resolution: resolution,
                pathSet: TrackFetchPathSet.WindSeed,
                ct: ct);
        }
        catch (OperationCanceledException) { return null; }

        if (points is null || points.Length == 0) return null;

        // Each buffer gets only the samples it can use. The rolling
        // buffers themselves drop out-of-order / future / past-retention
        // samples so the projection here is unconditional.
        aws.Seed(SelectScalar(points, p => p.WindSpeedApparent));
        tws.Seed(SelectScalar(points, p => p.WindSpeedTrue));
        twd.Seed(SelectAngle(points, p => p.WindDirectionTrue));
        awa.Seed(SelectAngle(points, p => p.WindAngleApparent));

        return points;
    }

    /// <summary>Convert a TimeSpan to the History API's relative
    /// shorthand (Ns / Nm / Nh / Nd). Picks the coarsest exact unit
    /// so a 3-hour window goes out as "3h", not "180m" or "10800s".</summary>
    private static string ToShorthand(TimeSpan span)
    {
        if (span.TotalDays >= 1 && span.TotalDays == Math.Floor(span.TotalDays))
            return $"{(int)span.TotalDays}d";
        if (span.TotalHours >= 1 && span.TotalHours == Math.Floor(span.TotalHours))
            return $"{(int)span.TotalHours}h";
        if (span.TotalMinutes >= 1 && span.TotalMinutes == Math.Floor(span.TotalMinutes))
            return $"{(int)span.TotalMinutes}m";
        return $"{Math.Max(1, (int)span.TotalSeconds)}s";
    }

    private static IEnumerable<(DateTime Ts, double Value)> SelectScalar(
        TrackPoint[] points, Func<TrackPoint, double?> pick)
    {
        foreach (var p in points)
        {
            if (pick(p) is double v) yield return (p.Timestamp, v);
        }
    }

    private static IEnumerable<(DateTime Ts, double AngleRad)> SelectAngle(
        TrackPoint[] points, Func<TrackPoint, double?> pick)
    {
        foreach (var p in points)
        {
            if (pick(p) is double v) yield return (p.Timestamp, v);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_client is not null) _client.OnDataChanged -= HandleDataChanged;
    }
}

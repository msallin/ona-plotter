using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// Default <see cref="INavigationAverages"/>: samples the live values at each
/// <see cref="ISignalkClient.OnDataChanged"/> into the rolling buffers below.
/// One singleton, so the buffers live as long as the app.
/// </summary>
public sealed class NavigationAverages : INavigationAverages, IDisposable
{
    /// <summary>SOG (m/s, ~0.5 kn) below which COG samples have no weight.
    /// On a boat drifting with the engine off, the GPS noise floor flips the
    /// COG by 360° per fix, which would poison the rolling mean.</summary>
    private const double StationarySogMs = 0.25;

    /// <summary>The longest window of the Wind page.</summary>
    private static readonly TimeSpan WindRetention = TimeSpan.FromHours(24);

    /// <summary>The HUD smooths over 30 s to 1 min; the rest is
    /// headroom.</summary>
    private static readonly TimeSpan MotionRetention = TimeSpan.FromMinutes(5);

    /// <summary>Time between two samples of a channel the Wind page charts,
    /// live and from the server's history. Wind comes at 5-10 Hz on a
    /// well-instrumented boat, more than 432 000 samples in 24 h; at 5 s the
    /// gust, lull and sigma of a window still have enough of them.</summary>
    internal static readonly TimeSpan WindSamplePeriod = TimeSpan.FromSeconds(5);

    /// <summary>Time between two live samples of the boat-motion channels
    /// (SOG with its COG companions, STW) and of TWA, which moves the HUD's
    /// dial. Self deltas come in uneven bursts of 25-35 a second; one sample
    /// a second makes the means time-weighted instead of burst-weighted.</summary>
    private static readonly TimeSpan MotionSamplePeriod = TimeSpan.FromSeconds(1);

    private readonly ISignalkClient _client;
    private readonly ITrackApi _trackApi;
    private readonly TimeProvider _time;

    // When each channel took its last live sample. Per channel, so that a
    // delta carrying only AWS doesn't keep out the TWS that comes a second
    // later.
    private DateTime _twsAt, _awsAt, _twdAt, _awaAt, _apparentAt, _twaAt, _sogAt, _stwAt;

    public RollingScalarSeries Tws { get; }
    public RollingScalarSeries Aws { get; }
    public RollingDirectionSeries Twd { get; }
    public RollingDirectionSeries Awa { get; }
    public ApparentWindBuffer ApparentWind { get; }
    public RollingDirectionSeries Twa { get; }
    public RollingScalarSeries Sog { get; }
    public RollingScalarSeries Stw { get; }
    /// <summary>COG has a buffer per axis, fed from the raw fields and not
    /// from the helm's true or magnetic pick: after a change of it one buffer
    /// would mix the two.</summary>
    public RollingDirectionSeries CogTrue { get; }
    public RollingDirectionSeries CogMagnetic { get; }

    public NavigationAverages(ISignalkClient client, ITrackApi trackApi, TimeProvider time)
    {
        _client = client;
        _trackApi = trackApi;
        _time = time;

        Tws = new RollingScalarSeries(WindRetention, time);
        Aws = new RollingScalarSeries(WindRetention, time);
        Twd = new RollingDirectionSeries(WindRetention, time);
        Awa = new RollingDirectionSeries(WindRetention, time);
        ApparentWind = new ApparentWindBuffer(WindRetention, time);

        Sog = new RollingScalarSeries(MotionRetention, time);
        Stw = new RollingScalarSeries(MotionRetention, time);
        CogTrue = new RollingDirectionSeries(MotionRetention, time);
        CogMagnetic = new RollingDirectionSeries(MotionRetention, time);
        Twa = new RollingDirectionSeries(MotionRetention, time);

        _client.OnDataChanged += Sample;
    }

    // ---- Convenience props -------------------------------------
    // Each mean stands in for a live reading (`Avg.SogMean30Sec ??
    // Data.SpeedOverGround`), so it exists only while that reading is
    // live: a dead sensor's last 30 s of samples (or a history seed)
    // must not keep the HUD showing a number. The buffers themselves
    // keep their history for the charts.

    public double? TwsMean1Min => WhileLive(_client.Data.WindSpeedTrue, Tws, TimeSpan.FromMinutes(1));
    public double? AwsMean1Min => WhileLive(_client.Data.WindSpeedApparent, Aws, TimeSpan.FromMinutes(1));
    public double? SogMean30Sec => WhileLive(_client.Data.SpeedOverGround, Sog, TimeSpan.FromSeconds(30));
    public double? StwMean30Sec => WhileLive(_client.Data.SpeedThroughWater, Stw, TimeSpan.FromSeconds(30));
    public double? CogTrueMean30Sec => WhileLive(_client.Data.CourseOverGroundTrue, CogTrue, TimeSpan.FromSeconds(30));
    public double? CogMagneticMean30Sec => WhileLive(_client.Data.CourseOverGroundMagnetic, CogMagnetic, TimeSpan.FromSeconds(30));
    public double? CogTrueSettled => Settled(_client.Data.CourseOverGroundTrue, CogTrue);
    public double? CogMagneticSettled => Settled(_client.Data.CourseOverGroundMagnetic, CogMagnetic);
    public double? AwaMean30Sec => WhileLive(_client.Data.WindAngleApparent, Awa, TimeSpan.FromSeconds(30));
    public double? TwaMean30Sec => WhileLive(_client.Data.WindAngleTrue, Twa, TimeSpan.FromSeconds(30));

    /// <summary>The mean over <paramref name="window"/> while the reading
    /// it smooths is live (<paramref name="live"/> non-null).</summary>
    private double? WhileLive(double? live, RollingScalarSeries series, TimeSpan window) =>
        live is not null ? series.Mean(window) : null;

    private double? WhileLive(double? live, RollingDirectionSeries series, TimeSpan window) =>
        live is not null ? series.Mean(window) : null;

    // Long enough that the yaw of a boat running before a sea and the noise of
    // its GPS cancel out, and that a turn of a minute shows as a turn.
    private static readonly TimeSpan SettledSpan = TimeSpan.FromSeconds(10);
    private const double SettledWithinRad = 6 * GeoMath.DegToRad;

    private double? Settled(double? live, RollingDirectionSeries series) =>
        live is not null ? series.Settled(SettledSpan, SettledWithinRad) : null;

    // ---- Sampling pipeline -------------------------------------

    private void Sample()
    {
        var d = _client.Data;
        var now = _time.GetUtcNow().UtcDateTime;
        if (d.WindSpeedTrue is double tws && IsDue(ref _twsAt, now, WindSamplePeriod)) Tws.Add(tws);
        if (d.WindSpeedApparent is double aws && IsDue(ref _awsAt, now, WindSamplePeriod)) Aws.Add(aws);
        if (d.WindDirectionTrue is double twd && IsDue(ref _twdAt, now, WindSamplePeriod)) Twd.Add(twd);
        if (d.WindAngleApparent is double awa && IsDue(ref _awaAt, now, WindSamplePeriod)) Awa.Add(awa);
        if (d is { WindAngleApparent: double angle, WindSpeedApparent: double speed }
            && IsDue(ref _apparentAt, now, WindSamplePeriod)) ApparentWind.Add(angle, speed);
        if (d.WindAngleTrue is double twa && IsDue(ref _twaAt, now, MotionSamplePeriod)) Twa.Add(twa);
        if (d.SpeedThroughWater is double stw && IsDue(ref _stwAt, now, MotionSamplePeriod)) Stw.Add(stw);
        if (d.SpeedOverGround is double sog && IsDue(ref _sogAt, now, MotionSamplePeriod))
        {
            Sog.Add(sog);
            // At rest the sample counts for warmup coverage, not for the mean.
            double weight = sog >= StationarySogMs ? 1.0 : 0.0;
            if (d.CourseOverGroundTrue is double cogTrue) CogTrue.Add(cogTrue, weight);
            if (d.CourseOverGroundMagnetic is double cogMag) CogMagnetic.Add(cogMag, weight);
        }
    }

    /// <summary>Whether a channel last sampled at <paramref name="last"/>
    /// takes a sample now; notes the time when it does. A clock that was set
    /// back is no reason to wait until it has caught up.</summary>
    private static bool IsDue(ref DateTime last, DateTime now, TimeSpan period)
    {
        if (now >= last && now - last < period) return false;
        last = now;
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> SeedWindAsync(TimeSpan window, CancellationToken ct = default)
    {
        ApiResult<TrackPoint[]> answer;
        try
        {
            answer = await _trackApi.GetServerTrackPointsAsync(
                from: null, to: null,
                window: window,
                resolution: WindSamplePeriod,
                pathSet: TrackFetchPathSet.WindSeed,
                ct: ct);
        }
        catch (OperationCanceledException) { return false; }

        if (answer.Value is not { Length: > 0 } points) return false;

        Aws.Seed(Select(points, p => p.WindSpeedApparent), WindSamplePeriod);
        Tws.Seed(Select(points, p => p.WindSpeedTrue), WindSamplePeriod);
        Twd.Seed(Select(points, p => p.WindDirectionTrue), WindSamplePeriod);
        Awa.Seed(Select(points, p => p.WindAngleApparent), WindSamplePeriod);
        ApparentWind.Seed(ApparentWindOf(points), WindSamplePeriod);
        return true;
    }

    private static IEnumerable<(DateTime Ts, double Value)> Select(
        TrackPoint[] points, Func<TrackPoint, double?> pick)
    {
        foreach (var p in points)
        {
            if (pick(p) is double v) yield return (p.Timestamp, v);
        }
    }

    private static IEnumerable<ApparentWindSample> ApparentWindOf(TrackPoint[] points)
    {
        foreach (var p in points)
        {
            if (p is { WindAngleApparent: double angle, WindSpeedApparent: double speed })
                yield return new ApparentWindSample(p.Timestamp, angle, speed);
        }
    }

    public void Dispose() => _client.OnDataChanged -= Sample;
}

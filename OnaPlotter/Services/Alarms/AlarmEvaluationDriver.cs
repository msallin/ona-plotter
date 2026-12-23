using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Drives <see cref="IAlarmManager.Evaluate(NavigationData, Func{IReadOnlyCollection{AisVessel}})"/>
/// from two sources:
/// <list type="bullet">
/// <item>data changes: every SignalK delta (<see cref="SignalkClient.OnDataChanged"/>)
/// and every server-notification mutation
/// (<see cref="ServerNotificationStore.OnPathChanged"/>), so alarms react
/// as soon as new data lands;</item>
/// <item>a <see cref="TickInterval"/> timer, so time-based rules keep
/// running when no data arrives. Without it DEADMAN would never fire while
/// the WebSocket is down, and server alarms (other than MOBs) dropped on
/// disconnect (<see cref="ServerNotificationStore.Reset"/> fires no event) would stay
/// on the banner until the next delta.</item>
/// </list>
/// The manager throttles to one evaluation per
/// <see cref="AlarmManager.EvaluationIntervalMs"/> and only then pulls
/// the AIS snapshot, so the 30 Hz delta stream costs a clock read per
/// delta rather than a snapshot rebuild.
/// <para>Singleton, resolved at startup so evaluation does not depend on
/// any component being mounted.</para>
/// </summary>
public sealed class AlarmEvaluationDriver : IDisposable, OnaPlotter.Services.Bench.IAlarmBenchProbe
{
    /// <summary>Timer cadence. Matches the manager's evaluation throttle:
    /// faster would be throttled away, slower would delay DEADMAN and
    /// snooze-expiry by up to the gap.</summary>
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(AlarmManager.EvaluationIntervalMs);

    private readonly IAlarmManager _alarms;
    private readonly ISignalkClient _signalk;
    private readonly ServerNotificationStore _notifications;
    private readonly ILogger<AlarmEvaluationDriver> _logger;
    private readonly Func<IReadOnlyCollection<AisVessel>> _vessels;
    private readonly ITimer _timer;
    private readonly TimeProvider _time;
    private bool _benchMode;
    private double _maxEvaluationMs;

    public AlarmEvaluationDriver(
        IAlarmManager alarms,
        ISignalkClient signalk,
        AisStore ais,
        ServerNotificationStore notifications,
        TimeProvider time,
        ILogger<AlarmEvaluationDriver> logger)
    {
        _alarms = alarms;
        _signalk = signalk;
        _notifications = notifications;
        _logger = logger;
        _time = time;
        // Cached delegate: the manager invokes it only when an evaluation
        // is actually due.
        _vessels = ais.GetVessels;
        _signalk.OnDataChanged += Evaluate;
        _notifications.OnPathChanged += HandleNotificationPathChanged;
        _timer = time.CreateTimer(_ => Evaluate(), null, TickInterval, TickInterval);
    }

    private void HandleNotificationPathChanged(string _) => Evaluate();

    /// <summary>Bench mode (<c>?bench=</c>): while on, every
    /// <see cref="Evaluate"/> call is timed and the slowest is kept in
    /// <see cref="MaxEvaluationMs"/>, the bake-off's "max alarm evaluation
    /// latency during the loop" row. Switching it on resets the maximum so
    /// each run measures only itself. Off in normal use: no clock reads.</summary>
    public bool BenchMode
    {
        get => _benchMode;
        set
        {
            if (value && !_benchMode) _maxEvaluationMs = 0;
            _benchMode = value;
        }
    }

    /// <summary>Longest single <see cref="Evaluate"/> call in ms since
    /// <see cref="BenchMode"/> was switched on (calls the manager throttles
    /// away are timed too; they are near zero and never the maximum);
    /// null while bench mode is off.</summary>
    public double? MaxEvaluationMs => _benchMode ? _maxEvaluationMs : null;

    /// <summary>One evaluation attempt (throttled by the manager). Entry
    /// point for event and timer callbacks, so a faulting rule is logged
    /// here instead of tearing down the SignalK receive loop or the timer;
    /// the next tick tries again.</summary>
    internal void Evaluate()
    {
        // TimeProvider's timestamp is Stopwatch.GetTimestamp on the system
        // clock and stays drivable by FakeTimeProvider in tests.
        bool timed = _benchMode;
        long started = timed ? _time.GetTimestamp() : 0;
        try
        {
            _alarms.Evaluate(_signalk.Data, _vessels);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Alarm evaluation failed");
        }
        finally
        {
            if (timed && _benchMode)
            {
                double ms = _time.GetElapsedTime(started).TotalMilliseconds;
                if (ms > _maxEvaluationMs) _maxEvaluationMs = ms;
            }
        }
    }

    public void Dispose()
    {
        _signalk.OnDataChanged -= Evaluate;
        _notifications.OnPathChanged -= HandleNotificationPathChanged;
        _timer.Dispose();
    }
}

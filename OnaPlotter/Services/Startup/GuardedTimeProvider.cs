using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Startup;

/// <summary>
/// The app's clock: the system's, but for its timers. Nothing is above a
/// timer's callback, so in the browser an exception that left one would end the
/// runtime, and the alarms with it. Here it is logged as a handled error, once
/// per timer until a callback of it is through again, and the timer goes on.
/// <para>So nothing that takes its timers and waits from the injected
/// <see cref="TimeProvider"/> has to catch for that.</para>
/// </summary>
public sealed class GuardedTimeProvider : TimeProvider
{
    private readonly TimeProvider _inner;
    private readonly ILogger _logger;

    public GuardedTimeProvider(ILogger<GuardedTimeProvider> logger) : this(System, logger) { }

    internal GuardedTimeProvider(TimeProvider inner, ILogger logger)
    {
        _inner = inner;
        _logger = logger;
    }

    public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;
    public override long TimestampFrequency => _inner.TimestampFrequency;
    public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();
    public override long GetTimestamp() => _inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return _inner.CreateTimer(static s => ((Callback)s!).Run(), new Callback(callback, state, _logger), dueTime, period);
    }

    /// <summary>One timer's callback, and whether its failure was told.</summary>
    private sealed class Callback(TimerCallback callback, object? state, ILogger logger)
    {
        private LogGate _failure;

        public void Run()
        {
            try
            {
                callback(state);
                _failure.Recover();
            }
            catch (Exception ex)
            {
                if (_failure.ShouldLog()) logger.LogHandledError("[timer] a callback failed", ex);
            }
        }
    }
}

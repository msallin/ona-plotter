using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// When a request may go out again: at once, until it fails; after each
/// further failure in a row twice as long as before
/// (<see cref="Backoff.Delay"/>), from <paramref name="first"/> up to
/// <paramref name="max"/>.
/// </summary>
internal sealed class RetrySchedule(TimeSpan first, TimeSpan max)
{
    private DateTime _dueUtc = DateTime.MinValue;
    private int _failures;

    public bool IsDue(DateTime nowUtc) => nowUtc >= _dueUtc;

    /// <summary>The request failed: the next one waits.</summary>
    public void Failed(DateTime nowUtc) =>
        _dueUtc = nowUtc.AddMilliseconds(Backoff.Delay(first.TotalMilliseconds, ++_failures, max.TotalMilliseconds));

    /// <summary>Not before <paramref name="utc"/>, for an answer that says
    /// there is nothing to ask for now. It is no failure.</summary>
    public void WaitUntil(DateTime utc) => _dueUtc = utc;

    /// <summary>Due at once, with no failure behind it.</summary>
    public void Reset()
    {
        _dueUtc = DateTime.MinValue;
        _failures = 0;
    }
}

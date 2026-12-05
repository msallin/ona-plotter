namespace OnaPlotter.Services;

/// <summary>
/// Lets the first failure of each kind through and drops repeats until
/// that kind recovers, so a failure on a per-tick path (1 Hz data ticks,
/// every map frame) is logged and relayed once rather than every tick.
/// Not thread-safe: use it from the renderer's dispatcher.
/// </summary>
public sealed class RepeatedFailureFilter
{
    private readonly HashSet<string> _reported = [];

    /// <summary>True the first time <paramref name="kind"/> fails since
    /// it last recovered.</summary>
    public bool ShouldReport(string kind) => _reported.Add(kind);

    /// <summary>The next failure of <paramref name="kind"/> is reported
    /// again.</summary>
    public void Recovered(string kind) => _reported.Remove(kind);

    /// <summary>Every kind is reported again on its next failure.</summary>
    public void RecoveredAll()
    {
        if (_reported.Count > 0) _reported.Clear();
    }
}

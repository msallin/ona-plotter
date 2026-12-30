namespace OnaPlotter.Services.ServerNotifications;

/// <summary>
/// When each NMEA 2000 alert was last stated. A device repeats its alert every
/// second as long as it stands, and the server ends one not repeated for 10 s;
/// so an alert silent for that long is over, whatever name it goes by, and one
/// that is repeated is not.
/// </summary>
internal sealed class NmeaAlertRepeats(TimeProvider time)
{
    /// <summary>The server's own limit.</summary>
    internal static readonly TimeSpan Silence = TimeSpan.FromSeconds(10);

    private readonly record struct Statement(long At, DateTime? StampedUtc, bool IsRepeat);

    private readonly Dictionary<string, Statement> _last = new(StringComparer.Ordinal);

    /// <param name="key">See <see cref="NmeaAlerts.KeyFor"/>.</param>
    /// <param name="stampedUtc">The update's own timestamp.</param>
    public void Stated(string key, DateTime? stampedUtc) =>
        _last[key] = new(time.GetTimestamp(), stampedUtc, _last.ContainsKey(key));

    /// <summary>
    /// Whether the alert had fallen silent when another one was stated as over
    /// at <paramref name="endedUtc"/>. On connect the server replays both at
    /// once, and only the timestamps tell; they do not count against an alert
    /// repeated here since, as they may come from a gateway's clock.
    /// </summary>
    /// <param name="key">An alert that was stated and not forgotten.</param>
    /// <param name="endedUtc">The timestamp of that end.</param>
    public bool WasSilentAt(string key, DateTime? endedUtc)
    {
        var last = _last[key];
        return time.GetElapsedTime(last.At) >= Silence
            || (!last.IsRepeat && endedUtc - last.StampedUtc >= Silence);
    }

    public void Forget(string key) => _last.Remove(key);

    public void Reset() => _last.Clear();
}

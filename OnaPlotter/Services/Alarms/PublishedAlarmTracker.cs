using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// The paths this plotter's own alarms are at on the server.
/// <see cref="AlarmPublisher"/> writes them, the bridge rule reads them
/// through <see cref="IPublishedAlarmTracker"/>.
/// <para>
/// After a disconnect a path stays ours for
/// <see cref="DisconnectGracePeriod"/>: the server replays the alarm from
/// before it when the link returns, which must not show as another
/// plotter's. The same goes for an ended alarm whose clear gets no answer.
/// No longer, as it would hide another plotter's alarm there.
/// </para>
/// </summary>
public sealed class PublishedAlarmTracker(TimeProvider time) : IPublishedAlarmTracker
{
    /// <summary>How long a released path stays ours.</summary>
    public static readonly TimeSpan DisconnectGracePeriod = TimeSpan.FromSeconds(60);

    /// <summary>When each path was released; null while it is held.</summary>
    private readonly Dictionary<string, ClockMoment?> _paths = new(StringComparer.Ordinal);

    public bool IsOwnedPath(string path)
    {
        if (!_paths.TryGetValue(path, out var releasedAt)) return false;
        if (releasedAt is not { } released
            || ClockMoment.Now(time).Since(released, time) < DisconnectGracePeriod) return true;
        _paths.Remove(path);
        return false;
    }

    /// <summary>Holds a path until <see cref="Release"/> or
    /// <see cref="Remove"/>.</summary>
    internal void Add(string path) => _paths[path] = null;

    /// <summary>Starts the grace period of a held path. One released already
    /// keeps its time.</summary>
    internal void Release(string path)
    {
        if (_paths.TryGetValue(path, out var releasedAt) && releasedAt is null) _paths[path] = ClockMoment.Now(time);
    }

    /// <summary>Gives a path up at once: nothing of ours is there.</summary>
    internal void Remove(string path) => _paths.Remove(path);
}

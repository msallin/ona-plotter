namespace OnaPlotter.Models;

/// <summary>
/// What the Collision Alerts plugin tells of itself, behind
/// <see cref="NavigationData"/>: that it is there, whether it is paused, and
/// its heartbeat.
/// <para>Does no locking: <see cref="NavigationData"/> calls every mutator
/// under its lock.</para>
/// </summary>
internal sealed class CollisionAlertsState
{
    private readonly RefreshGapHistory _statusGaps = new();

    /// <summary>Signal K Collision Alerts plugin pause flag from
    /// <c>navigation.collisionAlerts.paused</c>: 1 while its alarms are
    /// paused, 0 otherwise. Null until it is known on this connection. The
    /// plugin publishes it on start, so a value also means "the plugin is
    /// installed".</summary>
    public int? Paused { get; private set; }

    /// <summary>Bumped by every live <c>navigation.collisionAlerts.paused</c>
    /// value and by the end of a connection, so a REST seed can tell that its
    /// answer is older than what is known.</summary>
    public int PausedRevision { get; private set; }

    /// <summary>True once the Collision Alerts plugin itself (Signal K
    /// <c>$source</c> <c>collision-alerts</c>) published its pause flag or
    /// status heartbeat on this connection, live or in the connect-time
    /// REST seed. The proof that the plugin, not another publisher of
    /// <c>navigation.closestApproach</c> such as SK Derived Data, is on this
    /// server: no target is left to the plugin without it. Cleared on
    /// disconnect.</summary>
    public bool Seen { get; private set; }

    /// <summary>Last status heartbeat of the Collision Alerts plugin
    /// (<c>navigation.collisionAlerts.status</c>); null on plugin versions
    /// that do not publish one.</summary>
    public CollisionAlertsStatus? Status { get; private set; }

    /// <summary>Shortest of the last few gaps between status heartbeats,
    /// null until two have arrived in a row; tells how often the plugin
    /// sends them.</summary>
    public TimeSpan? StatusGap => _statusGaps.Shortest;

    /// <summary>The connection ended: whether the plugin is paused is not
    /// known until the next one tells.</summary>
    public void EndConnection()
    {
        Paused = null;
        PausedRevision++;
    }

    /// <summary>Records that the plugin itself published; returns true the
    /// first time on this connection.</summary>
    public bool MarkSeen()
    {
        bool isNews = !Seen;
        Seen = true;
        return isNews;
    }

    /// <summary>Forgets <see cref="Seen"/>: the connection dropped, and the
    /// next one has to show the plugin again.</summary>
    public void ForgetSeen() => Seen = false;

    /// <summary>Takes the pause flag of the stream. Returns false for one
    /// that is no number.</summary>
    public bool ApplyPaused(double paused)
    {
        if (PausedOrNull(paused) is not { } value) return false;
        Paused = value;
        PausedRevision++;
        return true;
    }

    /// <summary>Seeds the pause flag from REST unless a live value arrived or
    /// the connection ended since <paramref name="revisionBefore"/> was read.
    /// Returns true when the flag changed.</summary>
    public bool SeedPaused(double paused, int revisionBefore)
    {
        if (PausedRevision != revisionBefore || PausedOrNull(paused) is not { } value || Paused == value) return false;
        Paused = value;
        return true;
    }

    /// <summary>Stores the Collision Alerts status heartbeat; null makes
    /// it unknown (withdrawn, or the connection dropped).</summary>
    public void ApplyStatus(CollisionAlertsStatus? status)
    {
        if (status is null)
        {
            _statusGaps.Clear();
        }
        else if (Status is { } prior)
        {
            // A replayed older heartbeat must not move the clock back.
            if (status.ReceivedUtc < prior.ReceivedUtc) return;
            if (status.ReceivedUtc > prior.ReceivedUtc && prior.ReceivedUtc != default)
                _statusGaps.Add(status.ReceivedUtc - prior.ReceivedUtc);
        }
        Status = status;
    }

    // 0 / 1 on the wire; anything non-zero counts as paused so a stray 2 can't
    // read as "on".
    private static int? PausedOrNull(double paused) => double.IsFinite(paused) ? (paused == 0 ? 0 : 1) : null;
}

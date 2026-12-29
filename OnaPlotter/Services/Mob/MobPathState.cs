namespace OnaPlotter.Services.Mob;

/// <summary>What happened to one MOB or at one MOB path. A plotter's MOB
/// has a path of its own, so its cancel holds for the path. Plugins raise
/// all their MOBs at one path, so there a cancel holds for the alarm it
/// was made for (<see cref="MobAlarm"/>), under the name of the path; the
/// changes are those of each MOB, under its key.</summary>
internal sealed class MobPathState
{
    /// <summary>The last change, as a count of changes. An answer that
    /// was on its way at the time (the active list, a raise POST) must
    /// not undo it.</summary>
    public int ChangedAt { get; set; }

    /// <summary>No MOB is up there since that change.</summary>
    public bool Over { get; set; }

    /// <summary>The server may hold a raise from here although it did
    /// not say so: until when the last POST may still land.</summary>
    public DateTime? MayLandUntil { get; set; }

    /// <summary>The one MOB of this path was cancelled here: nothing
    /// arms there again.</summary>
    public bool Cancelled { get; set; }

    /// <summary>Alarms cancelled here at a path that is used again,
    /// until the server states it normal or the link changes.</summary>
    public List<MobAlarm> Dismissed { get; } = [];

    /// <summary>Ids of alarms the server deleted, does not hold or does
    /// not let be cleared: no DELETE is left to send.</summary>
    public HashSet<string> Settled { get; } = new(StringComparer.Ordinal);

    public void Dismiss(MobAlarm alarm)
    {
        if (!Dismissed.Contains(alarm)) Dismissed.Add(alarm);
    }

    public bool IsDismissed(MobAlarm alarm)
    {
        foreach (var dismissed in Dismissed)
            if (dismissed.Is(alarm)) return true;
        return false;
    }
}

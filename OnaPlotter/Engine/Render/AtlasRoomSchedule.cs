using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Engine.Render;

/// <summary>Labels without a slot in the atlas, by how badly they need one.</summary>
internal record struct LabelTally(int Distress, int Danger, int Lower)
{
    public readonly int All => Distress + Danger + Lower;

    public readonly bool AnyUrgent => Distress + Danger > 0;

    public void Add(LabelPriority priority)
    {
        if (priority == LabelPriority.Distress) Distress++;
        else if (priority == LabelPriority.Danger) Danger++;
        else Lower++;
    }

    /// <summary>Fewer Distress labels, or as many and fewer Danger ones.</summary>
    public readonly bool FewerUrgentThan(LabelTally other) =>
        Distress != other.Distress ? Distress < other.Distress : Danger < other.Danger;
}

/// <summary>
/// When <see cref="GlyphAtlas"/>, full at its largest size, tries a repack
/// for the labels that wait and when it may compact. It holds the times
/// only; the atlas packs. Times are frame times in ms.
/// <para>Example: after a quiet spell a name grows in a full atlas at 0 ms
/// and a repack takes it in, so the atlas compacts. Another grows at 50 ms:
/// the trial is held until 200 ms, when <see cref="DueAtMs"/> has the host
/// wake, and compacts; the interval doubles to 400 ms. A third grows at
/// 250 ms: it is tried at 400 ms and compacted at 600 ms.</para>
/// </summary>
internal sealed class AtlasRoomSchedule
{
    /// <summary>Shortest time from the last room compaction to one for lower
    /// labels whose repack takes every waiting one in (into stale slots and
    /// the packing's waste). Each such compaction doubles it, up to
    /// <see cref="OverflowRoomCompactionIntervalMs"/> (texts churning in a full
    /// atlas); the first one after a quiet spell sets it back to this. A
    /// spell is quiet once it is <see cref="RoomQuietMs"/> past the last hold
    /// (a trial's, or the one after any rebuild), and the interval,
    /// <see cref="RoomTrialHoldMs"/> and <see cref="RoomQuietMs"/> past the
    /// last room compaction. Compactions for the stale share or growth, and
    /// full rebuilds, come on top: they wait for no interval and lengthen
    /// none.</summary>
    public const double MinRoomCompactionIntervalMs = 200;

    /// <summary>Shortest time from the last room compaction to one for lower
    /// labels that would still leave some out (more live labels than the atlas
    /// holds): an overflowing atlas whose texts keep changing is not rebuilt
    /// per change.</summary>
    public const double OverflowRoomCompactionIntervalMs = 5000;

    /// <summary>Time from one trial to the next for a change: texts that
    /// change every frame repack at most once a second, and once more when a
    /// compaction held back is due. After a rebuild it is
    /// <see cref="MinRoomCompactionIntervalMs"/>. A waiting Distress label is
    /// not held, nor is a Danger one when the Distress and Danger labels all
    /// fit; for Danger labels it is then the shortest time between two
    /// compactions that still leave some out.</summary>
    public const double RoomTrialHoldMs = 1000;

    /// <summary>Time past the holds without a trial that makes a spell
    /// quiet.</summary>
    private const double RoomQuietMs = 1000;

    private bool _due;
    private double _dueAtMs;
    private double _nextTrialMs;
    // Whether a quiet spell came since the last compaction that took every
    // label in; a trial that led to none does not end it.
    private bool _wasQuiet;
    private double _lastCompactionMs = double.NegativeInfinity;
    private double _intervalMs = MinRoomCompactionIntervalMs;
    // The last compaction that still left a Danger or Distress label out.
    private double _lastUrgentOverflowMs = double.NegativeInfinity;

    /// <summary>Whether a repack may come out differently than the last one
    /// tried: a label measured, gone, back, of a new priority or place in the
    /// reading order, or a rebuild (not a position update); and no trial is due
    /// for it yet (<see cref="WaitForHold"/>).</summary>
    public bool Changed { get; set; }

    /// <summary>When a trial or a compaction held back is due; null when none is.</summary>
    public double? DueAtMs => _due ? _dueAtMs : null;

    public bool IsDue(double now) => _due && now >= _dueAtMs;

    /// <summary>Whether a trial at <paramref name="now"/> is inside the hold.</summary>
    public bool IsHeld(double now) => now < _nextTrialMs;

    /// <summary>No label waits: nothing is due.</summary>
    public void Cancel() => _due = false;

    /// <summary>A trial is due at the end of the hold, for every change so
    /// far.</summary>
    public void WaitForHold()
    {
        DueBy(_nextTrialMs);
        Changed = false;
    }

    /// <summary>After a compaction that left labels out: a repack in the new
    /// order is due at the end of the hold.</summary>
    public void TryAgain() => DueBy(_nextTrialMs);

    public void TrialStarts(double now)
    {
        _wasQuiet |= now - _nextTrialMs >= RoomQuietMs
            && now - _lastCompactionMs >= _intervalMs + RoomTrialHoldMs + RoomQuietMs;
        _due = false;
        Changed = false;
        _nextTrialMs = now + RoomTrialHoldMs;
    }

    /// <summary>Whether a compaction that leaves <paramref name="missed"/> of
    /// the <paramref name="waiting"/> labels out may run at
    /// <paramref name="now"/>, which counts as made then; else it is due when
    /// it may.</summary>
    public bool MayCompact(double now, LabelTally waiting, LabelTally missed)
    {
        bool urgent = missed.FewerUrgentThan(waiting);
        double at = EarliestCompaction(now, urgent, waiting, missed);
        if (now < at)
        {
            DueBy(at);
            return false;
        }
        if (urgent && missed.AnyUrgent) _lastUrgentOverflowMs = now;
        if (!urgent && missed.All == 0)
        {
            _intervalMs = _wasQuiet ? MinRoomCompactionIntervalMs : Math.Min(2 * _intervalMs, OverflowRoomCompactionIntervalMs);
            _wasQuiet = false;
        }
        _lastCompactionMs = now;
        return true;
    }

    /// <summary>The atlas was rebuilt, for whatever reason.</summary>
    public void Rebuilt(double now)
    {
        _due = false;
        Changed = true;
        _nextTrialMs = now + MinRoomCompactionIntervalMs;
    }

    // At once when it takes a Distress label in, or every Distress and Danger
    // one; else at the interval for what it leaves out.
    private double EarliestCompaction(double now, bool urgent, LabelTally waiting, LabelTally missed)
    {
        if (missed.Distress < waiting.Distress) return now;
        if (urgent) return missed.AnyUrgent ? _lastUrgentOverflowMs + RoomTrialHoldMs : now;
        return _lastCompactionMs + (missed.All > 0 ? OverflowRoomCompactionIntervalMs : _intervalMs);
    }

    // Until the next trial or rebuild a due time only moves earlier.
    private void DueBy(double at)
    {
        _dueAtMs = _due ? Math.Min(_dueAtMs, at) : at;
        _due = true;
    }
}

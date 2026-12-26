using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// <see cref="MapFrame"/>'s link state per origin (the class remarks on
/// failures there are the contract): status 0 failures counting towards
/// offline, the one probe of an offline origin on the wake grid with its
/// backoff, demands (a visible tile held for the first time in the spell
/// that never failed: the next probe at the next 30 s point), lost
/// probes (the next one at the next 30 s point), and the visible tiles
/// held in the spell (<c>HeldInView</c>).
///
/// <para>An origin is the <see cref="UrlOrigin"/> of a source's URL
/// template, made an id once (<see cref="IdOf"/>) and kept for the
/// session: a handful. The link state survives a context restore. The
/// frame's clock is passed in, and the grid maths are
/// <see cref="TileRetryPolicy"/>'s. What an origin coming back means for
/// the charts (their held tiles go out, staged swaps re-check) is the
/// frame's: the calls that end a spell return true.</para>
///
/// <para>A request pass goes <see cref="BeginPass"/>, then
/// <see cref="Hold"/> for every pending tile of an offline origin, then
/// <see cref="EndPass"/> per origin, which names the probe to send.</para>
/// </summary>
internal sealed class OriginLinks
{
    /// <summary>Status 0 failures in a row from one origin after which its
    /// link counts as down (see the <see cref="MapFrame"/> class remarks).</summary>
    public const int OfflineAfterFailures = 5;

    /// <summary>Longest wait between link probes while offline
    /// (<see cref="TileRetryPolicy.RetryMaxMs"/> · 2^3, on the wake grid).</summary>
    public const double OfflineProbeMaxMs = 240_000;

    private const double ProbeSpacingMs = TileRetryPolicy.RetryMaxMs;

    private readonly TileRetryPolicy _grid;
    private readonly Dictionary<string, int> _ids = [];
    // Indexed by origin id (ChartTiles.Origin).
    private readonly List<Link> _links = [];

    /// <param name="grid">The wake grid the probes go out on.</param>
    public OriginLinks(TileRetryPolicy grid) => _grid = grid;

    /// <summary>Origins seen; ids run from 0 to <c>Count - 1</c>.</summary>
    public int Count => _links.Count;

    /// <summary>The id of a URL template's origin, made on first sight.</summary>
    public int IdOf(string urlTemplate)
    {
        string origin = UrlOrigin.Of(urlTemplate);
        if (_ids.TryGetValue(origin, out int id)) return id;
        id = _links.Count;
        _ids.Add(origin, id);
        _links.Add(new Link());
        return id;
    }

    /// <summary>The origin's link is down: nothing of it is requested but
    /// one probe at a time.</summary>
    public bool IsOffline(int origin) => _links[origin].Offline;

    /// <summary>The origin's probe is due in this request pass
    /// (<see cref="ArmDueProbes"/>): its charts' pending tiles compete to
    /// be the probe.</summary>
    public bool IsArmed(int origin) => _links[origin].Armed;

    /// <summary>A demand is waiting for a probe (tests).</summary>
    internal bool HasDemand(int origin) => _links[origin].Demand;

    /// <summary>A status 0 reply for <paramref name="key"/>: counts towards
    /// the link being down, and backs the next probe off when it was the
    /// probe (a demand that came while it was in flight is not backed off,
    /// but the level still rises). True when the origin went offline with
    /// this failure.</summary>
    public bool OnZeroFailure(int origin, TileKey key, double nowMs)
    {
        var link = _links[origin];
        if (link.Offline)
        {
            if (link.Probe != key) return false;
            link.Probe = null;
            link.ProbeLevel++;
            link.ProbeDueMs = ProbeDue(link, link.Demand ? ProbeSpacingMs : link.ProbeIntervalMs, nowMs);
            return false;
        }
        if (++link.ZeroFailures < OfflineAfterFailures) return false;
        link.Offline = true;
        link.ProbeLevel = 1;
        link.Probe = null;
        link.SentMs = double.NegativeInfinity;
        link.ProbeDueMs = ProbeDue(link, link.ProbeIntervalMs, nowMs);
        return true;
    }

    /// <summary>A load or an HTTP answer for <paramref name="key"/>: the
    /// link works. True when that ended the origin's offline spell.</summary>
    public bool OnAnswer(int origin, TileKey key)
    {
        var link = _links[origin];
        link.ZeroFailures = 0;
        if (link.Probe == key) link.Probe = null;
        if (!link.Offline) return false;
        EndOffline(link);
        return true;
    }

    /// <summary>The browser reports the network back: the origin's count
    /// restarts and its spell ends. True when it was offline.</summary>
    public bool OnNetworkOnline(int origin)
    {
        var link = _links[origin];
        link.ZeroFailures = 0;
        if (!link.Offline) return false;
        EndOffline(link);
        return true;
    }

    /// <summary>No source uses the origin any more: its spell ends, as
    /// nothing would probe it. The next source of it asks, and finds out
    /// anew.</summary>
    public void OnUnused(int origin) => OnNetworkOnline(origin);

    /// <summary>When a wait of the origin that is not in flight next needs
    /// a wake: its own due time while online, the origin's probe while
    /// offline with none in flight, never while a probe is in flight.</summary>
    public double WakeFor(int origin, double dueMs)
    {
        var link = _links[origin];
        return !link.Offline ? dueMs
            : link.Probe is null ? link.ProbeDueMs
            : double.PositiveInfinity;
    }

    /// <summary>The earliest probe of an offline origin holding tiles that
    /// may have no wait of their own (never failed); +inf with none.</summary>
    public double HeldWakeMs()
    {
        double next = double.PositiveInfinity;
        foreach (var link in _links)
            if (link.Offline && link.Probe is null && link.Held) next = Math.Min(next, link.ProbeDueMs);
        return next;
    }

    /// <summary>Arms every offline origin whose probe is due and not in
    /// flight, for the next request pass. True when any was armed.</summary>
    public bool ArmDueProbes(double nowMs)
    {
        bool armed = false;
        foreach (var link in _links)
        {
            if (!link.Offline || link.Probe is not null || nowMs < link.ProbeDueMs) continue;
            link.Armed = armed = true;
        }
        return armed;
    }

    /// <summary>A request pass starts: no probe candidates yet.</summary>
    public void BeginPass()
    {
        foreach (var link in _links)
        {
            link.Best = null;
            link.BestFresh = null;
        }
    }

    /// <summary>An offline origin holds a pending tile. A visible tile held
    /// for the first time in this spell that never failed
    /// (<paramref name="neverFailed"/>: no retry entry, no 404) is a demand:
    /// the next probe comes at the next 30 s point and prefers such a tile.
    /// Ring tiles and tiles held in view before never make one. While the
    /// origin is armed the tile is a probe candidate: with a demand the
    /// nearest fresh tile across the origin's charts, else the nearest.</summary>
    /// <param name="distance2">The squared distance from the viewport
    /// centre in tiles of the tile's zoom.</param>
    /// <param name="tilesPerWorld">2^z, so the charts' tile zooms compare
    /// in world units.</param>
    public void Hold(int origin, TileKey key, double distance2, double tilesPerWorld, bool neverFailed, bool visible)
    {
        var link = _links[origin];
        link.Held = true;
        bool fresh = visible && neverFailed;
        if (visible && link.HeldInView.Add(key) && fresh)
        {
            link.Demand = true;
            link.DemandArrived = true;
        }
        if (!link.Armed) return;
        double distance = distance2 / (tilesPerWorld * tilesPerWorld);
        if (link.Best is null || distance < link.BestDistance)
        {
            link.Best = key;
            link.BestDistance = distance;
        }
        if (fresh && (link.BestFresh is null || distance < link.BestFreshDistance))
        {
            link.BestFresh = key;
            link.BestFreshDistance = distance;
        }
    }

    /// <summary>The pass is over for <paramref name="origin"/>: a demand
    /// that arrived sets the next probe's time (once per pass, not per
    /// tile; a probe in flight takes it into account when it fails), and an
    /// armed origin with a candidate sends its probe. True with the probe
    /// to request.</summary>
    public bool EndPass(int origin, double nowMs, out TileKey probe)
    {
        var link = _links[origin];
        probe = default;
        if (link.DemandArrived)
        {
            link.DemandArrived = false;
            if (link.Probe is null) link.ProbeDueMs = ProbeDue(link, ProbeSpacingMs, nowMs);
        }
        if (!link.Armed || link.Best is not { } nearest) return false;
        // A demand is served only by a tile that made it (fresh, in view);
        // without one the nearest pending tile probes and the demand stays.
        // A demand whose tiles all left the view has nothing to serve it:
        // it clears, so the backoff is not pinned at 30 s.
        if (link.BestFresh is null) link.Demand = false;
        bool served = link.Demand;
        probe = served ? link.BestFresh!.Value : nearest;
        link.Armed = false;
        if (served) link.Demand = false;
        link.Probe = probe;
        link.SentMs = nowMs;
        return true;
    }

    /// <summary>After the pass, an origin still armed found nothing
    /// pending: no wake for it until a tile is held again.</summary>
    public void DisarmUnserved(double nowMs)
    {
        foreach (var link in _links)
        {
            if (!link.Armed) continue;
            link.Armed = false;
            link.Held = false;
            link.Demand = false;
            link.ProbeDueMs = ProbeDue(link, link.ProbeIntervalMs, nowMs);
        }
    }

    /// <summary>The request for <paramref name="key"/> ended without an
    /// answer (cancelled, a stale reply): if it was a probe, the next one
    /// comes at the next 30 s point, not at once.</summary>
    public void ForgetProbe(TileKey key, double nowMs)
    {
        foreach (var link in _links)
            if (link.Probe == key) ProbeLost(link, nowMs);
    }

    /// <summary>Every probe in flight is lost (the context with it).</summary>
    public void LoseProbes(double nowMs)
    {
        foreach (var link in _links) ProbeLost(link, nowMs);
    }

    /// <summary>A visible tile of an offline origin came back pending
    /// without the view bringing it (a context restore, or a failure the
    /// restore forgot): when it is held, it makes no demand. Nothing for an
    /// online origin.</summary>
    public void NoteHeldInView(int origin, TileKey key)
    {
        var link = _links[origin];
        if (link.Offline) link.HeldInView.Add(key);
    }

    /// <summary>A tile held in view is here after all (<see cref="MapFrame.Restore"/>).</summary>
    public void ForgetHeld(int origin, TileKey key) => _links[origin].HeldInView.Remove(key);

    /// <summary>Forgets the held-in-view tiles that left the retained set,
    /// so they are new when they come back.</summary>
    /// <param name="notRetained">The frame's cached predicate (a delegate
    /// made once, so a call allocates nothing).</param>
    public void ForgetUnretained(Predicate<TileKey> notRetained)
    {
        foreach (var link in _links)
            if (link.HeldInView.Count > 0) link.HeldInView.RemoveWhere(notRetained);
    }

    // The spell is over: what the origin held goes out on the frame's
    // next pass.
    private static void EndOffline(Link link)
    {
        link.Offline = false;
        link.Probe = null;
        link.ProbeLevel = 0;
        link.Held = false;
        link.Armed = false;
        link.Demand = false;
        link.DemandArrived = false;
        link.HeldInView.Clear();
    }

    // A probe gone without an answer: the next one at the next 30 s point.
    private void ProbeLost(Link link, double nowMs)
    {
        if (link.Probe is null) return;
        link.Probe = null;
        link.ProbeDueMs = ProbeDue(link, ProbeSpacingMs, nowMs);
    }

    // The next probe: the first point of the `interval` grid at least 30 s
    // after the previous probe was sent, and after now. So probes stay on
    // the grid (they coalesce) and are at least 30 s apart.
    private double ProbeDue(Link link, double interval, double nowMs) =>
        _grid.GridDueFrom(link.SentMs + ProbeSpacingMs, nowMs, interval);

    // One origin's link state.
    private sealed class Link
    {
        // Status 0 failures in a row since its last load or HTTP answer.
        public int ZeroFailures;
        // Down: nothing of it is requested but one probe at ProbeDueMs,
        // sent as Probe; ProbeLevel is the probe backoff level (from 1).
        public bool Offline;
        public int ProbeLevel;
        public double ProbeDueMs;
        public TileKey? Probe;
        // Set for one request pass: its nearest pending tile is the probe.
        public bool Armed;
        // A pending tile of it may be held (not requested, maybe without a
        // retry entry); cleared by a probe pass that finds none.
        public bool Held;
        // The visible tiles held in this offline spell (pruned with the
        // retained set, kept through a context loss, cleared when the
        // spell ends): a visible tile held for the first time is new.
        public readonly HashSet<TileKey> HeldInView = new(64);
        // A fresh visible tile held for the first time is waiting for a
        // probe: the next probe is the nearest such tile, at the next 30 s
        // point. Cleared when a probe of such a tile goes out, when a probe
        // pass finds no such tile in view (they left), or when it finds
        // nothing pending. DemandArrived: since the last
        // pass end (its due time is set once per pass).
        public bool Demand;
        public bool DemandArrived;
        // When the last probe of this spell was sent (-inf: none yet).
        public double SentMs = double.NegativeInfinity;
        // This pass's probe candidates: the nearest pending tile and the
        // nearest fresh visible one, distances in world units squared.
        public TileKey? Best;
        public double BestDistance;
        public TileKey? BestFresh;
        public double BestFreshDistance;

        public double ProbeIntervalMs => Backoff.Delay(ProbeSpacingMs, ProbeLevel, OfflineProbeMaxMs);
    }
}

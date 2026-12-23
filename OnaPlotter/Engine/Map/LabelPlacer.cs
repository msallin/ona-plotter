using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using static OnaPlotter.Engine.Map.Labels.LabelLayout;

namespace OnaPlotter.Engine.Map;

/// <summary>
/// A label <see cref="LabelPlacer"/> shows, positioned relative to its
/// anchor so it rides on the anchor while the camera moves.
/// </summary>
/// <param name="Source">The layer that offered it.</param>
/// <param name="Key">The candidate's <see cref="LabelCandidate.Key"/>.</param>
/// <param name="Priority">The candidate's priority.</param>
/// <param name="Look">The candidate's look, for the atlas entry.</param>
/// <param name="Text">The candidate's text, for the atlas entry.</param>
/// <param name="Anchor">The candidate's anchor in the world copy the camera
/// showed it in (<see cref="WorldWrap.NearView"/>), or as its source placed
/// it (<see cref="AnchorIsPlaced"/>), in the frame
/// <see cref="LabelPlacer.Placed"/> was last composed for; it is recomposed
/// whenever the camera changes, a <see cref="MapCamera.WorldRebased"/>
/// included, so a layer never re-unwraps it.</param>
/// <param name="OffsetX">Left edge of the label, CSS pixels right of the
/// anchor's screen point.</param>
/// <param name="OffsetY">Top edge of the label, CSS pixels below the
/// anchor's screen point.</param>
/// <param name="Width">Label width in CSS pixels.</param>
/// <param name="Height">Label height in CSS pixels.</param>
/// <param name="HasLeader">A Danger label moved off the place its offset
/// and alignment ask for (into the viewport, or clear of another Danger
/// label or a protected symbol). The renderer draws a leader from the
/// anchor to <see cref="LeaderEnd"/>, under the labels and icons, so the
/// helm can tell which target the label names; the placer keeps every
/// lower label off that line (another Danger label may cross it).</param>
/// <param name="IsPending">A label the metrics could not measure (a new
/// text, or the atlas rebuilding): its box is the size it last had, or for
/// a never-dropped label never seen before the look's estimate. The
/// renderer draws the previous texture of the same (source, key) in it, or
/// an empty pill of the look when there is none.</param>
public readonly record struct PlacedLabel(
    ILabelSource Source,
    long Key,
    LabelPriority Priority,
    LabelLook Look,
    string Text,
    WorldPoint Anchor,
    float OffsetX,
    float OffsetY,
    float Width,
    float Height,
    bool HasLeader,
    bool IsPending)
{
    /// <summary>The candidate's <see cref="LabelCandidate.AnchorIsPlaced"/>.</summary>
    public bool AnchorIsPlaced { get; init; }

    /// <summary>Where a leader meets the label: the point of the box
    /// nearest the anchor, relative to the anchor's screen point.</summary>
    public ScreenPoint LeaderEnd => new(
        Math.Clamp(0.0, OffsetX, OffsetX + (double)Width),
        Math.Clamp(0.0, OffsetY, OffsetY + (double)Height));
}

/// <summary>
/// Decides which labels the map shows, in screen-space boxes, most
/// important first, so the helm always reads every Danger label and as
/// many others as fit.
///
/// <para><b>Two stages.</b></para>
/// <list type="bullet">
/// <item><b>Danger, every frame.</b> In every <see cref="Tick"/> in which
/// the camera (<see cref="MapCamera.Version"/>: a pan, zoom, turn, follow
/// fix or resize) or the data (a <see cref="ILabelSource.LabelVersion"/>,
/// the <see cref="ILabelMetrics.MetricsVersion"/>, a source added or
/// removed, <see cref="Invalidate"/>) changed, the Danger stage reserves
/// every protected symbol and places every never-dropped label, Distress
/// (a MOB, a SART, an EPIRB) before Danger (a CPA alarm), for that frame's
/// camera, unbudgeted but capped (the rule and its cost are in
/// <see cref="DangerLabels"/>); it reads only each source's Danger prefix
/// (<see cref="ILabelSource.DangerCount"/>), so its cost follows the alarms,
/// not the crowd of names. Such a label is never dropped while its
/// label, symbol or anchor is on screen, in the world copy it is drawn in
/// (<see cref="LabelLayout.DrawnAnchor"/>).</item>
/// <item><b>Everything else, in a budgeted pass.</b> A pass reads every
/// other label, projects it for the camera of the frame it starts in, starts
/// from that frame's Danger obstacles, and places greedily (see
/// <see cref="LabelPass"/>), at most <see cref="DefaultBudgetMs"/> per
/// Tick, continuing in the next frames until done. A pass once started
/// always completes and is published: nothing aborts it but the one case
/// below, so neither a settle every few frames, a resize every frame nor a
/// source that changes every frame can keep it from finishing.</item>
/// </list>
///
/// <para><b>Scheduling.</b> A new pass starts when no pass is running, the
/// camera or the data changed since the last pass started (or the camera
/// settled, <see cref="MapCamera.BoundsChanged"/>), and
/// <see cref="DefaultMinPassInterval"/> (200 ms, injectable) of frame time
/// has passed since the last pass started. Frame time is the <c>t</c> the
/// host hands <see cref="Tick"/> (JS <c>performance.now()</c>, the clock
/// every frame-driven part of the engine runs on), so a test drives the
/// schedule with plain numbers. The placer schedules itself from the camera's
/// version, so programmatic moves need no <see cref="MapCamera.Settle"/>
/// for labels; a settle only asks for a pass without waiting for a change.
/// While a wanted pass waits for the interval the placer needs no frames:
/// <see cref="NextWorkMs"/> tells the host when to wake.
/// The one discard: a Danger key the Danger stage has not seen before
/// throws the running pass away and starts a new one at once, at most once
/// per published pass, so the lower labels flow around a new MOB quickly
/// without that becoming a way to starve the pass.</para>
///
/// <para><b>What is shown.</b> <see cref="Placed"/> is composed whenever
/// either stage produced something: this frame's Danger labels, then the
/// labels of the last completed pass, each re-projected for this frame's
/// camera and left out if it now collides with a Danger label, a protected
/// symbol or a leader (or its source was removed). Between passes the lower
/// labels ride on their anchors; under a zoom or a turn they may meet each
/// other until the next pass, never a Danger label.</para>
///
/// <para><b>Latency.</b> A Distress or Danger label appears in the frame whose Tick
/// first sees its candidate (or the camera that brings it on screen): one
/// frame, the bound A10a's acceptance can cite as "within 2 frames" with a
/// frame of slack. A lower label follows within
/// <see cref="DefaultMinPassInterval"/> plus one pass, a pass taking
/// ceil(candidates / labels per slice) frames when the budget runs out.</para>
///
/// <para><b>Determinism.</b> The Danger labels of a frame depend only on
/// the candidates, the metrics, the camera of that frame and the Danger
/// labels of the previous run (shown first); a pass result only on the
/// candidates, the metrics, the camera and Danger obstacles of the frame it
/// started in and the previous pass result (kept first), never on where its
/// slices fell; what is shown, only on those two and the frame's camera.</para>
///
/// <para><b>Budget.</b> The budget is the one thing measured on a real
/// clock (the injected tick source; the system clock by default), since it
/// bounds work done inside the frame: the clock starts when
/// <see cref="Tick"/> starts.
/// Not cut short by the budget: the Danger stage, starting a pass (reading,
/// projecting and sorting its candidates, copying the Danger obstacles) and
/// composing <see cref="Placed"/>. The pass then places labels until the
/// Tick has run for the budget, checking the clock every eight labels and
/// placing at least eight, so a slow Danger stage shortens the slice
/// instead of the frame.</para>
///
/// <para><b>Screen space.</b> Anchors are projected through
/// <see cref="MapCamera.WorldToScreen"/> from the world copy the engine
/// draws them in (<see cref="LabelLayout.DrawnAnchor"/>), so the map's bearing moves
/// them, while boxes stay screen-aligned, as labels draw. Everything is in
/// CSS pixels; the renderer rounds each label to the device-pixel grid,
/// which moves a box by at most half a device pixel, and the 2 px gap keeps
/// boxes from overlapping through that at any ratio of 0.5 and above.</para>
///
/// <para>Allocation free after warm-up: arrays, sets and maps grow to the
/// largest scene seen and are reused. Not thread safe; the frame loop owns
/// it.</para>
/// </summary>
public sealed class LabelPlacer : IDisposable
{
    /// <summary>Most time one <see cref="Tick"/> spends before the pass stops
    /// placing for the frame, in milliseconds: a quarter of a 60 Hz frame.</summary>
    public const double DefaultBudgetMs = 4.0;

    /// <summary>Shortest time between the starts of two passes: what bounds
    /// re-placing the lower labels while the camera moves every frame.</summary>
    public static readonly TimeSpan DefaultMinPassInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>Clear space kept between any two boxes, in CSS pixels.</summary>
    public const double GapPx = 2.0;

    /// <summary>Labels placed between two reads of the clock.</summary>
    public const int ClockCheckInterval = LabelPass.ClockCheckInterval;

    private readonly MapCamera _camera;
    private readonly ILabelMetrics _metrics;
    private readonly TimeProvider _budgetClock;
    private readonly long _budgetTicks;
    private readonly double _minIntervalMs;
    private readonly Action<GeoBounds> _onBoundsChanged;
    private readonly List<ILabelSource> _sources = [];
    // Per source, the LabelVersion the Danger stage last read.
    private readonly List<long> _readVersions = [];
    private readonly DangerLabels _danger = new();
    private readonly LabelPass _pass = new();

    private PlacedLabel[] _published = [];
    private int _publishedCount;
    private PlacedLabel[] _composing = [];

    // What the Danger stage and the running or last pass were made for.
    private long _dangerCameraVersion = -1;
    private long _dangerMetricsVersion;
    private bool _dataDirty = true;
    private long _dataEpoch;
    private long _passCameraVersion = -1;
    private long _passDataEpoch = -1;
    private double _lastPassStartMs = double.NegativeInfinity;
    private bool _settled;
    private bool _startNow;
    private bool _discardUsed;
    private bool _disposed;

    /// <summary>Creates a placer for one camera and subscribes to its
    /// <see cref="MapCamera.BoundsChanged"/>; <see cref="Dispose"/>
    /// unsubscribes.</summary>
    /// <param name="camera">The map's camera.</param>
    /// <param name="metrics">Label sizes (the label atlas).</param>
    /// <param name="budgetClock">The tick source the budget is measured on,
    /// and nothing else; the system clock when null.</param>
    /// <param name="budgetMs">Time budget per <see cref="Tick"/>.</param>
    /// <param name="minPassInterval">Shortest frame time between pass
    /// starts; <see cref="DefaultMinPassInterval"/> when null.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="budgetMs"/>
    /// is not a positive finite number, or <paramref name="minPassInterval"/>
    /// is negative.</exception>
    public LabelPlacer(MapCamera camera, ILabelMetrics metrics, TimeProvider? budgetClock = null,
        double budgetMs = DefaultBudgetMs, TimeSpan? minPassInterval = null)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(metrics);
        if (!double.IsFinite(budgetMs) || budgetMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(budgetMs), budgetMs, "the budget must be a positive finite number of milliseconds");
        var interval = minPassInterval ?? DefaultMinPassInterval;
        if (interval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(minPassInterval), interval, "the pass interval must not be negative");
        _camera = camera;
        _metrics = metrics;
        _budgetClock = budgetClock ?? TimeProvider.System;
        _budgetTicks = Math.Max(1, (long)(budgetMs * _budgetClock.TimestampFrequency / 1000.0));
        _minIntervalMs = interval.TotalMilliseconds;
        _onBoundsChanged = _ => _settled = true;
        camera.BoundsChanged += _onBoundsChanged;
    }

    /// <summary>The labels shown: this frame's Danger labels, then those of
    /// the last completed pass still clear of them. Valid until the next
    /// <see cref="Tick"/>.</summary>
    public ReadOnlySpan<PlacedLabel> Placed => _published.AsSpan(0, _publishedCount);

    /// <summary>Bumped whenever <see cref="Placed"/> changes: a label layer
    /// rebuilds its batch on a new value.</summary>
    public long Version { get; private set; }

    /// <summary>True when nothing is left to do: no pass running, and
    /// neither stage behind the camera or the data as of the last
    /// <see cref="Tick"/>.</summary>
    /// <remarks><see cref="NextWorkMs"/> is null exactly then.</remarks>
    internal bool IsComplete => !HasFrameWork() && !PassWanted();

    /// <summary>When the placer next has work, in frame time, as of the
    /// frame at <paramref name="t"/>: <paramref name="t"/> itself when the
    /// next frame has some (a running pass, a discard, a Danger stage behind
    /// the camera or the data, a wanted pass the interval allows), the frame
    /// time from which the interval lets a wanted pass start, or null with
    /// nothing to do. The host asks for the next frame or arms its wake by
    /// it, so a pass the interval holds back costs no frames meanwhile.</summary>
    public double? NextWorkMs(double t) =>
        HasFrameWork() ? t : PassWanted() ? Math.Max(t, _lastPassStartMs + _minIntervalMs) : null;

    /// <summary>Candidates the running pass has not decided yet; 0 when
    /// none is running.</summary>
    internal int DeferredCount => _pass.Deferred;

    /// <summary>Passes completed and published since the placer was made,
    /// for health and the bench (and the tests that pin when a pass
    /// publishes).</summary>
    public long PassesCompleted { get; private set; }

    /// <summary>Labels the last completed pass dropped for a collision.</summary>
    public int DroppedCount => _pass.DroppedCount;

    /// <summary>Labels left out because they are off screen: by the last
    /// completed pass (the label box outside the viewport) and by the
    /// Danger stage (label, symbol and anchor all outside).</summary>
    public int OffscreenCount => _pass.OffscreenCount + _danger.OffscreenCount;

    /// <summary>Lower labels the last completed pass left out because the
    /// metrics had no size for them (one far outside the view is not measured
    /// and counts in <see cref="OffscreenCount"/>).</summary>
    public int UnmeasuredCount => _pass.UnmeasuredCount;

    /// <summary>Danger labels shown at a reused or estimated size, pending
    /// the atlas (<see cref="PlacedLabel.IsPending"/>); for health and the
    /// bench, it should stay at 0 beyond the odd frame.</summary>
    internal int UnmeasuredDanger => _danger.PendingCount;

    /// <summary>Candidates skipped as invalid: in the sources' Danger
    /// prefixes by the last Danger stage, after them by the last completed
    /// pass (which also counts a Danger candidate a source put after its
    /// prefix). Non-zero means a source has a bug.</summary>
    public int InvalidCount => _danger.InvalidCount + _pass.InvalidCount;

    /// <summary>Adds a source; its candidates rank after those of the
    /// sources added earlier, priority for priority.</summary>
    /// <exception cref="InvalidOperationException">It was added already.</exception>
    public void AddSource(ILabelSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_sources.Contains(source)) throw new InvalidOperationException("the label source was added already");
        _sources.Add(source);
        _readVersions.Add(source.LabelVersion);
        _dataDirty = true;
    }

    /// <summary>The sources added, in the order they rank (the glyph atlas
    /// reads their candidates to rasterise them before the placer runs).</summary>
    public int SourceCount => _sources.Count;

    /// <summary>Source <paramref name="index"/> of <see cref="SourceCount"/>.</summary>
    public ILabelSource SourceAt(int index) => _sources[index];

    /// <summary>Removes a source; returns false when it was not added. Its
    /// labels leave <see cref="Placed"/> at the next <see cref="Tick"/> and
    /// are never published again; a running pass is not thrown away.</summary>
    public bool RemoveSource(ILabelSource source)
    {
        int index = _sources.IndexOf(source);
        if (index < 0) return false;
        _sources.RemoveAt(index);
        _readVersions.RemoveAt(index);
        _dataDirty = true;
        return true;
    }

    /// <summary>Places again, for a change no source version or camera
    /// event reports: the Danger stage at the next Tick, a pass as the
    /// schedule allows.</summary>
    public void Invalidate() => _dataDirty = true;

    /// <summary>
    /// Runs once per frame, after the layers updated their data and the
    /// atlas measured new labels: runs the Danger stage if the camera or the
    /// data changed, starts a pass if one is due at frame time
    /// <paramref name="t"/> (ms), places lower labels for the budget, and
    /// composes <see cref="Placed"/>. Returns true when <see cref="Placed"/>
    /// changed (<see cref="Version"/> bumped).
    /// </summary>
    /// <exception cref="ObjectDisposedException">The placer was disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="t"/> is
    /// NaN or infinite.</exception>
    public bool Tick(double t)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!double.IsFinite(t)) throw new ArgumentOutOfRangeException(nameof(t), t, "the frame time must be finite");
        long now = _budgetClock.GetTimestamp();
        bool compose = false;
        bool data = DataChanged();
        if (data || _camera.Version != _dangerCameraVersion)
        {
            if (data) _dataEpoch++;
            RunDanger();
            compose = true;
            if (_danger.SawNewKey && _pass.IsRunning && !_discardUsed)
            {
                _pass.Abort();
                _discardUsed = true;
                _startNow = true;
            }
        }
        if (!_pass.IsRunning && (_startNow || (PassWanted() && t >= _lastPassStartMs + _minIntervalMs)))
        {
            _pass.Start(_camera, _sources, _metrics, _danger);
            _lastPassStartMs = t;
            _passCameraVersion = _camera.Version;
            _passDataEpoch = _dataEpoch;
            _settled = false;
            _startNow = false;
        }
        if (_pass.IsRunning && _pass.Run(_budgetClock, now + _budgetTicks, _sources))
        {
            PassesCompleted++;
            _discardUsed = false;
            compose = true;
        }
        return compose && Compose();
    }

    /// <summary>Unsubscribes from the camera.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _camera.BoundsChanged -= _onBoundsChanged;
    }

    private bool DataChanged()
    {
        if (_dataDirty || _metrics.MetricsVersion != _dangerMetricsVersion) return true;
        for (int i = 0; i < _sources.Count; i++)
        {
            if (_sources[i].LabelVersion != _readVersions[i]) return true;
        }
        return false;
    }

    private bool DangerStale() => _camera.Version != _dangerCameraVersion || DataChanged();

    private bool HasFrameWork() => _pass.IsRunning || _startNow || DangerStale();

    // A pass that showed lower labels pending wants one more: those still
    // unmeasured then were left out of the atlas and go.
    private bool PassWanted() =>
        _passCameraVersion != _camera.Version || _passDataEpoch != _dataEpoch || _settled || _pass.HadPending;

    private void RunDanger()
    {
        // Versions before the candidates: a source that changes while it is
        // read is read again next frame. The rest is marked current only
        // once the run succeeded, so a source that throws is read again.
        for (int s = 0; s < _sources.Count; s++) _readVersions[s] = _sources[s].LabelVersion;
        _dataDirty = true;
        long metricsVersion = _metrics.MetricsVersion;
        long cameraVersion = _camera.Version;
        _danger.Run(_camera, _sources, _metrics);
        _dangerMetricsVersion = metricsVersion;
        _dangerCameraVersion = cameraVersion;
        _dataDirty = false;
    }

    // This frame's Danger labels, then the last pass's labels that are
    // still clear of them at this frame's camera; returns whether that
    // differs from what Placed held.
    private bool Compose()
    {
        var danger = _danger.Placed;
        var lower = _pass.Result;
        int capacity = danger.Length + lower.Length;
        if (_composing.Length < capacity) Array.Resize(ref _composing, Math.Max(capacity, _composing.Length * 2));
        int n = 0;
        foreach (ref readonly var p in danger) _composing[n++] = p;
        if (_camera.IsVisible)
        {
            foreach (ref readonly var p in lower)
            {
                if (!_sources.Contains(p.Source)) continue;
                // Raised to Danger since that pass: one label is enough.
                if (_danger.HasPlaced(p.Source, p.Key)) continue;
                var anchor = LabelLayout.DrawnAnchor(p.Anchor, p.AnchorIsPlaced, _camera);
                var screen = _camera.WorldToScreen(anchor);
                double left = screen.X + p.OffsetX, top = screen.Y + p.OffsetY;
                var padded = Padded(new LabelBox(left, top, left + p.Width, top + p.Height, NoOwner));
                int own = _danger.SymbolOwnerOf(p.Source, p.Key);
                if (_danger.BlocksLower(padded, own)) continue;
                _composing[n++] = p with { Anchor = anchor };
            }
        }
        if (_composing.AsSpan(0, n).SequenceEqual(Placed))
        {
            _composing.AsSpan(0, n).Clear();
            return false;
        }
        _published.AsSpan(0, _publishedCount).Clear();
        (_published, _composing) = (_composing, _published);
        _publishedCount = n;
        Version++;
        return true;
    }
}

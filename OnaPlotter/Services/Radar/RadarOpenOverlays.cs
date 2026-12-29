using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// The overlays open on the chart, and for each what the chart was last given
/// and what it reported of the spoke stream. All that is known of an overlay is
/// one entry, so nothing of it outlives its end.
/// <para><see cref="Ids"/> and <see cref="StreamStates"/> are replaced when they
/// change, and only then.</para>
/// </summary>
internal sealed class RadarOpenOverlays
{
    private readonly Dictionary<string, Overlay> _overlays = new(StringComparer.Ordinal);
    // The overlay whose start is awaiting the chart. It may report before the
    // start returns.
    private string? _startingId;

    /// <summary>The radars whose overlay is open.</summary>
    public IReadOnlySet<string> Ids { get; private set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>What each overlay that is open or opening last reported; see
    /// <see cref="Report"/>.</summary>
    public IReadOnlyDictionary<string, RadarStreamState> StreamStates { get; private set; } =
        new Dictionary<string, RadarStreamState>(StringComparer.Ordinal);

    public bool IsOpen(string id) => Ids.Contains(id);

    public void BeginStart(string id) => _startingId = id;

    public void EndStart() => _startingId = null;

    /// <summary>The chart opened the overlay with this range and antenna
    /// offset.</summary>
    public void Open(string id, int range, RadarAntennaOffset offset)
    {
        var overlay = GetOrAdd(id);
        overlay.IsOpen = true;
        overlay.Range = range;
        overlay.Offset = offset;
        PublishIds();
    }

    /// <summary>Forgets an overlay that ended, or whose start failed.</summary>
    public void Close(string id)
    {
        if (!_overlays.Remove(id, out var overlay)) return;
        if (overlay.IsOpen) PublishIds();
        if (overlay.Stream is not null) PublishStreamStates();
    }

    /// <summary>Forgets every overlay: the chart they were on is gone.</summary>
    public void Clear()
    {
        _overlays.Clear();
        PublishIds();
        PublishStreamStates();
    }

    /// <summary>The overlay is open and the chart has another range.</summary>
    public bool LacksRange(string id, int range) => FindOpen(id) is { } overlay && overlay.Range != range;

    /// <summary>The overlay is open and the chart has another antenna
    /// offset.</summary>
    public bool LacksOffset(string id, RadarAntennaOffset offset) =>
        FindOpen(id) is { } overlay && overlay.Offset != offset;

    /// <summary>The chart took the range. The overlay may have ended while it
    /// did.</summary>
    public void SetRange(string id, int range)
    {
        if (FindOpen(id) is { } overlay) overlay.Range = range;
    }

    /// <summary>The chart took the antenna offset; as
    /// <see cref="SetRange"/>.</summary>
    public void SetOffset(string id, RadarAntennaOffset offset)
    {
        if (FindOpen(id) is { } overlay) overlay.Offset = offset;
    }

    /// <summary>Records the state an overlay reported at
    /// <paramref name="now"/>. False when it is no news.</summary>
    public bool Report(string id, RadarStreamState state, DateTime now)
    {
        // A "closed" from an overlay torn down already must not linger as a
        // state of an overlay that is off.
        if (!IsOpen(id) && id != _startingId) return false;
        var overlay = GetOrAdd(id);
        // A dead stream reports stale or closed, then connecting for the
        // replacement socket: a silent socket the server accepted is
        // replaced at once, one the server closed after a growing backoff.
        // The reconnect alone brings no picture, so the helm's NO DATA
        // chip stays up until spokes flow.
        if (state == RadarStreamState.Connecting
            && overlay.Stream is RadarStreamState.Stale or RadarStreamState.Closed) return false;
        if (overlay.Stream == state) return false;
        overlay.Stream = state;
        overlay.NoHeadingSince = state == RadarStreamState.NoHeading ? now : null;
        PublishStreamStates();
        return true;
    }

    /// <summary>Whether the overlay has been in
    /// <see cref="RadarStreamState.NoHeading"/> without a break since it
    /// reported so at <paramref name="since"/>.</summary>
    public bool IsWithoutHeadingSince(string id, DateTime since) =>
        _overlays.TryGetValue(id, out var overlay) && overlay.NoHeadingSince == since;

    private Overlay? FindOpen(string id) =>
        _overlays.TryGetValue(id, out var overlay) && overlay.IsOpen ? overlay : null;

    private Overlay GetOrAdd(string id)
    {
        if (!_overlays.TryGetValue(id, out var overlay)) _overlays[id] = overlay = new Overlay();
        return overlay;
    }

    private void PublishIds() =>
        Ids = _overlays.Where(o => o.Value.IsOpen).Select(o => o.Key).ToHashSet(StringComparer.Ordinal);

    private void PublishStreamStates()
    {
        var states = new Dictionary<string, RadarStreamState>(StringComparer.Ordinal);
        foreach (var (id, overlay) in _overlays)
        {
            if (overlay.Stream is { } state) states[id] = state;
        }
        StreamStates = states;
    }

    private sealed class Overlay
    {
        /// <summary>False while it only reported from its start.</summary>
        public bool IsOpen;
        public int Range;
        public RadarAntennaOffset Offset;
        public RadarStreamState? Stream;
        public DateTime? NoHeadingSince;
    }
}

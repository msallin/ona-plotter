using OnaPlotter.Engine.Map;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary>A note's popup, from a tap on its pin and from
/// <see cref="NotesRegionsLayer.OpenNotePopupAsync"/>, and its
/// tooltip; live while they show, closed when the note leaves.</summary>
public sealed class NotePopups : IPopupSource, IPopupOpener, IDisposable
{
    /// <summary>From the note's position to the tip: over the pin
    /// (<c>popupAnchor: [0, -26]</c>).</summary>
    public const double GapPx = 26 + PopupGaps.Marker;

    private readonly NotesRegionsLayer _layer;
    // The tooltip last asked for: the mouse moving over one pin asks for the
    // same one again and again.
    private Feature? _lastTooltip;

    public NotePopups(NotesRegionsLayer layer)
    {
        _layer = layer ?? throw new ArgumentNullException(nameof(layer));
        layer.NoteFocused += OnFocused;
    }

    public event Action<IPopupFeature>? Opened;

    public void Dispose() => _layer.NoteFocused -= OnFocused;

    private void OnFocused(long key) => Opened?.Invoke(new Feature(_layer, key, tooltip: false));

    public IPopupFeature? Popup(in HitResult hit, WorldPoint at) =>
        _layer.Notes.TryResolveHit(hit, out _) ? new Feature(_layer, hit.Target.Key, tooltip: false) : null;

    public IPopupFeature? Tooltip(in HitResult hit)
    {
        if (!_layer.Notes.TryResolveHit(hit, out _)) return null;
        if (_lastTooltip?.Key != hit.Target.Key) _lastTooltip = new Feature(_layer, hit.Target.Key, tooltip: true);
        return _lastTooltip;
    }

    private sealed class Feature(NotesRegionsLayer layer, long key, bool tooltip) : IPopupFeature
    {
        private NotePopup? _shown;

        public long Key => key;

        public bool IsTooltip => tooltip;

        public double GapPx => tooltip ? PopupGaps.TooltipRight : NotePopups.GapPx;

        public bool AutoPan => !tooltip;

        public bool TapCloses => true;

        // The layer keeps one record per note until the note changes.
        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            bool shown = layer.Notes.TryGetShown(key, out var now, out world);
            changed = shown && !ReferenceEquals(now, _shown);
            return shown;
        }

        public MapAnchored Content()
        {
            layer.Notes.TryGetShown(key, out var note, out _);
            _shown = note;
            return tooltip ? new NoteTooltip(note.Title) : note;
        }

        public bool Is(IPopupFeature other) => other is Feature f && f.Key == key && f.IsTooltip == tooltip;
    }
}

/// <summary>A region's popup: where it was tapped, or at its focus from
/// <see cref="NotesRegionsLayer.FocusRegionAsync"/>; live while it shows,
/// closed when the region leaves. As on Leaflet (a path's popup), another
/// tap in the region moves it there instead of closing it.</summary>
public sealed class RegionPopups : IPopupSource, IPopupOpener, IDisposable
{
    private readonly NotesRegionsLayer _layer;

    public RegionPopups(NotesRegionsLayer layer)
    {
        _layer = layer ?? throw new ArgumentNullException(nameof(layer));
        layer.RegionFocused += OnFocused;
    }

    public event Action<IPopupFeature>? Opened;

    public void Dispose() => _layer.RegionFocused -= OnFocused;

    private void OnFocused(long key, WorldPoint at) => Opened?.Invoke(new Feature(_layer, key, at));

    public IPopupFeature? Popup(in HitResult hit, WorldPoint at) =>
        _layer.Regions.TryResolveHit(hit, out long key) ? new Feature(_layer, key, at) : null;

    private sealed class Feature(NotesRegionsLayer layer, long key, WorldPoint at) : IPopupFeature
    {
        private RegionPopup? _shown;

        public long Key => key;

        public WorldPoint At => at;

        public double GapPx => PopupGaps.Marker;

        public bool AutoPan => true;

        public bool TapCloses => false;

        // The copy the region is drawn in, which for a point at its end may
        // be another than the one nearest the view's centre.
        public bool AnchorIsPlaced => true;

        // The layer keeps one record per region until the region changes.
        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            world = layer.Regions.Drawn(key, at);
            bool shown = layer.Regions.TryGetShown(key, out var now);
            changed = shown && !ReferenceEquals(now, _shown);
            return shown;
        }

        public MapAnchored Content()
        {
            layer.Regions.TryGetShown(key, out var region);
            _shown = region;
            return region;
        }

        // Another place in the region is another box: it opens there anew.
        public bool Is(IPopupFeature other) => other is Feature f && f.Key == key && f.At == at;
    }
}

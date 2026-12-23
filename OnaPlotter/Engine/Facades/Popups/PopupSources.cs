using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// One feature's popup or tooltip while it shows (<see cref="MapPopupLayer"/>):
/// where it points, what it shows, and whether that changed. Made when it
/// opens; every frame after reads it without allocating.
/// </summary>
public interface IPopupFeature
{
    /// <summary>The feature's position now (any world copy: the layer takes
    /// the one on screen), and whether the content changed since
    /// <see cref="Content"/> was read; false once it left the chart, which
    /// closes the box. Called every frame: one lookup, no allocation.</summary>
    bool TryAnchor(out WorldPoint world, out bool changed);

    /// <summary>Whether <see cref="TryAnchor"/> answers in the world copy
    /// the feature is drawn in, for a point of a long line, which zoomed out
    /// may be on screen twice with the line at one of them. Otherwise the
    /// layer takes the copy on screen.</summary>
    bool AnchorIsPlaced => false;

    /// <summary>A popup: CSS px from the anchor to the tip's point. A
    /// tooltip: from the anchor to the box's side.</summary>
    double GapPx { get; }

    /// <summary>Whether the chart pans to show the whole popup (Leaflet's
    /// <c>autoPan</c>, on by default; the AtoN and POI layers turn it off).
    /// A tooltip never pans.</summary>
    bool AutoPan { get; }

    /// <summary>The box's content; read on open and whenever
    /// <see cref="TryAnchor"/> found it changed.</summary>
    MapAnchored Content();

    /// <summary>Whether the tap this feature was made by closes its popup
    /// when it shows already: Leaflet's bound popups toggle
    /// (<c>_openPopup</c>), but a tap that calls <c>openPopup</c> (an AIS
    /// target's crosses and segment) keeps it. A tooltip never reads it.</summary>
    bool TapCloses { get; }

    /// <summary>Whether <paramref name="other"/> is this box's feature: its
    /// box is kept when it opens again.</summary>
    bool Is(IPopupFeature other);
}

/// <summary>
/// A layer's popups and tooltips: the feature a hit landed on, or null when
/// it is not this source's. A layer with popups adds its source to the
/// popup layer's list in the wiring.
/// </summary>
public interface IPopupSource
{
    /// <summary>The popup for a tap that hit <paramref name="hit"/> at
    /// <paramref name="at"/> (a route or a region opens where it was
    /// tapped), or null.</summary>
    IPopupFeature? Popup(in HitResult hit, WorldPoint at);

    /// <summary>The tooltip for the mouse over, or a finger's tap on,
    /// <paramref name="hit"/>, or null.</summary>
    IPopupFeature? Tooltip(in HitResult hit) => null;
}

/// <summary>A source that opens popups by itself, not from a tap: a focus
/// from the layers panel (<see cref="GlAisLayer.FocusVesselAsync"/>).</summary>
public interface IPopupOpener
{
    /// <summary>Opens the feature's popup, as a tap on it would.</summary>
    event Action<IPopupFeature>? Opened;
}

/// <summary>The gaps between a marker's centre and its popup's tip: Leaflet's
/// popup offset (0, 7) puts the tip's point a pixel above the marker's
/// anchor, as its popup anchor (0, 0) is the marker's centre.</summary>
internal static class PopupGaps
{
    public const double Marker = 1;

    /// <summary>A tooltip right of its marker: Leaflet's offset 10 and the
    /// <c>.leaflet-tooltip-right</c> 6 px margin.</summary>
    public const double TooltipRight = 16;
}

/// <summary>The own boat's popup (<c>ownBoatPopup.js</c>): the last frame's
/// fix when it opened (Leaflet builds it on open), following the boat.</summary>
public sealed class OwnBoatPopups(OwnShipLayer ownShip, GlAisLayer ais) : IPopupSource
{
    public IPopupFeature? Popup(in HitResult hit, WorldPoint at) =>
        ownShip.IsOwnBoat(hit) && ownShip.LastFix is { } fix
            ? new Feature(ownShip, new OwnBoatPopup(fix, ownShip.OwnMmsi, ownShip.OwnCallsign, ais.SignalKBaseUrl))
            : null;

    private sealed class Feature(OwnShipLayer ownShip, OwnBoatPopup content) : IPopupFeature
    {
        public double GapPx => PopupGaps.Marker;

        public bool AutoPan => true;

        public bool TapCloses => true;

        // The last fix projected, and where to: most frames bring none.
        private double _lat = double.NaN, _lon = double.NaN;
        private WorldPoint _world;

        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            changed = false;
            world = default;
            if (ownShip.LastFix is not { } fix) return false;
            if (fix.Lat != _lat || fix.Lon != _lon)
            {
                (_lat, _lon) = (fix.Lat, fix.Lon);
                _world = Projection.ToWorld(fix.Lat, fix.Lon);
            }
            world = _world;
            return true;
        }

        public MapAnchored Content() => content;

        public bool Is(IPopupFeature other) => other is Feature;
    }
}

/// <summary>An AIS target's popup, from a tap on its marker, its crosses or
/// its closest-approach segment (<c>aisLayer.js</c> opens it from each), and
/// from <see cref="GlAisLayer.FocusVesselAsync"/>; live while it shows
/// (the vessel's every push), closed when the vessel leaves.</summary>
public sealed class AisPopups : IPopupSource, IPopupOpener, IDisposable
{
    private readonly GlAisLayer _ais;

    public AisPopups(GlAisLayer ais)
    {
        _ais = ais ?? throw new ArgumentNullException(nameof(ais));
        ais.VesselFocused += OnFocused;
    }

    public event Action<IPopupFeature>? Opened;

    public void Dispose() => _ais.VesselFocused -= OnFocused;

    // The layer holds the vessel it says it focused.
    private void OnFocused(string context) => Opened?.Invoke(new Feature(_ais, context, tapCloses: false));

    public IPopupFeature? Popup(in HitResult hit, WorldPoint at) =>
        _ais.TryResolveHit(hit, out var context, out var part)
            ? new Feature(_ais, context, tapCloses: part == AisHitPart.Marker)
            : null;

    private sealed class Feature(GlAisLayer ais, string context, bool tapCloses) : IPopupFeature
    {
        private AisVesselPayload? _payload;
        private AisVesselStatic? _static;
        private string? _baseUrl;

        public string Context => context;

        public double GapPx => PopupGaps.Marker;

        public bool AutoPan => true;

        public bool TapCloses => tapCloses;

        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            var scene = ais.Scene;
            if (!scene.TryGetSlot(context, out int slot))
            {
                world = default;
                changed = false;
                return false;
            }
            world = scene.Positions[slot];
            changed = !ReferenceEquals(scene.Payload(slot), _payload) || !ReferenceEquals(scene.Static(slot), _static)
                || !ReferenceEquals(ais.SignalKBaseUrl, _baseUrl);
            return true;
        }

        public MapAnchored Content()
        {
            var scene = ais.Scene;
            // The layer closes the box; slot 0 would be another vessel's data.
            if (!scene.TryGetSlot(context, out int slot)) throw new InvalidOperationException($"{context} is not on the chart");
            _payload = scene.Payload(slot);
            _static = scene.Static(slot);
            _baseUrl = ais.SignalKBaseUrl;
            return new AisPopup(_payload, _static, _baseUrl);
        }

        public bool Is(IPopupFeature other) => other is Feature f && string.Equals(f.Context, context, StringComparison.Ordinal);
    }
}

/// <summary>A mark's popup (AtoN, marine POI): the text the controller put in
/// its payload; live while it shows, closed when the mark leaves or its layer
/// is hidden.</summary>
public static class MarkPopups
{
    /// <summary><c>buildAtonPopupHtml</c>.</summary>
    public static IPopupSource Atons(AtonLayer atons)
    {
        ArgumentNullException.ThrowIfNull(atons);
        return new Source<AtonPayload>(atons.TryResolveHit, atons.TryGetShown, a => new AtonPopup(a));
    }

    /// <summary><c>buildMarinePoiPopupHtml</c>.</summary>
    public static IPopupSource MarinePois(MarinePoiLayer pois)
    {
        ArgumentNullException.ThrowIfNull(pois);
        return new Source<MarinePoiPayload>(pois.TryResolveHit, pois.TryGetShown, p => new MarinePoiPopup(p));
    }

    private delegate bool Resolve<T>(in HitResult hit, out T mark);

    private delegate bool Shown<T>(long key, out T mark, out WorldPoint world);

    private sealed class Source<T>(Resolve<T> resolve, Shown<T> tryGet, Func<T, MapAnchored> content) : IPopupSource
        where T : class
    {
        public IPopupFeature? Popup(in HitResult hit, WorldPoint at) =>
            resolve(hit, out _) ? new Feature(this, hit.Target.Key) : null;

        private sealed class Feature(Source<T> source, long key) : IPopupFeature
        {
            private readonly Source<T> _source = source;
            private readonly long _key = key;
            private T? _shown;

            public double GapPx => PopupGaps.Marker;

            // atonLayer.js and marinePoiLayer.js bind theirs with autoPan: false.
            public bool AutoPan => false;

            public bool TapCloses => true;

            // A re-push hands new records; equal ones (a POI's tags compared
            // by reference) are the same mark, as the snapshot diff takes
            // them, and are kept so the next frame compares references only.
            public bool TryAnchor(out WorldPoint world, out bool changed)
            {
                changed = false;
                if (!_source.TryGet(_key, out var mark, out world)) return false;
                if (ReferenceEquals(mark, _shown)) return true;
                changed = !mark.Equals(_shown);
                if (!changed) _shown = mark;
                return true;
            }

            public MapAnchored Content()
            {
                _source.TryGet(_key, out var mark, out _);
                _shown = mark;
                return _source.Build(mark);
            }

            public bool Is(IPopupFeature other) =>
                other is Feature f && f._key == _key && ReferenceEquals(f._source, _source);
        }

        private bool TryGet(long key, out T mark, out WorldPoint world) => tryGet(key, out mark, out world);

        private MapAnchored Build(T mark) => content(mark);
    }
}

/// <summary>A waypoint's popup (a saved waypoint, a cleared MOB, an active
/// MOB) and its tooltip (not an active MOB's, as on Leaflet); live while
/// they show, closed when the pin leaves.</summary>
public sealed class WaypointPopups(WaypointLayer waypoints, OwnShipLayer ownShip) : IPopupSource
{
    // The tooltip last asked for: the mouse moving over one pin asks for the
    // same one again and again.
    private Feature? _lastTooltip;

    public IPopupFeature? Popup(in HitResult hit, WorldPoint at) =>
        waypoints.TryResolveHit(hit, out var info) ? new Feature(waypoints, ownShip, info.Key, tooltip: false) : null;

    public IPopupFeature? Tooltip(in HitResult hit)
    {
        if (!waypoints.TryResolveHit(hit, out var info) || info.IsActive) return null;
        if (_lastTooltip?.Key != info.Key)
            _lastTooltip = new Feature(waypoints, ownShip, info.Key, tooltip: true);
        return _lastTooltip;
    }

    private sealed class Feature(WaypointLayer waypoints, OwnShipLayer ownShip, long key, bool tooltip)
        : IPopupFeature
    {
        private WaypointInfo _shown;
        private string? _shownMmsi;

        public long Key => key;

        public bool IsTooltip => tooltip;

        public double GapPx => tooltip ? PopupGaps.TooltipRight : PopupGaps.Marker;

        public bool AutoPan => !tooltip;

        public bool TapCloses => true;

        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            changed = false;
            if (!waypoints.TryGet(key, out var now, out world) || tooltip && now.IsActive) return false;
            // An active MOB's popup names the own boat's MMSI, which may
            // arrive after the alarm.
            changed = now != _shown
                || now.IsActive && !string.Equals(ownShip.OwnMmsi, _shownMmsi, StringComparison.Ordinal);
            return true;
        }

        public MapAnchored Content()
        {
            waypoints.TryGet(key, out _shown, out _);
            _shownMmsi = ownShip.OwnMmsi;
            var w = _shown;
            if (tooltip) return new WaypointTooltip(w.Id, w.Name, w.Lat, w.Lon);
            return w.IsActive
                ? new MobPopup(w.Id, w.Lat, w.Lon, w.RaisedAt, _shownMmsi)
                : new WaypointPopup(w.Id, w.Name, w.Lat, w.Lon, w.CreatedAtIso, w.IsMob);
        }

        public bool Is(IPopupFeature other) => other is Feature f && f.Key == key && f.IsTooltip == tooltip;
    }
}

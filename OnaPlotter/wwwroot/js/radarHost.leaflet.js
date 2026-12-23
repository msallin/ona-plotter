// Leaflet map host of the radar overlay: puts the painter's canvas on a
// Leaflet map, draws the range rings and reports zoom state. Everything
// engine-specific about the radar lives here; radarLayer.js talks to it
// only through the map-host interface below, so another engine can host
// the same canvas with its own implementation.
//
// Map-host interface (one instance per radar overlay):
//   attach(canvas, lat, lon, rangeM)  put the canvas on the chart as a
//                                     square of side 2 * rangeM centred
//                                     on lat/lon, replacing a canvas
//                                     already attached
//   updateAnchor(lat, lon, rangeM)    move / rescale the attached canvas
//   setRings(spec)                    replace the range rings; null
//                                     removes them. spec = { lat, lon,
//                                     color, rings: [{ radiusM, active }] }
//                                     (inner to outer; `active` is the
//                                     outer ring, the picture's edge)
//   moveRings(lat, lon)               recentre the current rings
//   detach()                          take canvas and rings off the chart
//   dispose()                         detach and drop the map listeners
//   isAlive()                         false once the map is gone
//   isZooming()                       a zoom gesture is in progress
//   onZoomEnd(listener)               call listener() after every zoom
//                                     ends; returns a function that
//                                     unsubscribes it. Any number of
//                                     listeners. Optional: an overlay on
//                                     a host without it still starts, with
//                                     its sub-pixel gate off (radarLayer.js)
//   metresPerPixel(lat)               ground metres per screen pixel
//
// Dependency note: this module uses the global `L` (Leaflet) symbol.
// Leaflet is loaded as a script tag in the host HTML, not as an ES
// module import, which is why there's no `import L from 'leaflet'`
// here. The canvas layer class is built on first use, so importing the
// module needs no Leaflet.
//
// Design:
//   * The canvas sits in its own pane (RADAR_PANE) above the chart
//     overlays and below the vector overlay pane, so routes, the course
//     line and the range rings draw over the sweep, and night mode
//     filters it like the chart tiles.
//   * The canvas is parented directly in that pane by CanvasGeoLayer
//     (below) and only CSS-positioned and scaled; spoke paints never
//     touch the DOM.
//   * Rings are L.circle (radius in metres, projected by Leaflet), each
//     with a distance label at its top.

import { rangeRingLabel } from './format.js';

// Leaflet pane holding the radar canvases. z 350 sits above the chart
// overlays (chartOverlayPane, 260) and the weather radar (weatherPane,
// 250), below overlayPane (400) where routes, the course line and the
// range rings draw.
export const RADAR_PANE = 'radarPane';
const RADAR_PANE_Z_INDEX = '350';

// Metres per CSS pixel at zoom 0 on the equator for Leaflet's
// 256-pixel Web Mercator tiles (equatorial circumference / 256).
const METRES_PER_PIXEL_ZOOM0 = 40_075_016.686 / 256;

// Leaflet's Web Mercator latitude limit (L.Projection.SphericalMercator
// .MAX_LATITUDE); the chart shows nothing beyond it.
const MAX_MERCATOR_LAT = 85.0511287798;

/**
 * Creates the radar canvas pane on `map` if it is missing. The chart
 * page calls it at map creation so night mode, applied before any
 * overlay exists, finds the pane to filter.
 */
export function ensureRadarPane(map) {
    const existing = map.getPane(RADAR_PANE);
    if (existing) return existing;
    const pane = map.createPane(RADAR_PANE);
    pane.style.zIndex = RADAR_PANE_Z_INDEX;
    pane.style.pointerEvents = 'none';
    return pane;
}

/** The map host for one radar overlay on a Leaflet map. */
export function createLeafletRadarHost(map) {
    return new LeafletRadarHost(map);
}

class LeafletRadarHost {
    /** @param {import('leaflet').Map} map */
    constructor(map) {
        this._map = map;
        this._layer = null;
        this._rings = null;
        this._ringCircles = null;
        this._ringLabels = null;

        // A zoom gesture is in progress (zoomstart .. zoomend). The
        // overlay drops spoke frames meanwhile so the main thread is
        // free for Leaflet's zoom animation.
        this._zooming = false;
        this._zoomEndListeners = new Set();
        this._onZoomStart = () => { this._zooming = true; };
        this._onZoomEnd = () => {
            this._zooming = false;
            for (const listener of this._zoomEndListeners) listener();
        };
        map.on('zoomstart', this._onZoomStart);
        map.on('zoomend', this._onZoomEnd);
    }

    /**
     * Whether the map can still take layers. A record whose Leaflet map
     * has been removed (e.g. tearDownAllRadarOverlays didn't run before
     * initMap on a navigate-away-and-back) must not add one: adding a
     * vector layer to a dead map crashes deep in Leaflet's getRenderer
     * with "Cannot read properties of undefined (reading
     * 'appendChild')" because _panes was wiped by map.remove().
     */
    isAlive() {
        const map = this._map;
        if (!map || typeof map.getPanes !== 'function') return false;
        const panes = map.getPanes();
        return !!(panes && panes.overlayPane);
    }

    isZooming() { return this._zooming; }

    /** The overlay re-checks its placement here: an offset under a pixel
     *  at the old zoom can be several at the new one. Returns the
     *  unsubscribe function. */
    onZoomEnd(listener) {
        this._zoomEndListeners.add(listener);
        return () => { this._zoomEndListeners.delete(listener); };
    }

    /** Ground metres one screen pixel covers at the map's zoom, with the
     *  latitude clamped to the Mercator limit as the canvas square is
     *  (cos(90 deg) would make it ~1e-12 m). */
    metresPerPixel(lat) {
        return METRES_PER_PIXEL_ZOOM0 * Math.cos(clampMercatorLat(lat) * Math.PI / 180) / 2 ** this._map.getZoom();
    }

    /** Replace-safe: a canvas layer already here comes off first. The
     *  overlay records the canvas as attached only once this returns,
     *  so after an addTo that threw it attaches again, and the map must
     *  not end up with two layers and two sets of reset listeners. */
    attach(canvas, lat, lon, rangeM) {
        this._removeLayer();
        this._layer = new (canvasGeoLayerClass())(canvas, lat, lon, rangeM);
        this._layer.addTo(this._map);
    }

    updateAnchor(lat, lon, rangeM) {
        this._layer.updateAnchor(lat, lon, rangeM);
    }

    /**
     * Replace the range rings. Visual hierarchy: the outer (active)
     * ring is the picture's edge and is drawn solid + heavier so the
     * helm reads it as "this is what the radar actually sees right
     * now". Inner rings stay dashed + faint as scale marks. Each ring
     * carries a small label at the top (true-north bearing from the
     * centre) showing its distance in nm.
     */
    setRings(spec) {
        this._removeRings();
        if (!spec) return;
        const { lat, lon, color } = spec;
        const group = L.layerGroup();
        const circles = [];
        const labels = [];
        for (const { radiusM, active } of spec.rings) {
            // Stroke from --map-radar-ring (redefined for night
            // mode): the CSS class for SVG, `color` for canvas.
            const c = L.circle([lat, lon], {
                radius: radiusM,
                className: 'radar-ring',
                color,
                weight: active ? 2 : 1,
                opacity: active ? 0.9 : 0.4,
                dashArray: active ? null : '4,5',
                fill: false,
                interactive: false,
                pane: 'overlayPane',
            }).addTo(group);
            circles.push(c);

            // Distance label, anchored at the top of each ring (due
            // true-north from the centre). The active one's font is
            // heavier to match the ring stroke. Class is
            // `radar-ring-label` (NOT `radar-range-label` - the latter
            // exists for the HUD-side range chip).
            const labelLatLng = offsetNorthMetres(lat, lon, radiusM);
            const className = 'radar-ring-label'
                + (active ? ' radar-ring-label--active' : '');
            const labelMarker = L.marker(labelLatLng, {
                icon: L.divIcon({
                    className,
                    html: formatRangeLabel(radiusM),
                    // Anchor the bottom-centre of the label box at the
                    // ring vertex so the text sits ABOVE the ring line,
                    // not crossing it. iconSize must be set for divIcon
                    // even when CSS handles the visual width.
                    iconSize: [60, 18],
                    iconAnchor: [30, 18],
                }),
                interactive: false,
                keyboard: false,
                pane: 'overlayPane',
            }).addTo(group);
            labels.push({ marker: labelMarker, range: radiusM });
        }
        group.addTo(this._map);
        this._rings = group;
        this._ringCircles = circles;
        this._ringLabels = labels;
    }

    /** setLatLng on the existing circles and labels; the text doesn't
     *  change, only the position. */
    moveRings(lat, lon) {
        if (!this._ringCircles) return;
        for (const c of this._ringCircles) c.setLatLng([lat, lon]);
        for (const l of this._ringLabels) {
            l.marker.setLatLng(offsetNorthMetres(lat, lon, l.range));
        }
    }

    detach() {
        this._removeLayer();
        this._removeRings();
    }

    dispose() {
        this.detach();
        this._zoomEndListeners.clear();
        if (this._map && this._onZoomStart) {
            this._map.off('zoomstart', this._onZoomStart);
            this._map.off('zoomend', this._onZoomEnd);
            this._onZoomStart = null;
            this._onZoomEnd = null;
        }
    }

    _removeLayer() {
        if (!this._layer) return;
        this._layer.remove();
        this._layer = null;
    }

    _removeRings() {
        if (!this._rings) return;
        this._rings.remove();
        this._rings = null;
        this._ringCircles = null;
        this._ringLabels = null;
    }
}

/** Latitude clamped to Leaflet's Web Mercator limit. */
function clampMercatorLat(lat) {
    return Math.max(-MAX_MERCATOR_LAT, Math.min(MAX_MERCATOR_LAT, lat));
}

/**
 * Lat/lon `metres` due true-north of (`lat`, `lon`). Used to anchor
 * each range-ring's label at the top of the ring. Spherical-Earth
 * approximation (111_320 m per degree of latitude); accurate enough
 * for label placement at typical radar ranges (< 32 nm) - a label
 * a metre off the ring isn't visible at any plausible zoom.
 */
function offsetNorthMetres(lat, lon, metres) {
    const dLat = metres / 111_320;
    return [lat + dLat, lon];
}

/**
 * Distance label HTML for a radar range ring. The number + unit
 * formatting (decimals + trailing-zero strip) lives in C# (Format
 * .RangeRingLabel) and is mirrored in format.js. Here we wrap the
 * unit suffix in a span so CSS can dim " nm" relative to the digit
 * (the AIS guard ring uses the bare label without the span).
 * Example: 1852 -> "1<span class="radar-ring-label-unit"> nm</span>".
 */
function formatRangeLabel(metres) {
    const label = rangeRingLabel(metres / 1852);
    if (!label) return '';
    return label.replace(/ nm$/, '<span class="radar-ring-label-unit"> nm</span>');
}

// ---------------------------------------------------------------------
// CanvasGeoLayer: minimal Leaflet L.Layer subclass that parents a
// provided <canvas> directly into the radar pane. The canvas is
// positioned + CSS-scaled to occupy a geographic square of
// `rangeMeters * 2` centred on an anchor lat/lon. Pixel writes into
// the canvas show up immediately; we only touch the DOM when the
// anchor / range / map viewport changes.
//
// vs. L.ImageOverlay: ImageOverlay needs a URL and encodes the canvas
// on every `setUrl`. For a 4096x4096 canvas toDataURL costs 10-50 ms
// on the main thread - unacceptable at radar frame rates. This
// layer avoids that entirely.
// ---------------------------------------------------------------------

// Map events after which the canvas is re-placed from scratch.
const RESET_EVENTS = 'zoom zoomend viewreset';

const canvasGeoLayerProps = {
    initialize(canvasEl, lat, lon, rangeMeters) {
        this._canvas = canvasEl;
        this._anchorLat = lat;
        this._anchorLon = lon;
        this._range = rangeMeters;
        // Set once; per-reset we update transform + size.
        canvasEl.style.position = 'absolute';
        canvasEl.style.pointerEvents = 'none';
        // Disable the browser's anti-alias smoothing when the canvas
        // is CSS-scaled to a different display size than its native
        // pixel size - we'd rather have crisp spoke pixels than a
        // blurry upsample.
        canvasEl.style.imageRendering = 'pixelated';
    },

    onAdd(map) {
        this._map = map;
        this._radarPane = ensureRadarPane(map);
        this._radarPane.appendChild(this._canvas);
        // Lets Leaflet's zoom-animation transition carry the canvas
        // along with the tiles instead of snapping it to the end scale.
        if (map._zoomAnimated) this._canvas.classList.add('leaflet-zoom-animated');
        this._cssWidth = null;
        this._cssHeight = null;
        // `zoom` fires on every step of a pinch (touch zoom moves the
        // map without zoomanim), zoomend / viewreset once at the end;
        // zoomanim is the animated-zoom signal that keeps the overlay
        // in step with the tiles' scale animation instead of popping
        // to the new size when it ends.
        map.on(RESET_EVENTS, this._reset, this);
        map.on('zoomanim', this._animateZoom, this);
        this._reset();
        return this;
    },

    onRemove(map) {
        if (this._canvas.parentNode === this._radarPane) this._radarPane.removeChild(this._canvas);
        map.off(RESET_EVENTS, this._reset, this);
        map.off('zoomanim', this._animateZoom, this);
        this._map = null;
        this._radarPane = null;
        return this;
    },

    /** Update the geographic anchor point and/or radar range. Cheap
     *  - just a DOM transform on the canvas element; no repaint
     *  cost because the canvas pixels are already written. */
    updateAnchor(lat, lon, rangeMeters) {
        this._anchorLat = lat;
        this._anchorLon = lon;
        this._range = rangeMeters;
        this._reset();
    },

    _reset() {
        if (!this._map) return;
        const bounds = this._geoBounds();
        const topLeft = this._map.latLngToLayerPoint(bounds.getNorthWest());
        const bottomRight = this._map.latLngToLayerPoint(bounds.getSouthEast());
        const size = bottomRight.subtract(topLeft);
        L.DomUtil.setPosition(this._canvas, topLeft);
        // The size changes with range and zoom, and by a rounding
        // pixel as the anchor moves; skipping the unchanged writes
        // spares most fixes a style recalc.
        if (size.x !== this._cssWidth) {
            this._cssWidth = size.x;
            this._canvas.style.width = `${size.x}px`;
        }
        if (size.y !== this._cssHeight) {
            this._cssHeight = size.y;
            this._canvas.style.height = `${size.y}px`;
        }
    },

    // Leaflet's zoom-in-progress signal. Set a transform that
    // matches what the tilePane is doing so the overlay scales
    // + pans in step rather than jumping at zoomend. The math
    // mirrors L.ImageOverlay._animateZoom.
    _animateZoom(ev) {
        const bounds = this._geoBounds();
        const scale = this._map.getZoomScale(ev.zoom);
        const offset = this._map._latLngBoundsToNewLayerBounds(bounds, ev.zoom, ev.center).min;
        L.DomUtil.setTransform(this._canvas, offset, scale);
    },

    _geoBounds() {
        // Flat-earth square around the anchor, side = 2 * range, with
        // the longitude step corrected by cos(lat). The cosine heads for
        // 0 at the poles (it is 6e-17, not 0, at 90 degrees, so no
        // `|| 1` fallback ever fires there), which would make the square
        // trillions of degrees wide; it is taken at the latitude clamped
        // to MAX_MERCATOR_LAT instead, where it is still 0.086.
        const lat = clampMercatorLat(this._anchorLat);
        const metresPerDegLat = 111_320;
        const metresPerDegLon = 111_320 * Math.cos(lat * Math.PI / 180);
        const dLat = this._range / metresPerDegLat;
        const dLon = this._range / metresPerDegLon;
        return L.latLngBounds(
            [this._anchorLat - dLat, this._anchorLon - dLon],
            [this._anchorLat + dLat, this._anchorLon + dLon],
        );
    },
};

let CanvasGeoLayer = null;

/** The L.Layer subclass, built once Leaflet is needed. */
function canvasGeoLayerClass() {
    CanvasGeoLayer ??= L.Layer.extend(canvasGeoLayerProps);
    return CanvasGeoLayer;
}

// Exposed for tests; not part of the public interop API.
export const _internal = { canvasGeoLayerProps, MAX_MERCATOR_LAT };

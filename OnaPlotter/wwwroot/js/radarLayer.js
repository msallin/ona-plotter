// Leaflet layer that paints Signal K Radar v3.1 spoke data onto a
// canvas anchored at own-boat position, scaled to the radar's
// current range.
//
// Dependency note: this module uses the global `L` (Leaflet)
// symbol (L.Layer, L.latLngBounds, L.circle, ...). Leaflet is loaded as a
// script tag in the host HTML, not as an ES module import, which
// is why there's no `import L from 'leaflet'` here.
//
// Design:
//   * One canvas per radar, sized maxSpokeLen/2 square, attached
//     directly to the radar pane (RADAR_PANE) via a custom L.Layer (see
//     CanvasGeoLayer at the bottom of this file). The canvas IS the
//     displayed pixels; no toDataURL / blob / imageOverlay dance,
//     which would cost 10-50 ms per reposition on the main thread.
//     The overlay is CSS-scaled down to roughly screen pixels anyway,
//     so a canvas radius of a quarter of maxSpokeLen loses no visible
//     detail, keeps memory at the ImageData plus a 4-byte spoke stamp
//     per pixel (2 MB at maxSpokeLen 1024) and keeps the per-frame
//     putImageData upload small on Pi-class helms.
//   * Geometry is per spoke: the canvas radius stands for `range`
//     metres (the wire range once a spoke carried one, else the
//     control range C# pushed), and each spoke's cell r sits at
//     r * spoke.range / spoke.data.length. A radar whose spokes are
//     shorter than maxSpokeLen, or whose range changes mid-batch,
//     paints every echo at its true distance. A change of wire range
//     clears the picture and moves the rings; a change of spoke length
//     alone doesn't (the scale is per spoke, so same-range spokes of
//     different lengths share one picture).
//   * Each painted ray takes one cos/sin pair and walks the canvas
//     radius pixel by pixel. Several range cells fall on one pixel
//     along a ray; the cell with the highest legend priority wins
//     (target border > doppler > strongest normal > history / rain),
//     so a one-cell echo survives the reduction. Between spokes the
//     later echo wins.
//   * Spoke stamp: every pixel remembers the sequence number of the
//     spoke that last painted an echo there (revolution * spokes +
//     bow-relative angle, monotonic across the bow seam). A "no echo"
//     byte clears a pixel only when that echo is more than half a
//     revolution old, so the dozens of neighbouring spokes sharing a
//     pixel near the centre never erase each other, while the same
//     bearing one revolution later does.
//   * Each spoke paints its whole angular width as a wedge of rays at
//     most half a pixel apart at the rim, so coarse radars (or a canvas
//     whose circumference exceeds the spoke count) leave no comb. The
//     cell reduction runs once per radius for all rays of a wedge.
//   * Sparse radars (hasSparseSpokes) widen the wedge back over the
//     short gap to the previous received spoke, capped at 1/32 of a
//     revolution so a dropped frame never smears one spoke across the
//     picture.
//   * putImageData uploads are rAF-coalesced: the spoke painter
//     mutates the ImageData buffer immediately, but the GPU upload
//     of the accumulated dirty rect is deferred to the next animation
//     frame. Decouples upload traffic from the WS message rate
//     (~50 Hz on a typical radar) and caps it at the display refresh.
//   * North-up needs a true heading. Per spoke: the wire `bearing`
//     when the helm trusts it (useWireBearing); else `angle` plus own
//     true heading; else the wire `bearing` (the server knows a true
//     heading we lack); else the spoke is not painted, the picture is
//     cleared and the overlay reports `noHeading`. A magnetic heading,
//     COG or 0 would rotate every echo off its charted object.
//   * Placing it needs a position: the spokes' antenna fix, else own
//     boat (none while C# reports the fix stale). Without either the
//     canvas leaves the chart and the overlay reports `noFix`.
//   * Pixel bytes are looked up in a Uint8ClampedArray of length 256
//     (one RGBA quad per byte value), built once from the legend.
//     Every normal return paints its legend colour; the helm's clutter
//     filter hides the bytes below the legend's mediumReturn.
//   * Canvas and rings move only when the anchor position or the
//     range changes, coalesced into one animation frame. Heading is
//     read at paint time, so a heading-only change touches no DOM.
//   * A picture never outlives its data: a socket close, a page
//     pause, or 5 s without a spoke on an open socket clears the
//     canvas. Each overlay reports its stream state (connecting, live,
//     stale, closed, noHeading, noFix; dropped when a failing map takes it
//     down) to C# through cfg.host.
//   * Each socket counts frames, accepted and refused spokes and the
//     last refusal reason (integers, reset per socket, no per-frame
//     logging). Its close (info) and a silent-socket replacement (warn)
//     log them, so console output tells why a socket churns.
//   * A socket the server closes as too slow (1008) after delivering
//     spokes keeps the picture and state and reopens after 500 ms;
//     the stale watchdog still blanks it 5 s after the last spoke.
//   * The canvas sits in its own pane above the chart overlays and
//     below the vector overlay pane, so routes, the course line and
//     the range rings draw over the sweep, and night mode filters it
//     like the chart tiles.
//   * The canvas and rings centre on the antenna position the spokes
//     carry (lat/lon) while they carry a plausible one, else on
//     own-boat position.
//
// Scope for MVP:
//   * No Web Worker. If perf requires, switching to a worker with
//     OffscreenCanvas is a local refactor - the public surface
//     (enableRadar / disableRadar / setBoatState / setRadarRange)
//     stays the same.
//   * Doppler / history / target borders all paint at the legend's
//     configured colours, not semantic palettes.

/** @typedef {import('./radarProtobuf.js').Spoke} Spoke */

import { decodeRadarMessage } from './radarProtobuf.js';
import { rangeRingLabel } from './format.js';

// Fallback legend for servers that don't ship one in their
// capabilities response. Matches a typical recreational radar
// palette. 0 transparent, 1-4 blue, 5-9 green, 10-15 red (weak ->
// strong returns), 16 target
// outline (grey), 17 doppler approaching (yellow), 18 doppler
// receding (pale blue), 19+ history trails (fading white -> grey).
const DEFAULT_LEGEND_PIXELS = (() => {
    const p = new Array(256).fill(null);
    const set = (i, hex) => { p[i] = hex; };
    set(0, '#00000000');
    for (let i = 1; i <= 4;  i++) set(i, '#0000c8ff');
    for (let i = 5; i <= 9;  i++) set(i, '#00c800ff');
    for (let i = 10; i <= 15; i++) set(i, '#c80000ff');
    set(16, '#c8c8c8ff');         // target border
    set(17, '#c8c800ff');         // doppler approaching
    set(18, '#90d0f0ff');         // doppler receding
    // History / trails fade from white to near-black.
    for (let i = 19; i < 256; i++) {
        const t = Math.min(1, (i - 19) / (256 - 19));
        const v = Math.round(255 * (1 - 0.7 * t));
        set(i, `#${v.toString(16).padStart(2, '0').repeat(3)}ff`);
    }
    return p;
})();

// Legend pixel type of each fallback palette entry, so the cell
// reduction ranks fallback bytes the same way as a server legend.
function defaultPixelType(index) {
    if (index === 16) return 'targetBorder';
    if (index === 17) return 'dopplerApproaching';
    if (index === 18) return 'dopplerReceding';
    if (index >= 19) return 'history';
    return 'normal';
}

// First non-weak byte of the fallback palette (1-4 are the weak blue
// ramp); the clutter filter hides bytes below it.
const DEFAULT_MEDIUM_RETURN = 5;

// Largest gap between two received spokes, as a fraction of a
// revolution, that the sparse-radar fill bridges. A larger jump is a
// dropped frame or a heading step, not a sweep gap; filling it would
// repaint a wide wedge with one spoke's data.
const MAX_SPARSE_FILL_FRACTION = 1 / 32;

// Largest gap (canvas pixels) between neighbouring rays at a wedge's
// rim. Rays one pixel apart still miss ~1 % of the pixels inside the
// disk (a unit lattice can straddle a pixel); half a pixel leaves none.
const SUBRAY_SPACING_PX = 0.5;

// Spokes carry the antenna position at radar rate (up to ~50 frames a
// second). Moving the canvas and the rings for each would redraw the
// vector renderer at that rate under way, so an antenna move alone
// repositions only once it amounts to a screen pixel at the current
// zoom, and at most every ANTENNA_REPOSITION_MIN_MS. A boat fix
// repositions as before and picks up the latest antenna position.
const ANTENNA_REPOSITION_MIN_MS = 250;

// Metres per CSS pixel at zoom 0 on the equator for Leaflet's
// 256-pixel Web Mercator tiles (equatorial circumference / 256).
const METRES_PER_PIXEL_ZOOM0 = 40_075_016.686 / 256;

// Largest distance (metres) between the spokes' antenna position and
// own boat that is believed. Both come from the same navigation feed,
// so a larger gap means a stale or simulated radar position.
const ANTENNA_MAX_OFFSET_METRES = 100;

// No spoke for this long on a socket (open, or still in its handshake)
// clears the picture and reports `stale`. A radar turns at 12-48 RPM,
// so 5 s is at least one full revolution missed.
const STALE_MS = 5000;

// A socket that stays silent for this long - accepted by the server, or
// still in a handshake that never completes - is replaced by a fresh
// one at once: a half-open link (wifi roam, a relay that died without a
// FIN) never fires `close`, and a handshake on a dead link only gives
// up at the browser's TCP timeout (75-120 s). A warming radar sends no
// spokes either, yet its open socket is what tells mayara someone
// watches the antenna (AutoStandby holds a watched radar up), so the
// replacement opens without a backoff gap and the receiver stays
// attached, bar the handshake, until transmit begins.
const DEAD_SOCKET_MS = 30_000;

// How often the shared watchdog looks for stale overlays.
const WATCHDOG_INTERVAL_MS = 1000;

// Close code signalk-server's binary stream manager sends when the
// client falls behind (ws.bufferedAmount above 256 KB for more than 30
// frames in a row: "Client cannot keep up with data rate"), e.g. on a
// slow relay. Spokes were flowing, so the server is fine: the overlay
// keeps its picture and state and reopens after THROUGHPUT_REOPEN_MS,
// without the backoff, while each socket keeps delivering spokes.
const CLOSE_TOO_SLOW = 1008;
const THROUGHPUT_REOPEN_MS = 500;

// Why the current socket's last refused spoke (or frame) painted
// nothing; named in the close / replace logs so a churning socket says
// whether spokes arrived and why they never reached the canvas.
const REJECT = Object.freeze({
    decode: 'decode error',
    emptyFrame: 'frame without spokes',
    emptyData: 'empty data',
    angle: 'angle out of range',
    noHeading: 'no heading',
});

// Leaflet pane holding the radar canvases. z 350 sits above the chart
// overlays (chartOverlayPane, 260) and the weather radar (weatherPane,
// 250), below overlayPane (400) where routes, the course line and the
// range rings draw.
export const RADAR_PANE = 'radarPane';
const RADAR_PANE_Z_INDEX = '350';

// Per-radar runtime state. Keyed by radar id.
const activeRadars = new Map();

// Shared boat state (lat, lon, headingRad). Updated by setBoatState;
// each active radar reads it at paint / reposition time.
//
// CRITICAL: `headingRad` here must be TRUE-NORTH (not magnetic), or
// null when no true heading is known. The canvas is anchored to a
// true-north chart, and `_spokeIndex` adds this value to the spoke's
// bow-relative `angle` to produce the canvas index. Feeding a magnetic
// heading rotates every spoke by the local magnetic variation. The C#
// side passes `HeadingTrueResolved` (see NavigationData: true, or
// magnetic + variation, else null).
let boatState = { lat: null, lon: null, headingRad: null };

// Interval handle of the stale watchdog; runs only while an overlay
// exists.
let watchdogTimer = null;

// Range-ring overlay config. Helm-toggleable: when enabled, every
// active radar overlay paints `count` concentric circles centred on
// own boat at evenly-spaced fractions of the radar's current range
// (1/N, 2/N, ..., N/N). Default-on, default 4 rings; the C# side
// pushes the helm-set values via setRangeRingsConfig at init + on
// settings change. When disabled the per-overlay rings group is
// torn down on the next refresh.
let ringsEnabled = true;
let ringsCount = 4;

// Helm-side bearing trim in degrees, added to every spoke's canvas
// index. Default 0. The radar's own `bearingAlignment` control is
// applied by the radar firmware to its azimuth encoder before the
// spoke leaves the antenna, so the wire `angle` is already
// bow-relative-corrected and we don't read that control here.
// This trim is the helm's residual fine-tune knob: dial the picture
// into alignment from the plotter Settings page if a hair-off remains.
// Module-scoped because it's a per-helm preference applied to every
// active overlay; setRadarBearingCorrection walks active overlays so
// a live edit takes effect on the next sweep.
let helmBearingCorrectionDeg = 0;

// Page hidden: sockets stay closed, including for overlays enabled
// while hidden, until setRadarPaused(false).
let radarPaused = false;

// Helm's "Hide weak radar returns" setting. Off by default: weak
// returns are often exactly the small craft and buoys at range.
// setRadarClutterFilter applies it to every overlay; a start config's
// `clutterFilter` overrides it for that overlay.
let clutterFilterEnabled = false;

// Range-ring stroke, from the --map-radar-ring token (leafletInterop
// reads it at map init and after every theme / night-mode change).
// The SVG renderer also takes it from the .radar-ring CSS class; the
// canvas renderer slow helms use only knows the `color` option.
let ringColor = '#94a3b8';

/**
 * Update the global range-rings configuration. Refreshes every
 * active radar overlay so the helm sees the new rings (or their
 * absence) on the next render tick.
 */
export function setRangeRingsConfig(enabled, count) {
    ringsEnabled = !!enabled;
    // Clamp to a sane range - below 1 there's nothing to draw, above
    // 8 the chart turns into a bullseye. The Settings UI offers 1-6
    // anyway.
    const n = Number(count);
    ringsCount = Number.isFinite(n) ? Math.max(1, Math.min(8, Math.round(n))) : 4;
    refreshAllRangeRings();
}

/** New range-ring colour (CSS colour string); rebuilds the rings of
 *  every overlay when it changed. */
export function setRadarRingColor(color) {
    if (typeof color !== 'string' || color === '' || color === ringColor) return;
    ringColor = color;
    refreshAllRangeRings();
}

function refreshAllRangeRings() {
    for (const [id, rec] of [...activeRadars]) {
        // Defensive: skip records whose Leaflet map has been removed
        // (e.g. tearDownAllRadarOverlays didn't run before initMap on a
        // navigate-away-and-back). Adding a vector layer to a dead map
        // crashes deep in Leaflet's getRenderer with
        // "Cannot read properties of undefined (reading 'appendChild')"
        // because _panes was wiped by map.remove().
        if (!rec.map || typeof rec.map.getPanes !== 'function') continue;
        const panes = rec.map.getPanes();
        if (!panes || !panes.overlayPane) continue;
        try { rec.refreshRangeRings(); }
        catch (e) {
            // Last-resort: a refresh that throws shouldn't break the
            // helm's chart. Log + drop the dead record so subsequent
            // iterations skip it.
            console.warn('[radar] refreshRangeRings threw; dropping overlay', e);
            // `dropped` tells C# the overlay is gone: it forgets it and
            // reopens it while the radar transmits.
            rec._setState('dropped');
            try { rec.destroy(); } catch (_) { /* already gone */ }
            activeRadars.delete(id);
        }
    }
    syncWatchdog();
}

/**
 * Enable the radar overlay for one radar. Safe to call twice with
 * the same id (second call is a no-op).
 *
 * @param {object} deps                 Shared Leaflet + map refs from leafletInterop.
 * @param {import('leaflet').Map} deps.map
 * @param {object} cfg
 * @param {string} cfg.radarId
 * @param {string} cfg.spokeDataUrl     Absolute ws:// URL
 * @param {number} cfg.spokesPerRevolution
 * @param {number} cfg.maxSpokeLength
 * @param {number} cfg.range            Current radar range in metres.
 * @param {object} [cfg.legend]         RadarLegend from /capabilities.
 * @param {number} [cfg.opacity]        0..1 overlay opacity; default 0.75.
 *                                      0.75 was chosen as a balance:
 *                                      strong returns are clearly
 *                                      visible against the chart, but
 *                                      underlying coastlines and depth
 *                                      contours remain legible through
 *                                      the sweep. Users who want
 *                                      pure-radar visibility can push
 *                                      to 1.0 via the layers UI.
 * @param {boolean} [cfg.useWireBearing] Default false. When true, the
 *                                      wire `bearing` wins over own
 *                                      heading. Mayara sends
 *                                      `bearing = heading + angle` from
 *                                      the radar's own heading input or
 *                                      SK's true heading, and omits it
 *                                      without either; the radar's input
 *                                      may be magnetic, so by default
 *                                      own true heading wins and the
 *                                      bearing is only the fallback.
 * @param {boolean} [cfg.hasSparseSpokes] The radar sends fewer spokes
 *                                      than spokesPerRevolution; short
 *                                      gaps are filled.
 * @param {boolean} [cfg.clutterFilter] Hide normal returns below the
 *                                      legend's mediumReturn. Defaults
 *                                      to the setRadarClutterFilter value.
 * @param {{invokeMethodAsync: Function}} [cfg.host] DotNetObjectReference
 *                                      receiving OnSpokeStreamState
 *                                      (radarId, state) on every change.
 * @returns {boolean} true: the overlay exists (created now or already
 *                    active); C# records it as running only then.
 */
export function enableRadarOverlay(deps, cfg) {
    const existing = activeRadars.get(cfg.radarId);
    if (existing) {
        // C# forgets the stream state of a start it saw fail; tell it
        // again where this overlay stands.
        existing._reportState();
        return true;
    }
    const rec = new RadarOverlay(deps.map, cfg);
    activeRadars.set(cfg.radarId, rec);
    rec.paused = radarPaused;
    try {
        rec.connect();
    } catch (err) {
        // C# sees the start fail; leave no socket or record behind it.
        activeRadars.delete(cfg.radarId);
        try { rec.destroy(); } catch (_) { /* already gone */ }
        throw err;
    } finally {
        syncWatchdog();
    }
    return true;
}

/** Tear down a radar overlay by id. No-op if not active. Reports no
 *  state: C# stopped it and already forgot its stream state. */
export function disableRadarOverlay(radarId) {
    const rec = activeRadars.get(radarId);
    if (!rec) return;
    rec.destroy();
    activeRadars.delete(radarId);
    syncWatchdog();
}

/**
 * Tear down EVERY active radar overlay. Called from
 * leafletInterop.initMap before it calls map.remove() so that
 * stale records pointing at a destroyed Leaflet map don't survive
 * a navigate-away-and-back. Without this, a follow-up
 * setRangeRingsConfig() call iterates active records, calls
 * rec.refreshRangeRings(), and tries to add a layer to the OLD
 * (already-removed) map - whose _panes.overlayPane is now undefined,
 * surfacing as "Cannot read properties of undefined (reading
 * 'appendChild')" deep in Leaflet's getRenderer + crashing the
 * Blazor renderer on the way out.
 *
 * destroy() is best-effort: each record's teardown is wrapped so
 * one failed cleanup can't strand the rest.
 */
export function tearDownAllRadarOverlays() {
    for (const rec of activeRadars.values()) {
        try { rec.destroy(); } catch (_) { /* already gone */ }
    }
    activeRadars.clear();
    syncWatchdog();
}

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

// One interval for all overlays: started with the first, stopped with
// the last, so an idle chart runs no timer.
function syncWatchdog() {
    if (activeRadars.size > 0 && watchdogTimer === null) {
        watchdogTimer = setInterval(checkAllStale, WATCHDOG_INTERVAL_MS);
    } else if (activeRadars.size === 0 && watchdogTimer !== null) {
        clearInterval(watchdogTimer);
        watchdogTimer = null;
    }
}

function checkAllStale() {
    const now = performance.now();
    for (const rec of activeRadars.values()) rec.checkStale(now);
}

/**
 * Helm flipped the "Trust wire bearing" opt-in. Updates every
 * active overlay so the next sweep applies the new index path
 * without needing a disable/re-enable round-trip. Newly-enabled
 * overlays continue to pick up their initial value from the
 * enableRadarOverlay cfg.
 */
export function setRadarUseWireBearing(value) {
    const v = !!value;
    for (const rec of activeRadars.values()) rec.useWireBearing = v;
}

/**
 * Helm dialled the bearing trim. In degrees, -180..180; clamped.
 * Updates every active overlay so the picture re-rotates on the
 * next sweep - lets the helm tune visually against the chart and
 * see the result without an overlay teardown / rebuild. Newly-
 * enabled overlays pick up the latest value via _updateTotalAlignment
 * in their constructor.
 */
export function setRadarBearingCorrection(deg) {
    const v = Number(deg);
    helmBearingCorrectionDeg = Number.isFinite(v) ? Math.max(-180, Math.min(180, v)) : 0;
    for (const rec of activeRadars.values()) rec._updateTotalAlignment();
}

/**
 * Helm flipped "Hide weak radar returns". Rebuilds every overlay's
 * palette; already painted weak echoes clear as the sweep passes.
 */
export function setRadarClutterFilter(enabled) {
    clutterFilterEnabled = !!enabled;
    for (const rec of activeRadars.values()) rec.setClutterFilter(clutterFilterEnabled);
}

/** Update the control range (metres) C# knows for a radar. It sizes
 *  the canvas only until the first spoke reports a wire range. */
export function setRadarRange(radarId, range) {
    const rec = activeRadars.get(radarId);
    if (!rec) return;
    rec.setRange(range);
}

/** Update own-boat position and true heading (radians; null or
 *  absent = no true heading, see boatState). Called from
 *  leafletInterop.updatePosition on every frame. Only a position change
 *  moves the overlays; heading is read per spoke at paint time. */
export function setBoatState(lat, lon, headingRad) {
    const moved = boatState.lat !== lat || boatState.lon !== lon;
    boatState.lat = lat;
    boatState.lon = lon;
    boatState.headingRad = Number.isFinite(headingRad) ? headingRad : null;
    if (!moved) return;
    for (const rec of activeRadars.values()) rec.onBoatStateChanged();
}

/**
 * Closes (true) or reopens (false) every overlay's spoke socket. The
 * page calls it on visibilitychange: a backgrounded tab would otherwise
 * keep receiving and decoding several MB/min of spokes nobody sees.
 * A paused overlay is cleared, so the page comes back to a blank
 * canvas rather than a picture from before it was hidden.
 */
export function setRadarPaused(paused) {
    radarPaused = !!paused;
    for (const rec of activeRadars.values()) {
        if (radarPaused) rec.pause();
        else rec.resume();
    }
}

/** Debug/tests: expose how many overlays are live. */
export function getActiveRadarCount() { return activeRadars.size; }

// ---------------------------------------------------------------------

// ---------------------------------------------------------------------
// Helpers used by the range-ring rendering. Kept module-scoped so
// they're shared across overlays + tested implicitly by the rendering
// (no per-radar state inside).
// ---------------------------------------------------------------------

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
 */
function formatRangeLabel(metres) {
    const label = rangeRingLabel(metres / 1852);
    if (!label) return '';
    return label.replace(/ nm$/, '<span class="radar-ring-label-unit"> nm</span>');
}

class RadarOverlay {
    /**
     * @param {import('leaflet').Map} map
     * @param {object} cfg
     */
    constructor(map, cfg) {
        this.map = map;
        this.radarId = cfg.radarId;
        this.spokeDataUrl = cfg.spokeDataUrl;
        this.spokes = cfg.spokesPerRevolution;
        this.maxSpokeLen = cfg.maxSpokeLength;
        // Geographic radius (metres) of the canvas: the wire range once
        // a spoke carried one, else the control range from C#.
        this.range = cfg.range || 1000;
        // Range (metres, of the last cell) of the last spoke that
        // carried one; 0 until the first one arrives.
        this.wireRange = 0;
        this.hasSparseSpokes = !!cfg.hasSparseSpokes;
        this.opacity = cfg.opacity ?? 0.75;
        // Off by default: the wire `bearing` may come from the radar's
        // own heading input, which can be magnetic; own true heading
        // wins and the bearing is the fallback (see computeSpokeIndex).
        this.useWireBearing = !!cfg.useWireBearing;
        // Helm-side bearing trim, in spoke units. The radar's own
        // installation bearing alignment is applied by the radar
        // firmware to its azimuth encoder, so the wire `angle` is
        // already bow-relative-corrected and the wire `bearing` is
        // already (heading_true + angle); no client-side reading of
        // the bearingAlignment control is needed. This field captures
        // only the residual helm-tunable trim from Settings, refreshed
        // whenever the helm changes the value via setRadarBearingCorrection.
        // _spokeIndex reads this single field per spoke so the painter
        // avoids a per-spoke add+round.
        this.totalAlignmentSpokes = 0;
        this._updateTotalAlignment();

        // Canvas side = maxSpokeLen / 2: a full-length spoke puts four
        // range cells on each pixel. The overlay is CSS-scaled to
        // ~600 px on screen at typical helm zoom, so finer polar
        // resolution is invisible while memory and the per-frame
        // putImageData upload would grow fourfold. The size is rounded
        // down to an even number so the centre is a pixel corner;
        // Math.max guards a provider reporting a tiny maxSpokeLen.
        this.canvasSize = Math.max(2, (this.maxSpokeLen >> 2) << 1);
        // The polar origin is the exact canvas centre: pixel p along a
        // ray samples distance p + 0.5, so the east and west halves are
        // mirror images and the outermost pixel ring is painted.
        this.canvasRadius = this.canvasSize / 2;
        this.canvas = document.createElement('canvas');
        this.canvas.width = this.canvasSize;
        this.canvas.height = this.canvasSize;
        // Default 2D context (GPU-backed where available). We never
        // call getImageData on this canvas - the paint loop writes
        // into an offline ImageData buffer and uploads via
        // putImageData - so willReadFrequently would force software
        // compositing for no benefit, making every map pan / zoom
        // CPU-route the full ImageData through the main thread.
        this.ctx = this.canvas.getContext('2d');
        this.ctx.imageSmoothingEnabled = false;
        // Transparent backdrop: we putImageData so every pixel starts
        // at 0 alpha until a spoke paints over it.
        this.imageData = this.ctx.createImageData(this.canvasSize, this.canvasSize);

        // Uint32 view over the same RGBA buffer: the paint loop writes
        // one 32-bit word per pixel. The byteOffset+length form is
        // defensive in case the runtime puts the data somewhere other
        // than offset 0 of its buffer. Every supported browser is
        // little-endian, so the palette's identical layout makes
        // byteToRgba32[b] a valid pixel value as-is.
        this.imageData32 = new Uint32Array(
            this.imageData.data.buffer,
            this.imageData.data.byteOffset,
            this.imageData.data.byteLength / 4);

        // Sequence number of the spoke that last painted an echo on each
        // pixel (see the spoke-stamp note in the module header);
        // 0 = never. `sweep` counts revolutions from 1.
        this.stamp = new Uint32Array(this.canvasSize * this.canvasSize);
        this.sweep = 1;
        // Bow-relative wire angle of the previous spoke; its wrap steps
        // the revolution counter, independent of heading.
        this.lastWireAngle = -1;
        // North-up index of the previous painted spoke, for the
        // sparse-radar fill. -1 = no anchor (start, after a clear).
        this.lastDisplayIndex = -1;
        // Spokes refused for an angle outside 0..spokes-1.
        this.droppedSpokes = 0;
        this._warnedBadAngle = false;
        // Sockets the server closed as too slow after delivering
        // spokes (CLOSE_TOO_SLOW), reopened with the picture kept.
        this.throughputReconnects = 0;
        this._warnedSlowLink = false;
        this._resetSocketStats();
        // Antenna position from the spokes' lat/lon; null = use own boat.
        this.antenna = null;
        // Anchor the last reposition placed canvas and rings at, and
        // performance.now() of the last antenna-driven reposition; see
        // ANTENNA_REPOSITION_MIN_MS.
        this._placed = null;
        this._antennaMovedAt = -Infinity;
        // Per-wedge ray directions, grown on demand.
        this._rayCos = new Float64Array(4);
        this._raySin = new Float64Array(4);

        // Byte -> RGBA palette. Backing Uint8ClampedArray for
        // _setLegend's byte-level writes; Uint32 view over the same
        // buffer for the paint loop's one-word-per-pixel store.
        this.byteToRgba = new Uint8ClampedArray(256 * 4);
        this.byteToRgba32 = new Uint32Array(this.byteToRgba.buffer);
        // Byte -> priority for the cell reduction; 0 = paints nothing.
        // 16 bits: a radar can have 250+ normal levels, each above the
        // last.
        this.bytePriority = new Uint16Array(256);
        this.legend = cfg.legend;
        this.clutterFilter = cfg.clutterFilter ?? clutterFilterEnabled;
        this._setLegend(this.legend, this.clutterFilter);

        // Leaflet layer; added in _ensureLayer() once we have a
        // boat position, so the canvas doesn't briefly appear over
        // the wrong side of the map before the first GPS fix.
        this.layer = null;

        this.ws = null;
        this.destroyed = false;
        this.paused = false;
        this._retryTimer = null;
        // Reconnect delay for the next attempt; null = start of the
        // ladder. Reset by the first message, not by `open`.
        this._reconnectMs = null;

        // Stream state reported to C# (see _setState); null until the
        // first report.
        this.host = cfg.host ?? null;
        this.state = null;
        // performance.now() of the last frame with a usable spoke, of
        // the current socket's open and of its creation; null = none
        // yet. Monotonic, so a wall-clock step (GPS / NTP time set)
        // never fakes or hides a stall.
        this.lastSpokeAt = null;
        this._openedAt = null;
        this._createdAt = null;

        // rAF throttle for the CSS-position update path. We only
        // actually touch DOM when the boat moves or the range
        // changes; spoke paints directly mutate the canvas pixels
        // and don't need a reposition.
        this._refreshPending = false;
        // Where the rings were last centred, so a reposition that did
        // not move the anchor leaves them alone.
        this._ringsLat = null;
        this._ringsLon = null;

        // rAF coalescer for putImageData uploads. Spoke painting
        // mutates this.imageData32 synchronously per WS frame, but
        // the GPU upload is deferred to the next animation frame so
        // multiple WS frames landing inside one rAF batch into a
        // single upload of their union dirty rect. Persistent across
        // frames; reset to "empty" after each flush.
        this._paintPending = false;
        this._paintDirty = {
            minX: Infinity, minY: Infinity,
            maxX: -Infinity, maxY: -Infinity,
        };

        // Drop spoke frames while the helm is mid-zoom. The WS keeps
        // pulling frames off the socket (so the kernel buffer doesn't
        // back up) but _onFrame short-circuits, freeing the JS main
        // thread for Leaflet's zoom animation. On a Pi 5 the per-frame
        // protobuf decode + paint can eat 5-10 ms of one core; with
        // frames arriving at ~50 Hz that's enough to starve the rAF
        // driving the zoom transform and visibly stutter the gesture.
        // A missed sweep is invisible to the helm - the next post-zoom
        // frame catches up, and any stale targets refresh as the
        // antenna sweeps over them again (one revolution = ~3 s at
        // typical 12 RPM).
        this._zoomActive = false;
        this._onZoomStart = () => { this._zoomActive = true; };
        this._onZoomEnd = () => { this._zoomActive = false; };
        map.on('zoomstart', this._onZoomStart);
        map.on('zoomend', this._onZoomEnd);
    }

    /**
     * Build the byte -> RGBA palette and the byte -> priority table:
     * the fallback palette first, then the server legend over it
     * (legend.pixels[N] describes byte value N). Every normal return
     * paints its legend colour unless the clutter filter hides it.
     * A palette entry with zero alpha becomes the all-zero word, so
     * the painter treats it as "no echo" and it never wins a cell
     * reduction.
     */
    _setLegend(legend, clutterFilter) {
        const pixels = legend && Array.isArray(legend.pixels) ? legend.pixels : null;
        const mediumReturn = pixels ? legend.mediumReturn : DEFAULT_MEDIUM_RETURN;
        if (pixels && pixels.length > 256) {
            // A pixel byte can only be 0-255; a longer legend is a spec
            // violation. Warn so it gets noticed, then truncate.
            console.warn('[radar] legend has', pixels.length, 'pixels; truncating to 256');
        }
        for (let i = 0; i < 256; i++) {
            const fromLegend = pixels !== null && i < pixels.length;
            const p = fromLegend ? pixels[i] : null;
            // Bytes past a server legend keep the fallback colour but
            // rank as plain returns: the fallback's semantic slots
            // (border, doppler) mean nothing for that radar.
            const type = fromLegend ? p?.type : (pixels ? 'normal' : defaultPixelType(i));
            let rgba = fromLegend ? parseLegendColor(p?.color) : parseHexRgba(DEFAULT_LEGEND_PIXELS[i]);
            if (rgba[3] === 0 || shouldSuppressLowReturn(type, i, mediumReturn, clutterFilter)) {
                // TRANSPARENT is declared further down; this method runs
                // at overlay creation, well after module init.
                // eslint-disable-next-line no-use-before-define
                rgba = TRANSPARENT;
            }
            this.byteToRgba[i * 4 + 0] = rgba[0];
            this.byteToRgba[i * 4 + 1] = rgba[1];
            this.byteToRgba[i * 4 + 2] = rgba[2];
            this.byteToRgba[i * 4 + 3] = rgba[3];
            this.bytePriority[i] = rgba[3] === 0 ? 0 : pixelPriority(type, i);
        }
    }

    /** Apply the helm's clutter-filter setting to this overlay. */
    setClutterFilter(enabled) {
        this.clutterFilter = !!enabled;
        this._setLegend(this.legend, this.clutterFilter);
    }

    connect() {
        this._openWebsocket();
        // Created while the page is hidden: no socket until resume.
        if (this.paused) this._setState('closed');
        // Range rings appear immediately if the boat fix is already
        // known (helm pre-zoomed in before enabling the overlay) -
        // otherwise the next boat-state push triggers a refresh via
        // onBoatStateChanged. No-op when ringsEnabled is false.
        this.refreshRangeRings();
    }

    pause() {
        this.paused = true;
        if (this._retryTimer) { clearTimeout(this._retryTimer); this._retryTimer = null; }
        if (this.ws) {
            const ws = this.ws;
            this.ws = null;
            try { ws.close(); } catch { /* ignore */ }
        }
        this._resetPicture();
        this._setState('closed');
    }

    resume() {
        if (!this.paused) return;
        this.paused = false;
        this._reconnectMs = null;
        if (!this.ws) this._openWebsocket();
    }

    /**
     * @param {boolean} [keepPicture] reopening after a throughput drop:
     *   state and last-spoke time carry over, so the stale watchdog
     *   still blanks the picture STALE_MS after the last spoke.
     */
    _openWebsocket(keepPicture = false) {
        if (this.destroyed || this.paused || this.ws) return;
        let ws;
        try {
            ws = new WebSocket(this.spokeDataUrl);
        } catch (err) {
            console.warn('[radar] failed to open spoke WS', this.radarId, err);
            // A reopen after a throughput drop still holds a picture.
            this._resetPicture();
            this._setState('closed');
            this._retryLater();
            return;
        }
        ws.binaryType = 'arraybuffer';
        this.ws = ws;
        this._resetSocketStats();
        this._openedAt = null;
        this._createdAt = performance.now();
        if (!keepPicture) {
            this.lastSpokeAt = null;
            this._setState('connecting');
        }
        // The backoff resets on the first message, not on `open`:
        // a server that accepts the upgrade and then drops the socket
        // (radar gone, plugin restarting) must keep stretching the wait.
        ws.addEventListener('open', () => {
            if (this.ws === ws) this._openedAt = performance.now();
        });
        ws.addEventListener('message', (ev) => {
            if (this.ws !== ws) return;
            this._reconnectMs = null;
            this._framesReceived++;
            this._onFrame(ev.data);
        });
        ws.addEventListener('close', (ev) => {
            // A socket replaced by pause / resume closes late; only the
            // current one clears the picture and schedules a reconnect.
            if (this.destroyed || this.paused || this.ws !== ws) return;
            // A too-slow close with nothing delivered may be a server
            // that never streams; that one backs off like any close.
            const tooSlow = ev.code === CLOSE_TOO_SLOW && this._spokesAccepted > 0;
            if (tooSlow) this.throughputReconnects++;
            // Lifetime from the open, or from the attempt when the
            // handshake never completed.
            console.info('[radar] spoke socket closed', this.radarId, ev.code, ev.reason || '',
                'after', Math.round(performance.now() - (this._openedAt ?? this._createdAt)), 'ms,',
                this._framesReceived, 'frames,', this._spokesAccepted, 'accepted,',
                this.throughputReconnects, 'throughput reconnects');
            if (tooSlow) this._onThroughputDrop();
            else this._onSocketLost();
        });
        ws.addEventListener('error', () => {
            // onerror always precedes onclose; nothing to do here but
            // avoid an unhandled-promise noise in the console.
        });
    }

    /** The current socket closed: clear, report `closed`, reconnect
     *  with backoff. */
    _onSocketLost() {
        this._dropSocket();
        this._resetPicture();
        this._setState('closed');
        this._retryLater();
    }

    /** The server dropped a socket that was delivering spokes because
     *  the link can't carry the data rate (CLOSE_TOO_SLOW): keep the
     *  picture and state, reopen after THROUGHPUT_REOPEN_MS. */
    _onThroughputDrop() {
        this._dropSocket();
        if (!this._warnedSlowLink) {
            this._warnedSlowLink = true;
            console.warn('[radar] server dropped the spoke stream: link too slow for the radar data rate (code 1008)',
                this.radarId);
        }
        this._retryTimer = setTimeout(() => {
            this._retryTimer = null;
            this._openWebsocket(true);
        }, THROUGHPUT_REOPEN_MS);
    }

    /** The current socket stayed silent for DEAD_SOCKET_MS (see there),
     *  accepted or still in its handshake: open a fresh one at once,
     *  from the start of the backoff ladder in case it fails. The
     *  picture was cleared when the socket went stale; the state goes
     *  from `stale` to `connecting`. */
    _replaceSilentSocket(silentMs) {
        console.warn('[radar] replacing silent spoke socket', this.radarId,
            this._openedAt === null ? 'handshake never completed;' : 'open;',
            'silent', Math.round(silentMs), 'ms,', this._framesReceived, 'frames,',
            this._spokesAccepted, 'accepted,', this._spokesRejected, 'dropped; last rejected:',
            this._describeLastReject());
        this._dropSocket();
        this._reconnectMs = null;
        this._openWebsocket();
    }

    /** Zero the current socket's diagnostics (see the close and
     *  replace logs). Integers and one constant string, so counting
     *  costs the frame path nothing. */
    _resetSocketStats() {
        this._framesReceived = 0;
        this._spokesAccepted = 0;
        this._spokesRejected = 0;
        this._maxAngleSeen = -1;
        this._warnedBadFrame = false;
        /** @type {string|null} one of REJECT */
        this._lastReject = null;
        this._lastRejectAngle = -1;
    }

    /** The last reason a spoke of the current socket was refused, for
     *  the logs. Built only when logging.
     *  Example: "angle out of range (2048, spokesPerRevolution 2048,
     *  max angle seen 4095)". */
    _describeLastReject() {
        if (this._lastReject === null) return 'none';
        if (this._lastReject !== REJECT.angle) return this._lastReject;
        return `${REJECT.angle} (${this._lastRejectAngle}, spokesPerRevolution ${this.spokes}, `
            + `max angle seen ${this._maxAngleSeen})`;
    }

    /** Forget and close the current socket. Its late events find
     *  this.ws changed and do nothing. */
    _dropSocket() {
        const ws = this.ws;
        this.ws = null;
        if (ws) { try { ws.close(); } catch { /* ignore */ } }
    }

    _retryLater() {
        // Exponential backoff capped at 60 s. A permanently-dead
        // radar with a flat 3 s retry burns battery on phone helms
        // (waking the radio every three seconds for a connect that
        // will never succeed); doubling each attempt up to a minute
        // matches what a thoughtful operator would tolerate while
        // still recovering quickly when the link comes back. Reset
        // happens on the first message, and when a silent socket is
        // replaced.
        if (this._reconnectMs == null) this._reconnectMs = 3000;
        const delay = this._reconnectMs;
        this._reconnectMs = Math.min(delay * 2, 60000);
        this._retryTimer = setTimeout(() => {
            this._retryTimer = null;
            this._openWebsocket();
        }, delay);
    }

    _onFrame(buffer) {
        if (this.destroyed) return;
        // Mid-zoom: pull the frame off the socket via the WS dispatch
        // (which already happened to deliver `buffer`) but skip every
        // downstream cost. See _zoomActive comment in the constructor
        // for why this matters on slow ARM helms. The stream is still
        // alive, so a long pinch never reads as a stall.
        if (this._zoomActive) {
            if (this.lastSpokeAt !== null) this.lastSpokeAt = performance.now();
            return;
        }
        let msg;
        try {
            msg = decodeRadarMessage(new Uint8Array(buffer));
        } catch (err) {
            this._lastReject = REJECT.decode;
            // Once per socket; the replace log counts the rest.
            if (!this._warnedBadFrame) {
                this._warnedBadFrame = true;
                console.warn('[radar] bad spoke frame', this.radarId, err);
            }
            return;
        }
        const spokes = msg.spokes;
        if (spokes.length === 0) {
            this._lastReject = REJECT.emptyFrame;
            return;
        }

        // Paint the new wedge. The painter folds clear-stale into the
        // same loop as paint-new, so each pixel is touched once per
        // ray. The dirty-rect accumulator is the per-overlay persistent
        // one so multiple WS frames inside one rAF coalesce into a
        // single upload. The range is checked per spoke: a batch can
        // straddle a range change.
        const dirty = this._paintDirty;
        let accepted = false;
        let painted = false;
        let antennaLat = NaN;
        let antennaLon = NaN;
        for (const spoke of spokes) {
            if (spoke.data.length === 0) {
                this._spokesRejected++;
                this._lastReject = REJECT.emptyData;
                continue;
            }
            if (!this._acceptSpoke(spoke)) continue;
            this._spokesAccepted++;
            accepted = true;
            if (spoke.range > 0 && spoke.range !== this.wireRange) {
                this._applyWireGeometry(spoke.range);
                // What this frame painted so far is gone; only spokes
                // at the new range count for its state and antenna.
                painted = false;
                antennaLat = NaN;
                antennaLon = NaN;
            }
            if (!this._paintSpoke(spoke, dirty)) {
                this._lastReject = REJECT.noHeading;
                continue;
            }
            painted = true;
            if (spoke.lat !== undefined && spoke.lon !== undefined) {
                antennaLat = spoke.lat;
                antennaLon = spoke.lon;
            }
        }
        if (!accepted) return;
        this.lastSpokeAt = performance.now();
        if (painted) this._updateAntenna(antennaLat, antennaLon);
        if (painted && !this._anchor()) {
            // Spokes paint, but neither the spokes nor a live own fix say
            // where the boat is (C# sends no position while the fix is
            // stale): the canvas stays off the chart (_detach) and the
            // overlay reports noFix, as it reports noHeading. The picture
            // is relative to the antenna, so it keeps painting and comes
            // back placed on the next fix.
            this._setState('noFix');
        } else if (painted) {
            this._setState('live');
        } else if (this.state !== 'noHeading') {
            // Spokes arrive but none can be placed north-up. Whatever
            // was painted under the last heading turns with the boat
            // from here on, so it goes.
            this._resetPicture();
            this._setState('noHeading');
        }

        // Schedule the GPU upload for the next animation frame.
        // Skip if no pixels actually changed (open water + new
        // spoke matched what was already there). No
        // _scheduleReposition() here: the canvas element is
        // directly parented in the radar pane, so pixel updates
        // show up without any DOM movement. Reposition is driven
        // solely by boat-state / range changes.
        if (dirty.maxX >= dirty.minX && dirty.maxY >= dirty.minY) {
            this._schedulePaint();
        }
        // On first-ever frame, make sure the canvas is actually in
        // the radar pane. If no boat fix yet, the layer stays
        // detached and the canvas is invisible - correct.
        if (!this.layer) this._scheduleReposition();
    }

    /**
     * Stale watchdog step, called once a second by the module timer
     * (and directly by tests). A socket that delivered no usable spoke
     * for STALE_MS - since its last spoke, else since it opened, else
     * since it was created (a handshake that never completes) - clears
     * the picture and reports `stale`; after DEAD_SOCKET_MS it is
     * replaced. Closed and paused overlays are already blank.
     *
     * @param {number} now  performance.now() timestamp
     */
    checkStale(now) {
        if (this.destroyed || !this.ws) return;
        const since = this.lastSpokeAt ?? this._openedAt ?? this._createdAt;
        const silent = now - since;
        if (this.state === 'stale') {
            if (silent > DEAD_SOCKET_MS) this._replaceSilentSocket(silent);
            return;
        }
        if (silent <= STALE_MS) return;
        this._resetPicture();
        this._setState('stale');
    }

    /**
     * Records a stream state and reports a change to C#
     * (JsRadarOverlayHost.OnSpokeStreamState). A destroyed overlay
     * reports nothing: C# stopped it. The host may already be disposed
     * (page navigating away); that failure is of no interest here.
     *
     * @param {'connecting'|'live'|'stale'|'closed'|'noHeading'|'noFix'|'dropped'} state
     */
    _setState(state) {
        if (this.destroyed || this.state === state) return;
        this.state = state;
        this._reportState();
    }

    /** Sends the current state to the host, if there is one of each. */
    _reportState() {
        const host = this.host;
        if (this.destroyed || !host || this.state === null) return;
        try {
            const pending = host.invokeMethodAsync('OnSpokeStreamState', this.radarId, this.state);
            if (pending && typeof pending.catch === 'function') pending.catch(() => {});
        } catch { /* host disposed */ }
    }

    /**
     * Refuse a spoke whose angle (or, when it is the one painted, its
     * bearing) lies outside 0..spokes-1: wrapping it would paint at a
     * wrong bearing, e.g. a radar whose real spoke count differs from
     * its capabilities. Warns once per overlay.
     */
    _acceptSpoke(spoke) {
        const n = this.spokes;
        if (spoke.angle > this._maxAngleSeen) this._maxAngleSeen = spoke.angle;
        // Same source choice as computeSpokeIndex: the bearing is
        // painted when trusted, or when there is no own heading.
        const usesBearing = spoke.bearing != null
            && (this.useWireBearing || boatState.headingRad === null);
        const bad = !(spoke.angle >= 0 && spoke.angle < n)
            || (usesBearing && !(spoke.bearing >= 0 && spoke.bearing < n));
        if (!bad) return true;
        const value = usesBearing ? spoke.bearing : spoke.angle;
        this.droppedSpokes++;
        this._spokesRejected++;
        this._lastReject = REJECT.angle;
        this._lastRejectAngle = value;
        if (!this._warnedBadAngle) {
            this._warnedBadAngle = true;
            console.warn('[radar] dropping spokes outside 0..' + (n - 1), this.radarId, value,
                'spokesPerRevolution', n, 'max angle seen', this._maxAngleSeen);
        }
        return false;
    }

    /**
     * A spoke reported a new wire range: the picture is at the old
     * scale, so it goes, and the canvas and rings follow the wire range
     * from now on.
     */
    _applyWireGeometry(range) {
        const rangeChanged = range !== this.range;
        this.wireRange = range;
        this.range = range;
        this._resetPicture();
        if (rangeChanged) {
            this._scheduleReposition();
            this.refreshRangeRings();
        }
    }

    /**
     * Blank the picture and every piece of per-revolution paint state:
     * pixels, sweep stamps, and the sparse-fill anchor. Used whenever
     * the painted pixels stop describing the current geometry.
     */
    _resetPicture() {
        this._clearCanvas();
        this.stamp.fill(0);
        this.sweep = 1;
        this.lastWireAngle = -1;
        this.lastDisplayIndex = -1;
    }

    /**
     * Antenna position from a frame's last painted spoke (NaN = it
     * carried none). A frame without a plausible position drops the
     * antenna anchor, so the picture falls back to own boat rather
     * than staying pinned where the radar's navigation feed last was.
     * The position is always recorded; a move alone repositions only
     * as ANTENNA_REPOSITION_MIN_MS describes.
     */
    _updateAntenna(lat, lon) {
        const next = plausibleAntenna(lat, lon) ? { lat, lon } : null;
        const had = this.antenna !== null;
        if (!next && !had) return;
        this.antenna = next;
        if (next && had && this._placed) {
            const now = performance.now();
            if (now - this._antennaMovedAt < ANTENNA_REPOSITION_MIN_MS) return;
            if (metresBetween(this._placed, this._anchor()) < this._metresPerPixel(next.lat)) return;
            this._antennaMovedAt = now;
        }
        this._scheduleReposition();
    }

    /** Ground metres one screen pixel covers at the map's zoom. */
    _metresPerPixel(lat) {
        return METRES_PER_PIXEL_ZOOM0 * Math.cos(lat * Math.PI / 180) / 2 ** this.map.getZoom();
    }

    /** Where the canvas and rings centre: the antenna position from the
     *  spokes when known, else own boat; null without either. */
    _anchor() {
        const { lat, lon } = boatState;
        const boat = lat == null || lon == null ? null : { lat, lon };
        const a = this.antenna;
        if (a && (!boat || metresBetween(a, boat) <= ANTENNA_MAX_OFFSET_METRES)) return a;
        return boat;
    }

    _clearCanvas() {
        // Reuse the existing ImageData buffer rather than reallocating.
        this.imageData32.fill(0);
        this.ctx.clearRect(0, 0, this.canvasSize, this.canvasSize);
        // A clear wipes the visible canvas immediately via clearRect,
        // so any dirty rect accumulated for the next rAF upload now
        // refers to pixels that have been zeroed in the buffer too.
        // Uploading them would be a no-op; reset so the flush is
        // empty if no fresh spokes have painted yet.
        const d = this._paintDirty;
        d.minX = Infinity; d.minY = Infinity;
        d.maxX = -Infinity; d.maxY = -Infinity;
    }

    _schedulePaint() {
        if (this._paintPending) return;
        this._paintPending = true;
        requestAnimationFrame(() => {
            this._paintPending = false;
            this._flushPaint();
        });
    }

    _flushPaint() {
        if (this.destroyed) return;
        const d = this._paintDirty;
        if (d.maxX < d.minX || d.maxY < d.minY) return;
        const dw = d.maxX - d.minX + 1;
        const dh = d.maxY - d.minY + 1;
        this.ctx.putImageData(this.imageData, 0, 0, d.minX, d.minY, dw, dh);
        d.minX = Infinity; d.minY = Infinity;
        d.maxX = -Infinity; d.maxY = -Infinity;
    }

    /**
     * Paints one spoke: steps the revolution counter on an angle wrap,
     * then paints the spoke's wedge - widened back to the previous
     * spoke when a sparse radar left a short gap.
     *
     * @param {Spoke} spoke
     * @param {{minX:number,minY:number,maxX:number,maxY:number}} dirty
     * @returns {boolean} false when the spoke has no north-up position
     *                    (no true heading and no wire bearing).
     */
    _paintSpoke(spoke, dirty) {
        const n = this.spokes;
        if (this.lastWireAngle >= 0 && spoke.angle < this.lastWireAngle - n / 2) {
            this.sweep++;
            if ((this.sweep + 1) * n > 0xFFFFFFFF) {
                // The sequence number would overflow the Uint32 stamp;
                // start over with every stamp "never".
                this.sweep = 1;
                this.stamp.fill(0);
            }
        }
        this.lastWireAngle = spoke.angle;
        const seq = this.sweep * n + spoke.angle;

        const index = this._spokeIndex(spoke);
        if (index < 0) {
            // No anchor to fill from once painting resumes.
            this.lastDisplayIndex = -1;
            return false;
        }

        const last = this.lastDisplayIndex;
        let first = index;
        let count = 1;
        if (this.hasSparseSpokes && last >= 0) {
            const gap = (index - last + n) % n;
            if (gap > 1 && gap < n * MAX_SPARSE_FILL_FRACTION) {
                first = last + 1;
                count = gap;
            }
        }
        this.lastDisplayIndex = index;
        // Every spoke whose range differs from `this.range` has already
        // moved the geometry to it (or carries no range), so the last
        // cell always reaches the canvas rim.
        this._paintWedge(first, count, spoke.data, seq, dirty);
        return true;
    }

    /**
     * Paints `bytes` over the wedge of north-up spokes first ..
     * first + count - 1, out to `radiusPx`. Rays are spread evenly
     * across the wedge, SUBRAY_SPACING_PX apart at its rim, so the
     * wedge has no holes however coarse the radar or wide the
     * sparse-fill gap. Pixel p along a ray covers cells
     * [p * cellsPerPx, (p+1) * cellsPerPx) (at least one); the cell
     * with the highest priority wins, reduced once per radius for all
     * rays.
     *
     * Write rule per pixel: an echo writes its colour and the spoke's
     * sequence number; "no echo" clears only a pixel whose echo is more
     * than half a revolution old, so neighbouring spokes never erase
     * each other near the centre. Pixels that end up unchanged stay
     * out of the dirty rect (open water costs no upload).
     *
     * @param {number} first      north-up index of the first spoke
     * @param {number} count      spokes in the wedge (>= 1)
     * @param {Uint8Array} bytes  spoke data; the last cell sits at the rim
     * @param {number} seq        the spoke's sequence number
     * @param {{minX:number,minY:number,maxX:number,maxY:number}} dirty
     */
    _paintWedge(first, count, bytes, seq, dirty) {
        const radiusPx = this.canvasRadius;
        const steps = Math.floor(radiusPx);
        const radPerSpoke = 2 * Math.PI / this.spokes;
        const rays = Math.max(1, Math.ceil(count * radPerSpoke * radiusPx / SUBRAY_SPACING_PX));
        if (this._rayCos.length < rays) {
            this._rayCos = new Float64Array(rays);
            this._raySin = new Float64Array(rays);
        }
        const cos = this._rayCos;
        const sin = this._raySin;
        for (let r = 0; r < rays; r++) {
            // Angle 0 = up (north on the north-up canvas), clockwise;
            // spoke i spans i - 0.5 .. i + 0.5.
            const theta = (first - 0.5 + (r + 0.5) * count / rays) * radPerSpoke - Math.PI / 2;
            cos[r] = Math.cos(theta);
            sin[r] = Math.sin(theta);
        }

        const len = bytes.length;
        const cellsPerPx = len / radiusPx;
        const centre = this.canvasRadius;
        const w = this.canvasSize;
        const data32 = this.imageData32;
        const stamp = this.stamp;
        const halfRevolution = this.spokes >> 1;
        const lut32 = this.byteToRgba32;
        const prio = this.bytePriority;
        let minX = dirty.minX, maxX = dirty.maxX, minY = dirty.minY, maxY = dirty.maxY;
        for (let p = 0; p < steps; p++) {
            const c0 = (p * cellsPerPx) | 0;
            let c1 = ((p + 1) * cellsPerPx) | 0;
            if (c1 <= c0) c1 = c0 + 1;
            if (c1 > len) c1 = len;
            let b = bytes[c0];
            let best = prio[b];
            for (let c = c0 + 1; c < c1; c++) {
                const v = bytes[c];
                if (prio[v] > best) { best = prio[v]; b = v; }
            }
            const rgba = lut32[b];
            const d = p + 0.5;
            for (let r = 0; r < rays; r++) {
                // Both coordinates stay >= 0 (|d * cos| < centre), so
                // `| 0` is floor here.
                const x = (centre + d * cos[r]) | 0;
                const y = (centre + d * sin[r]) | 0;
                const idx = y * w + x;
                if (rgba !== 0) {
                    stamp[idx] = seq;
                    if (data32[idx] === rgba) continue;
                    data32[idx] = rgba;
                } else {
                    if (data32[idx] === 0 || seq - stamp[idx] <= halfRevolution) continue;
                    data32[idx] = 0;
                }
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        dirty.minX = minX; dirty.maxX = maxX; dirty.minY = minY; dirty.maxY = maxY;
    }

    /** Recompute the combined alignment offset. Called on construction
     *  and whenever the helm-side trim changes via
     *  setRadarBearingCorrection. The radar's own bearingAlignment is
     *  applied by firmware and reflected in the wire `angle` / `bearing`
     *  fields already, so the only client-side contribution here is the
     *  helm trim. */
    _updateTotalAlignment() {
        this.totalAlignmentSpokes = Math.round(helmBearingCorrectionDeg * this.spokes / 360);
    }

    /** Map a spoke's wire angle/bearing onto our canvas's north-up
     *  spoke index, -1 when it has none. Pure decision delegated to
     *  computeSpokeIndex so the policy can be unit-tested without a
     *  canvas/Leaflet stub; see computeSpokeIndex below for the rules. */
    _spokeIndex(spoke) {
        return computeSpokeIndex(
            spoke, boatState.headingRad, this.spokes,
            this.useWireBearing, this.totalAlignmentSpokes);
    }

    /**
     * Control range from C#. Sizes the canvas only until the first
     * spoke reports a wire range; from then on the wire range is
     * authoritative (the picture is drawn at it), so a control value
     * that disagrees, or arrives late, never rescales the picture.
     */
    setRange(range) {
        if (!range || this.wireRange > 0 || range === this.range) return;
        // The painted pixels are at the old scale; the canvas is about
        // to cover a new geographic square. Empty-and-honest beats
        // stale-and-misplaced for a navigation overlay.
        this._resetPicture();
        this.range = range;
        this._scheduleReposition();
        // The ring radii are fractions of this.range.
        this.refreshRangeRings();
    }

    /** Own boat moved: canvas and rings follow on the next frame. */
    onBoatStateChanged() {
        this._scheduleReposition();
    }

    /**
     * Build (or rebuild) the concentric range-ring polylines + their
     * distance labels for this radar. Tears down any existing group
     * first so the call is idempotent. Rings are L.circle (radius in
     * metres, properly projected by Leaflet) so the geometry stays
     * correct across zoom levels without us re-doing the haversine
     * math.
     *
     * Visual hierarchy: the outer ring is `this.range` - the wire
     * range once spokes carry one, which is the picture's edge - and
     * is drawn solid + heavier so the helm reads it as "this is what
     * the radar actually sees right now". Inner rings stay dashed +
     * faint as scale marks. Each ring carries a small label at the top
     * (true-north bearing from boat) showing its distance in nm.
     * Centred where the canvas is (see _anchor).
     *
     * No-op when range / position is missing OR the helm has the
     * feature disabled.
     */
    refreshRangeRings() {
        if (this._rangeRings) {
            this._rangeRings.remove();
            this._rangeRings = null;
            this._rangeRingCircles = null;
            this._rangeRingLabels = null;
        }
        if (!ringsEnabled) return;
        const anchor = this._anchor();
        if (!anchor || !this.range) return;
        const { lat, lon } = anchor;

        const group = L.layerGroup();
        const circles = [];
        const labels = [];
        for (let i = 1; i <= ringsCount; i++) {
            const ringRange = (i / ringsCount) * this.range;
            const isActive = i === ringsCount;
            // Outer (active) ring: solid + heavier + higher opacity so
            // the helm reads it as the actual boundary of detection.
            // Inner rings: dashed + faint, "scale marks".
            // Stroke from --map-radar-ring (redefined for night
            // mode): the CSS class for SVG, `color` for canvas.
            const c = L.circle([lat, lon], {
                radius: ringRange,
                className: 'radar-ring',
                color: ringColor,
                weight: isActive ? 2 : 1,
                opacity: isActive ? 0.9 : 0.4,
                dashArray: isActive ? null : '4,5',
                fill: false,
                interactive: false,
                pane: 'overlayPane',
            }).addTo(group);
            circles.push(c);

            // Distance label, anchored at the top of each ring (due
            // true-north from boat). One label per ring; the active
            // one's font is heavier to match the ring stroke.
            // Class is `radar-ring-label` (NOT `radar-range-label` -
            // the latter exists for the HUD-side range chip).
            const labelLatLng = offsetNorthMetres(lat, lon, ringRange);
            const className = 'radar-ring-label'
                + (isActive ? ' radar-ring-label--active' : '');
            const labelMarker = L.marker(labelLatLng, {
                icon: L.divIcon({
                    className,
                    html: formatRangeLabel(ringRange),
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
            labels.push({ marker: labelMarker, range: ringRange });
        }
        group.addTo(this.map);
        this._rangeRings = group;
        this._rangeRingCircles = circles;
        this._rangeRingLabels = labels;
        this._ringsLat = lat;
        this._ringsLon = lon;
    }

    /** Move the rings to the anchor: setLatLng on the existing circles
     *  and labels, a full build on the first fix (no group yet). */
    _updateRangeRingsCentre() {
        if (!this._rangeRingCircles) {
            this.refreshRangeRings();
            return;
        }
        const anchor = this._anchor();
        if (!anchor) return;
        const { lat, lon } = anchor;
        if (lat === this._ringsLat && lon === this._ringsLon) return;
        this._ringsLat = lat;
        this._ringsLon = lon;
        for (const c of this._rangeRingCircles) c.setLatLng([lat, lon]);
        // Label markers track the ring radius, so recompute their
        // lat/lon as the boat moves. Same labels reused - the text
        // doesn't change, only the position.
        if (this._rangeRingLabels) {
            for (const l of this._rangeRingLabels) {
                l.marker.setLatLng(offsetNorthMetres(lat, lon, l.range));
            }
        }
    }

    _scheduleReposition() {
        if (this._refreshPending) return;
        this._refreshPending = true;
        requestAnimationFrame(() => {
            this._refreshPending = false;
            this._reposition();
        });
    }

    /** Places canvas and rings at the current anchor and range. Runs
     *  in an animation frame (see _scheduleReposition), so a burst of
     *  fixes and antenna updates costs one DOM pass. */
    _reposition() {
        if (this.destroyed) return;
        const anchor = this._anchor();
        if (!anchor) {
            this._detach();
            return;
        }
        const { lat, lon } = anchor;

        this._ensureLayer(lat, lon);
        this.layer.updateAnchor(lat, lon, this.range);
        this._placed = anchor;
        this._updateRangeRingsCentre();
    }

    /**
     * The last position source went away (the antenna position dropped
     * out of the spokes with no own-boat fix): nothing says where the
     * picture belongs any more, so canvas and rings leave the chart, and
     * the picture placed at the old position goes with them. The next
     * anchor brings both back.
     */
    _detach() {
        if (this.layer) {
            this.layer.remove();
            this.layer = null;
        }
        if (this._rangeRings) {
            this._rangeRings.remove();
            this._rangeRings = null;
            this._rangeRingCircles = null;
            this._rangeRingLabels = null;
        }
        if (this._placed) {
            this._placed = null;
            this._resetPicture();
        }
    }

    _ensureLayer(lat, lon) {
        if (this.layer) return;
        this.canvas.style.opacity = String(this.opacity);
        this.canvas.classList.add('radar-overlay');
        // CanvasGeoLayer is declared at the bottom of the file. Method
        // runs at first-spoke time, safely after module init.
        // eslint-disable-next-line no-use-before-define
        this.layer = new CanvasGeoLayer(this.canvas, lat, lon, this.range);
        this.layer.addTo(this.map);
    }

    destroy() {
        this.destroyed = true;
        if (this._retryTimer) { clearTimeout(this._retryTimer); this._retryTimer = null; }
        if (this.ws) {
            try { this.ws.close(); } catch { /* ignore */ }
            this.ws = null;
        }
        if (this.layer) {
            this.layer.remove();
            this.layer = null;
        }
        if (this._rangeRings) {
            this._rangeRings.remove();
            this._rangeRings = null;
            this._rangeRingCircles = null;
            this._rangeRingLabels = null;
        }
        if (this.map && this._onZoomStart) {
            this.map.off('zoomstart', this._onZoomStart);
            this.map.off('zoomend', this._onZoomEnd);
            this._onZoomStart = null;
            this._onZoomEnd = null;
        }
        // Drop the pixel buffers (2 MB at maxSpokeLen 1024) now
        // rather than whenever the record itself is collected.
        this.imageData = null;
        this.imageData32 = null;
        this.stamp = null;
        this.canvas = null;
    }
}

// --- helpers --------------------------------------------------------

const TRANSPARENT = [0, 0, 0, 0];

function parseHexRgba(hex) {
    if (typeof hex !== 'string' || hex[0] !== '#') return TRANSPARENT;
    if (hex.length === 7) {
        return [
            parseInt(hex.slice(1, 3), 16),
            parseInt(hex.slice(3, 5), 16),
            parseInt(hex.slice(5, 7), 16),
            255,
        ];
    }
    if (hex.length === 9) {
        return [
            parseInt(hex.slice(1, 3), 16),
            parseInt(hex.slice(3, 5), 16),
            parseInt(hex.slice(5, 7), 16),
            parseInt(hex.slice(7, 9), 16),
        ];
    }
    return TRANSPARENT;
}

/** Spec allows two shapes for legend colours: hex string or
 *  {r,g,b,a} object. Tolerate both. */
function parseLegendColor(c) {
    if (!c) return TRANSPARENT;
    if (typeof c === 'string') return parseHexRgba(c);
    if (typeof c === 'object') {
        return [
            c.r | 0,
            c.g | 0,
            c.b | 0,
            c.a == null ? 255 : (c.a | 0),
        ];
    }
    return TRANSPARENT;
}

/** Positive modulo into [0, n). JS `%` preserves the sign of the
 *  dividend, so `angle + heading offset + trim` (the trim can be
 *  negative) would otherwise yield a negative spoke index. */
function wrapSpoke(i, n) {
    return ((i % n) + n) % n;
}

/** A spoke position worth anchoring on: finite, on the globe, and not
 *  the (0, 0) a provider without a fix fills in. */
function plausibleAntenna(lat, lon) {
    return Number.isFinite(lat) && Number.isFinite(lon)
        && Math.abs(lat) <= 90 && Math.abs(lon) <= 180
        && !(lat === 0 && lon === 0);
}

/** Flat-earth distance in metres between two nearby lat/lon points;
 *  exact enough below a few kilometres. */
function metresBetween(a, b) {
    const dNorth = (b.lat - a.lat) * 111_320;
    const dEast = (b.lon - a.lon) * 111_320 * Math.cos(b.lat * Math.PI / 180);
    return Math.sqrt(dNorth * dNorth + dEast * dEast);
}

/** Convert the boat's heading (radians, 0..2pi from true north) into
 *  the spoke-index offset that aligns a bow-relative `angle` field
 *  onto the canvas's north-up grid. Spokes per revolution determines
 *  the discretisation. */
function headingToSpokeOffset(headingRad, spokesPerRevolution) {
    return Math.round(headingRad * spokesPerRevolution / (2 * Math.PI));
}

/**
 * Decide which spoke index on the north-up canvas to paint into, in
 * this order:
 *
 *   1. useWireBearing and the spoke carries `bearing` -> the bearing.
 *   2. Own true heading known -> `angle + heading`.
 *   3. The spoke carries `bearing` -> the bearing: the server had a
 *      heading we lack.
 *   4. Otherwise -1: the spoke cannot be placed north-up.
 *
 * Mayara fills `bearing = heading + angle` from the radar's own heading
 * input or SK's navigation.headingTrue, and omits it without either.
 * The radar's input can be magnetic, so own true heading wins unless
 * the helm opts into the wire bearing. Never fall back to a magnetic
 * heading, COG or 0: each paints echoes beside their charted objects.
 *
 * The radar's own bearingAlignment (antenna-vs-bow installation
 * offset) is applied by the radar firmware to its azimuth output;
 * the wire `angle` and `bearing` fields are already
 * bow-relative-corrected. Do NOT pass it again here; applying it
 * client-side would double-correct. The `alignmentSpokes` parameter
 * is reserved for the helm's residual fine-tune trim from Settings.
 *
 * Every path funnels through wrapSpoke for the defensive modulo.
 *
 * @param {{angle: number, bearing?: number}} spoke
 * @param {number|null} headingRad  Own true heading (radians from true
 *   north), null when unknown.
 * @param {number} spokesPerRevolution
 * @param {boolean} useWireBearing
 * @param {number}  [alignmentSpokes=0]  Helm-tunable trim in spoke units
 *   (Settings → Bearing trim). 0 = no extra rotation.
 * @returns {number} canvas spoke index, or -1 when there is none.
 */
function computeSpokeIndex(spoke, headingRad, spokesPerRevolution, useWireBearing,
                           alignmentSpokes = 0) {
    const hasBearing = spoke.bearing != null;
    if (useWireBearing && hasBearing) {
        return wrapSpoke(spoke.bearing + alignmentSpokes, spokesPerRevolution);
    }
    if (headingRad != null) {
        return wrapSpoke(
            spoke.angle + alignmentSpokes
                + headingToSpokeOffset(headingRad, spokesPerRevolution),
            spokesPerRevolution);
    }
    if (hasBearing) {
        return wrapSpoke(spoke.bearing + alignmentSpokes, spokesPerRevolution);
    }
    return -1;
}

/**
 * Decide whether the helm's clutter filter hides a legend entry: with
 * the filter on, normal returns 1..mediumReturn-1 (the legend's own
 * "weak" band, mostly sea clutter) paint transparent. With the filter
 * off every return shows. Doppler / history / target-border entries
 * always show. Mirrors RadarSpokeMath.ShouldSuppressLowReturn in C#.
 *
 * @param {string|undefined} pixelType  legend pixel type
 * @param {number} index                byte value of the entry
 * @param {number|undefined} mediumReturn legend's first non-weak byte
 * @param {boolean} filterEnabled       helm's "Hide weak radar returns"
 */
function shouldSuppressLowReturn(pixelType, index, mediumReturn, filterEnabled) {
    if (!filterEnabled || pixelType !== 'normal') return false;
    if (typeof mediumReturn !== 'number' || mediumReturn < 2) return false;
    return index >= 1 && index < mediumReturn;
}

/**
 * Rank of a legend entry when several range cells share one pixel;
 * the highest wins. Target borders and doppler always beat plain
 * returns, a stronger normal return beats a weaker one, and history
 * trails and doppler rain lose to any live return. Byte 0 ("no echo") ranks 0, as does
 * any transparent entry (the caller zeroes those). Unknown types rank
 * as normal returns by their byte value.
 */
function pixelPriority(pixelType, index) {
    if (index === 0) return 0;
    switch (pixelType) {
        case 'targetBorder': return 300;
        case 'dopplerApproaching':
        case 'dopplerReceding': return 280;
        case 'history':
        case 'dopplerRain': return 1;
        default: return 2 + index;
    }
}

// Exposed for tests; not part of the public interop API.
export const _internal = {
    THROUGHPUT_REOPEN_MS,
    DEFAULT_LEGEND_PIXELS,
    DEAD_SOCKET_MS,
    ANTENNA_REPOSITION_MIN_MS,
    parseHexRgba,
    parseLegendColor,
    shouldSuppressLowReturn,
    pixelPriority,
    wrapSpoke,
    headingToSpokeOffset,
    computeSpokeIndex,
    STALE_MS,
    /** The live overlay record for a radar id (paint-state assertions). */
    overlayFor: (radarId) => activeRadars.get(radarId),
};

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

const CanvasGeoLayer = L.Layer.extend({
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
        // Flat-earth square around the anchor, side = 2 * range.
        // Cosine-corrected longitude step; lat >= 85 clamps to 1
        // so we don't divide by ~0 at the poles.
        const metresPerDegLat = 111_320;
        const metresPerDegLon = 111_320 * Math.cos(this._anchorLat * Math.PI / 180) || 1;
        const dLat = this._range / metresPerDegLat;
        const dLon = this._range / metresPerDegLon;
        return L.latLngBounds(
            [this._anchorLat - dLat, this._anchorLon - dLon],
            [this._anchorLat + dLat, this._anchorLon + dLon],
        );
    },
});

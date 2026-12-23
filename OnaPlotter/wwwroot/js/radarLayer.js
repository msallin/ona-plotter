// Radar overlay: paints Signal K Radar v3.1 spoke data onto a canvas
// anchored at the antenna (else own boat), scaled to the radar's range.
//
// This module is the composition and the interop surface C#
// (JsRadarOverlayHost via leafletInterop.js) calls. It uses a map
// engine only through the map-host interface, with the Leaflet host
// as the default; the parts are:
//   * radarSpokeSocket.js - the spoke WebSocket, reconnects, stream
//     state reported to C#, stale watchdog;
//   * radarPaint.js       - the canvas, palette, spoke stamps, wedge
//     painter and coalesced upload;
//   * a map host          - places the canvas and the range rings on the
//     chart (interface in radarHost.leaflet.js; the Leaflet one unless
//     enableRadarOverlay's deps bring another).
//
// Design of what is decided here:
//   * Geometry is per spoke: the canvas radius stands for `range`
//     metres (the wire range once a spoke carried one, else the
//     control range C# pushed). A change of wire range clears the
//     picture and moves the rings; a change of spoke length alone
//     doesn't (the scale is per spoke, so same-range spokes of
//     different lengths share one picture).
//   * Spokes whose angle (or painted bearing) lies outside
//     0..spokesPerRevolution-1 are refused rather than wrapped.
//   * North-up needs a true heading (see radarPaint.js). Spokes that
//     arrive but cannot be placed clear the picture and report
//     `noHeading`.
//   * Placing it needs a position: the spokes' antenna fix, else own
//     boat (none while C# reports the fix stale). Without either the
//     canvas leaves the chart and the overlay reports `noFix`.
//   * Canvas and rings move only when the anchor moved by a screen
//     pixel or more, or the range changed, coalesced into one animation
//     frame; a sub-pixel fix touches no DOM. Heading is read at paint
//     time, so a heading-only change touches none either.
//   * The per-frame paths (spoke frames, fixes, the reposition frame)
//     allocate nothing beyond the decoded spoke message itself:
//     positions live in number fields (NaN = unknown) or one object per
//     overlay, and the animation-frame callbacks are bound once.
//   * A zoom re-checks the placement (the host's onZoomEnd): an offset
//     the sub-pixel gate let stand at one zoom can be pixels at the next.
//   * The canvas and rings centre on the antenna position the spokes
//     carry (lat/lon) while they carry a plausible one, else on
//     own-boat position.
//   * Frames arriving mid-zoom are dropped unread (see _onFrame).
//
// Scope for MVP:
//   * No Web Worker. If perf requires, switching to a worker with
//     OffscreenCanvas is a local refactor - the public surface
//     (enableRadar / disableRadar / setBoatState / setRadarRange)
//     stays the same.

/** @typedef {import('./radarProtobuf.js').Spoke} Spoke */

import { decodeRadarMessage } from './radarProtobuf.js';
import { RadarPainter, paintsWireBearing, spokeInRange } from './radarPaint.js';
import { RadarSpokeSocket, REJECT } from './radarSpokeSocket.js';
import { createLeafletRadarHost } from './radarHost.leaflet.js';

export { RADAR_PANE, ensureRadarPane } from './radarHost.leaflet.js';

// Spokes carry the antenna position at radar rate (up to ~50 frames a
// second). Moving the canvas and the rings for each would redraw the
// vector renderer at that rate under way, so an antenna move alone
// repositions only once it amounts to a screen pixel at the current
// zoom, and at most every ANTENNA_REPOSITION_MIN_MS. A boat fix
// repositions at once and picks up the latest antenna position.
const ANTENNA_REPOSITION_MIN_MS = 250;

// Largest distance (metres) between the spokes' antenna position and
// own boat that is believed. Both come from the same navigation feed,
// so a larger gap means a stale or simulated radar position.
const ANTENNA_MAX_OFFSET_METRES = 100;

// Per-radar runtime state. Keyed by radar id.
const activeRadars = new Map();

// Shared boat state (lat, lon, headingRad). Updated by setBoatState;
// each active radar reads it at paint / reposition time.
//
// CRITICAL: `headingRad` here must be TRUE-NORTH (not magnetic), or
// null when no true heading is known. The canvas is anchored to a
// true-north chart, and the painter adds this value to the spoke's
// bow-relative `angle` to produce the canvas index. Feeding a magnetic
// heading rotates every spoke by the local magnetic variation. The C#
// side passes `HeadingTrueResolved` (see NavigationData: true, or
// magnetic + variation, else null).
let boatState = { lat: null, lon: null, headingRad: null };

// Range-ring overlay config. Helm-toggleable: when enabled, every
// active radar overlay paints `count` concentric circles centred on
// the anchor (antenna, else own boat) at evenly-spaced fractions of
// the radar's current range (1/N, 2/N, ..., N/N). Default-on, default
// 4 rings; the C# side pushes the helm-set values via
// setRangeRingsConfig at init + on settings change. When disabled the
// per-overlay rings are torn down on the next refresh.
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
    // Deleting the current entry while iterating a Map is safe.
    for (const [id, rec] of activeRadars) {
        // Defensive: skip records whose map is gone (see the host's
        // isAlive); adding rings to it would crash inside the engine.
        if (!rec.mapHost.isAlive()) continue;
        try { rec.refreshRangeRings(); }
        catch (e) {
            // Last-resort: a refresh that throws shouldn't break the
            // helm's chart. Log + drop the dead record so subsequent
            // iterations skip it.
            console.warn('[radar] refreshRangeRings threw; dropping overlay', e);
            // `dropped` tells C# the overlay is gone: it forgets it and
            // reopens it while the radar transmits.
            rec.socket.setState('dropped');
            try { rec.destroy(); } catch (_) { /* already gone */ }
            activeRadars.delete(id);
        }
    }
}

/**
 * Enable the radar overlay for one radar. Safe to call twice with
 * the same id (second call is a no-op).
 *
 * @param {object} deps                 Shared map refs from the chart page.
 * @param {import('leaflet').Map} [deps.map] Leaflet map; a Leaflet host
 *                                      is created on it unless mapHost
 *                                      is given.
 * @param {object} [deps.mapHost]       Map host for this overlay (see
 *                                      radarHost.leaflet.js); used only
 *                                      when the overlay is created now.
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
        existing.socket.reportState();
        return true;
    }
    // A host built here is this call's to dispose if the overlay can't
    // be built (e.g. getContext('2d') answering null under iOS canvas
    // memory pressure), or its zoom listeners outlive the failed start
    // that C# retries every 10 s. A host passed in stays its owner's.
    const ownHost = !deps.mapHost;
    const mapHost = deps.mapHost ?? createLeafletRadarHost(deps.map);
    let rec;
    try {
        rec = new RadarOverlay(mapHost, cfg);
    } catch (err) {
        if (ownHost) {
            try { mapHost.dispose(); } catch (_) { /* already gone */ }
        }
        throw err;
    }
    activeRadars.set(cfg.radarId, rec);
    try {
        rec.connect();
    } catch (err) {
        // C# sees the start fail; leave no socket or record behind it.
        activeRadars.delete(cfg.radarId);
        try { rec.destroy(); } catch (_) { /* already gone */ }
        throw err;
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
    for (const rec of activeRadars.values()) rec.painter.setClutterFilter(clutterFilterEnabled);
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
        if (radarPaused) rec.socket.pause();
        else rec.socket.resume();
    }
}

/** Debug/tests: expose how many overlays are live. */
export function getActiveRadarCount() { return activeRadars.size; }

// ---------------------------------------------------------------------

/** A spoke position worth anchoring on: finite, on the globe, and not
 *  the (0, 0) a provider without a fix fills in. */
function plausibleAntenna(lat, lon) {
    return Number.isFinite(lat) && Number.isFinite(lon)
        && Math.abs(lat) <= 90 && Math.abs(lon) <= 180
        && !(lat === 0 && lon === 0);
}

/** Flat-earth distance in metres between two nearby lat/lon points;
 *  exact enough below a few kilometres. Takes numbers so callers can
 *  compare fields without building point objects. */
function metresBetween(latA, lonA, latB, lonB) {
    const dNorth = (latB - latA) * 111_320;
    const dEast = (lonB - lonA) * 111_320 * Math.cos(latB * Math.PI / 180);
    return Math.sqrt(dNorth * dNorth + dEast * dEast);
}

/** One radar's overlay: wires its socket's frames into its painter and
 *  keeps canvas and rings where the radar is. */
class RadarOverlay {
    /**
     * @param {object} mapHost  see radarHost.leaflet.js
     * @param {object} cfg      see enableRadarOverlay
     */
    constructor(mapHost, cfg) {
        this.mapHost = mapHost;
        this.radarId = cfg.radarId;
        this.spokes = cfg.spokesPerRevolution;
        // Geographic radius (metres) of the canvas: the wire range once
        // a spoke carried one, else the control range from C#.
        this.range = cfg.range || 1000;
        // Range (metres, of the last cell) of the last spoke that
        // carried one; 0 until the first one arrives.
        this.wireRange = 0;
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
        // The painter reads this single field per spoke so it avoids a
        // per-spoke add+round.
        this.totalAlignmentSpokes = 0;
        this._updateTotalAlignment();

        // Spokes refused for an angle outside 0..spokes-1.
        this.droppedSpokes = 0;
        this._warnedBadAngle = false;
        // Antenna position from the spokes' lat/lon, rewritten in place
        // (one object for the overlay's life); NaN = none, use own boat.
        this.antenna = { lat: NaN, lon: NaN };
        // Anchor and range the last reposition placed canvas and rings
        // at (NaN = not placed), and performance.now() of the last
        // antenna-driven reposition; see ANTENNA_REPOSITION_MIN_MS.
        this._placedLat = NaN;
        this._placedLon = NaN;
        this._placedRange = NaN;
        this._antennaMovedAt = -Infinity;

        this.painter = new RadarPainter({
            spokesPerRevolution: cfg.spokesPerRevolution,
            maxSpokeLength: cfg.maxSpokeLength,
            legend: cfg.legend,
            clutterFilter: cfg.clutterFilter ?? clutterFilterEnabled,
            hasSparseSpokes: cfg.hasSparseSpokes,
        });

        // The canvas goes on the chart in _ensureCanvas() once we have
        // a position, so it doesn't briefly appear over the wrong side
        // of the map before the first GPS fix.
        this.canvasAttached = false;
        // Whether the host shows rings, and where they were last
        // centred, so a reposition that did not move the anchor leaves
        // them alone.
        this._ringsShown = false;
        this._ringsLat = null;
        this._ringsLon = null;

        // rAF throttle for the reposition path. We only touch the map
        // when the anchor moves or the range changes; spoke paints
        // directly mutate the canvas pixels and don't need one. The
        // callback is bound once, not built per scheduled frame.
        this._refreshPending = false;
        this._onRepositionFrame = () => {
            this._refreshPending = false;
            this._reposition();
        };
        this.destroyed = false;

        this.socket = new RadarSpokeSocket({
            radarId: cfg.radarId,
            url: cfg.spokeDataUrl,
            spokesPerRevolution: cfg.spokesPerRevolution,
            paused: radarPaused,
            host: cfg.host,
            onFrame: (buffer) => this._onFrame(buffer),
            onPictureLost: () => this.painter.reset(),
        });

        // A zoom changes what a pixel is: an anchor offset the sub-pixel
        // gate let stand can be several pixels after zooming in, so the
        // placement is checked again once the zoom ends. onZoomEnd is
        // optional in the host interface: on a host without it the radar
        // still starts, with the gate off (every move places the canvas),
        // since nothing would re-check a placement after a zoom.
        this._offZoomEnd = typeof mapHost.onZoomEnd === 'function'
            ? mapHost.onZoomEnd(() => this._scheduleReposition())
            : null;
        this._subPixelGate = typeof this._offZoomEnd === 'function';
    }

    connect() {
        this.socket.connect();
        // Range rings appear immediately if the boat fix is already
        // known (helm pre-zoomed in before enabling the overlay) -
        // otherwise the next boat-state push triggers a refresh via
        // onBoatStateChanged. No-op when ringsEnabled is false.
        this.refreshRangeRings();
    }

    _onFrame(buffer) {
        if (this.destroyed) return;
        const socket = this.socket;
        // Mid-zoom: the frame is already off the socket (so the kernel
        // buffer doesn't back up), but every downstream cost is
        // skipped, freeing the main thread for the map's zoom
        // animation. On a Pi 5 the per-frame protobuf decode + paint
        // can eat 5-10 ms of one core; with frames arriving at ~50 Hz
        // that's enough to starve the rAF driving the zoom transform
        // and visibly stutter the gesture. A missed sweep is invisible
        // to the helm - the next post-zoom frame catches up, and any
        // stale targets refresh as the antenna sweeps over them again
        // (one revolution = ~3 s at typical 12 RPM).
        if (this.mapHost.isZooming()) {
            socket.noteSkippedFrame();
            return;
        }
        let msg;
        try {
            msg = decodeRadarMessage(new Uint8Array(buffer));
        } catch (err) {
            socket.noteBadFrame(err);
            return;
        }
        const spokes = msg.spokes;
        if (spokes.length === 0) {
            socket.noteReject(REJECT.emptyFrame);
            return;
        }

        // Paint the new wedge. The painter folds clear-stale into the
        // same loop as paint-new, so each pixel is touched once per
        // ray, and keeps one dirty rect so multiple WS frames inside
        // one rAF coalesce into a single upload. The range is checked
        // per spoke: a batch can straddle a range change.
        const painter = this.painter;
        const headingRad = boatState.headingRad;
        let accepted = false;
        let painted = false;
        let antennaLat = NaN;
        let antennaLon = NaN;
        for (const spoke of spokes) {
            if (spoke.data.length === 0) {
                socket.noteRefused(REJECT.emptyData);
                continue;
            }
            if (!this._acceptSpoke(spoke, headingRad)) continue;
            socket.noteAccepted();
            accepted = true;
            if (spoke.range > 0 && spoke.range !== this.wireRange) {
                this._applyWireGeometry(spoke.range);
                // What this frame painted so far is gone; only spokes
                // at the new range count for its state and antenna.
                painted = false;
                antennaLat = NaN;
                antennaLon = NaN;
            }
            // Every spoke whose range differs from `this.range` has
            // already moved the geometry to it (or carries no range),
            // so the last cell always reaches the canvas rim.
            if (!painter.paintSpoke(spoke, headingRad, this.useWireBearing, this.totalAlignmentSpokes)) {
                socket.noteReject(REJECT.noHeading);
                continue;
            }
            painted = true;
            if (spoke.lat !== undefined && spoke.lon !== undefined) {
                antennaLat = spoke.lat;
                antennaLon = spoke.lon;
            }
        }
        if (!accepted) return;
        socket.noteSpoke();
        if (painted) this._updateAntenna(antennaLat, antennaLon);
        if (painted && !this._anchor()) {
            // Spokes paint, but neither the spokes nor a live own fix say
            // where the boat is (C# sends no position while the fix is
            // stale): the canvas stays off the chart and the overlay
            // reports noFix, as it reports noHeading. The picture is
            // relative to the antenna, so it keeps painting and comes
            // back placed on the next fix.
            socket.setState('noFix');
        } else if (painted) {
            socket.setState('live');
        } else if (socket.state !== 'noHeading') {
            // Spokes arrive but none can be placed north-up. Whatever
            // was painted under the last heading turns with the boat
            // from here on, so it goes.
            painter.reset();
            socket.setState('noHeading');
        }

        // Upload in the next animation frame. No _scheduleReposition()
        // here: the canvas is already on the chart, so pixel updates
        // show up without any map work. Reposition is driven solely by
        // boat-state / range changes.
        painter.scheduleUpload();
        // On first-ever frame, make sure the canvas is actually on the
        // chart. If no position yet, it stays detached and invisible -
        // correct.
        if (!this.canvasAttached) this._scheduleReposition();
    }

    /**
     * Refuse a spoke whose angle (or, when it is the one painted, its
     * bearing) lies outside 0..spokes-1: wrapping it would paint at a
     * wrong bearing, e.g. a radar whose real spoke count differs from
     * its capabilities. Warns once per overlay.
     *
     * @param {Spoke} spoke
     * @param {number|null} headingRad  own true heading read once for
     *                                  the frame (see boatState)
     */
    _acceptSpoke(spoke, headingRad) {
        const n = this.spokes;
        const socket = this.socket;
        socket.noteAngle(spoke.angle);
        const usesBearing = paintsWireBearing(spoke, this.useWireBearing, headingRad);
        if (spokeInRange(spoke, n, usesBearing)) return true;
        const value = usesBearing ? spoke.bearing : spoke.angle;
        this.droppedSpokes++;
        socket.noteRefused(REJECT.angle, value);
        if (!this._warnedBadAngle) {
            this._warnedBadAngle = true;
            console.warn('[radar] dropping spokes outside 0..' + (n - 1), this.radarId, value,
                'spokesPerRevolution', n, 'max angle seen', socket.maxAngleSeen);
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
        this.painter.reset();
        if (rangeChanged) {
            this._scheduleReposition();
            this.refreshRangeRings();
        }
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
        const antenna = this.antenna;
        const plausible = plausibleAntenna(lat, lon);
        const had = !Number.isNaN(antenna.lat);
        if (!plausible && !had) return;
        antenna.lat = plausible ? lat : NaN;
        antenna.lon = plausible ? lon : NaN;
        if (plausible && had && this._isPlaced()) {
            const now = performance.now();
            if (now - this._antennaMovedAt < ANTENNA_REPOSITION_MIN_MS) return;
            if (this._withinPixelOfPlaced(this._anchor())) return;
            this._antennaMovedAt = now;
        }
        this._scheduleReposition();
    }

    /** Where the canvas and rings centre: the antenna position from the
     *  spokes when known (this.antenna), else own boat (the shared
     *  boatState); null without either. The object returned is live
     *  state, not a copy: read it at once. */
    _anchor() {
        const boatKnown = boatState.lat != null && boatState.lon != null;
        const a = this.antenna;
        if (!Number.isNaN(a.lat)
            && (!boatKnown || metresBetween(a.lat, a.lon, boatState.lat, boatState.lon) <= ANTENNA_MAX_OFFSET_METRES)) {
            return a;
        }
        return boatKnown ? boatState : null;
    }

    _isPlaced() { return !Number.isNaN(this._placedLat); }

    /** Whether `anchor` is under a screen pixel from where canvas and
     *  rings were last placed, at the same range: moving them would
     *  change nothing the helm can see. */
    _withinPixelOfPlaced(anchor) {
        return this._subPixelGate && this._isPlaced() && this.range === this._placedRange
            && metresBetween(this._placedLat, this._placedLon, anchor.lat, anchor.lon)
                < this.mapHost.metresPerPixel(anchor.lat);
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
        this.painter.reset();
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
     * Build (or rebuild) the range rings for this radar: `ringsCount`
     * rings at even fractions of `this.range` - the wire range once
     * spokes carry one, which is the picture's edge; the outer one is
     * the active ring. Removes any existing rings first so the call is
     * idempotent. Centred where the canvas is (see _anchor).
     *
     * No-op when range / position is missing OR the helm has the
     * feature disabled.
     */
    refreshRangeRings() {
        if (this._ringsShown) {
            this.mapHost.setRings(null);
            this._ringsShown = false;
        }
        if (!ringsEnabled) return;
        const anchor = this._anchor();
        if (!anchor || !this.range) return;
        // Centred where the canvas is: on the placed position once there
        // is one (the anchor may sit under a pixel from it).
        const placed = this._isPlaced();
        const lat = placed ? this._placedLat : anchor.lat;
        const lon = placed ? this._placedLon : anchor.lon;

        const rings = [];
        for (let i = 1; i <= ringsCount; i++) {
            rings.push({ radiusM: (i / ringsCount) * this.range, active: i === ringsCount });
        }
        this.mapHost.setRings({ lat, lon, color: ringColor, rings });
        this._ringsShown = true;
        this._ringsLat = lat;
        this._ringsLon = lon;
    }

    /** Move the rings to the anchor, a full build on the first fix (no
     *  rings yet). */
    _updateRangeRingsCentre() {
        if (!this._ringsShown) {
            this.refreshRangeRings();
            return;
        }
        const anchor = this._anchor();
        if (!anchor) return;
        const { lat, lon } = anchor;
        if (lat === this._ringsLat && lon === this._ringsLon) return;
        this._ringsLat = lat;
        this._ringsLon = lon;
        this.mapHost.moveRings(lat, lon);
    }

    _scheduleReposition() {
        if (this._refreshPending) return;
        this._refreshPending = true;
        requestAnimationFrame(this._onRepositionFrame);
    }

    /** Places canvas and rings at the current anchor and range. Runs
     *  in an animation frame (see _scheduleReposition), so a burst of
     *  fixes and antenna updates costs one map pass, and none at all
     *  when the anchor moved by less than a screen pixel at an
     *  unchanged range: the canvas and the rings' layers stay put until
     *  a move adds up to a pixel, or a zoom ends (the host's onZoomEnd)
     *  at which the offset is one. */
    _reposition() {
        if (this.destroyed) return;
        const anchor = this._anchor();
        if (!anchor) {
            this._detach();
            return;
        }
        if (this.canvasAttached && this._withinPixelOfPlaced(anchor)) return;
        const { lat, lon } = anchor;

        // A fresh attach places the canvas itself; only a canvas already
        // on the chart needs moving.
        if (!this._ensureCanvas(lat, lon)) this.mapHost.updateAnchor(lat, lon, this.range);
        this._placedLat = lat;
        this._placedLon = lon;
        this._placedRange = this.range;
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
        this.mapHost.detach();
        this.canvasAttached = false;
        this._ringsShown = false;
        if (this._isPlaced()) {
            this._placedLat = NaN;
            this._placedLon = NaN;
            this._placedRange = NaN;
            this.painter.reset();
        }
    }

    /** Puts the canvas on the chart at lat/lon unless it is there
     *  already; returns whether it attached it now. */
    _ensureCanvas(lat, lon) {
        if (this.canvasAttached) return false;
        const canvas = this.painter.canvas;
        canvas.style.opacity = String(this.opacity);
        canvas.classList.add('radar-overlay');
        this.mapHost.attach(canvas, lat, lon, this.range);
        this.canvasAttached = true;
        return true;
    }

    /** Socket, host, then painter; each step runs even if one before
     *  it throws, and the error still reaches the caller. */
    destroy() {
        this.destroyed = true;
        try {
            this._offZoomEnd?.();
            this._offZoomEnd = null;
            this.socket.destroy();
        } finally {
            try {
                this.mapHost.dispose();
            } finally {
                this.canvasAttached = false;
                this._ringsShown = false;
                this.painter.dispose();
            }
        }
    }
}

// Exposed for tests; not part of the public interop API.
export const _internal = {
    ANTENNA_REPOSITION_MIN_MS,
    /** The live overlay record for a radar id (paint-state assertions). */
    overlayFor: (radarId) => activeRadars.get(radarId),
};

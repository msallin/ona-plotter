// Engine-free radar painter: turns Signal K Radar spokes into pixels of
// one square canvas whose centre is the antenna and whose radius is the
// radar range. No map engine is touched here; a map host (see
// radarHost.leaflet.js) places the canvas on the chart, and radarLayer.js
// composes painter, spoke socket and host.
//
// Design:
//   * One canvas per radar, sized maxSpokeLen/2 square. The canvas IS
//     the displayed pixels; no toDataURL / blob / image dance, which
//     would cost 10-50 ms per reposition on the main thread. The
//     overlay is CSS-scaled down to roughly screen pixels anyway, so a
//     canvas radius of a quarter of maxSpokeLen loses no visible
//     detail, keeps memory at the ImageData plus a 4-byte spoke stamp
//     per pixel (2 MB at maxSpokeLen 1024) and keeps the per-frame
//     putImageData upload small on Pi-class helms.
//   * Geometry is per spoke: the canvas radius stands for the range the
//     caller placed the canvas at, and each spoke's cell r sits at
//     r * radius / spoke.data.length. The caller clears the picture
//     whenever that range changes, so every spoke painted here reaches
//     the rim with its last cell.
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
//     heading we lack); else the spoke is not painted. A magnetic
//     heading, COG or 0 would rotate every echo off its charted object.
//   * Pixel bytes are looked up in a Uint8ClampedArray of length 256
//     (one RGBA quad per byte value), built once from the legend.
//     Every normal return paints its legend colour; the helm's clutter
//     filter hides the bytes below the legend's mediumReturn.
//   * Doppler / history / target borders all paint at the legend's
//     configured colours, not semantic palettes.
//
// Of the pure helpers below, headingToSpokeOffset, computeSpokeIndex,
// shouldSuppressLowReturn and pixelPriority are mirrored in C# by
// RadarSpokeMath.

/** @typedef {import('./radarProtobuf.js').Spoke} Spoke */

// Fallback legend for servers that don't ship one in their
// capabilities response. Matches a typical recreational radar
// palette. 0 transparent, 1-4 blue, 5-9 green, 10-15 red (weak ->
// strong returns), 16 target
// outline (grey), 17 doppler approaching (yellow), 18 doppler
// receding (pale blue), 19+ history trails (fading white -> grey).
export const DEFAULT_LEGEND_PIXELS = (() => {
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

const TRANSPARENT = Object.freeze([0, 0, 0, 0]);

/**
 * Owns one radar picture: the canvas, its ImageData, the spoke stamps,
 * the byte palette and the coalesced upload. The caller decides which
 * spokes to paint and where the canvas sits on the chart.
 */
export class RadarPainter {
    /**
     * @param {object} cfg
     * @param {number} cfg.spokesPerRevolution
     * @param {number} cfg.maxSpokeLength
     * @param {object} [cfg.legend]          RadarLegend from /capabilities.
     * @param {boolean} cfg.clutterFilter    Hide normal returns below the
     *                                       legend's mediumReturn.
     * @param {boolean} [cfg.hasSparseSpokes] Fill short gaps between spokes.
     */
    constructor(cfg) {
        this.spokes = cfg.spokesPerRevolution;
        this.hasSparseSpokes = !!cfg.hasSparseSpokes;

        // Canvas side = maxSpokeLen / 2: a full-length spoke puts four
        // range cells on each pixel. The overlay is CSS-scaled to
        // ~600 px on screen at typical helm zoom, so finer polar
        // resolution is invisible while memory and the per-frame
        // putImageData upload would grow fourfold. The size is rounded
        // down to an even number so the centre is a pixel corner;
        // Math.max guards a provider reporting a tiny maxSpokeLen.
        this.canvasSize = Math.max(2, (cfg.maxSpokeLength >> 2) << 1);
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
        // Per-wedge ray directions, grown on demand.
        this._rayCos = new Float64Array(4);
        this._raySin = new Float64Array(4);

        // Byte -> RGBA palette. Backing Uint8ClampedArray for
        // setLegend's byte-level writes; Uint32 view over the same
        // buffer for the paint loop's one-word-per-pixel store.
        this.byteToRgba = new Uint8ClampedArray(256 * 4);
        this.byteToRgba32 = new Uint32Array(this.byteToRgba.buffer);
        // Byte -> priority for the cell reduction; 0 = paints nothing.
        // 16 bits: a radar can have 250+ normal levels, each above the
        // last.
        this.bytePriority = new Uint16Array(256);
        this.legend = cfg.legend;
        this.clutterFilter = cfg.clutterFilter;
        this.setLegend(this.legend, this.clutterFilter);

        // rAF coalescer for putImageData uploads. Spoke painting
        // mutates this.imageData32 synchronously per WS frame, but
        // the GPU upload is deferred to the next animation frame so
        // multiple WS frames landing inside one rAF batch into a
        // single upload of their union dirty rect. Persistent across
        // frames; reset to "empty" after each flush. The frame callback
        // is bound once, not built per scheduled upload.
        this._paintPending = false;
        this._onPaintFrame = () => {
            this._paintPending = false;
            this._flushPaint();
        };
        this.dirty = {
            minX: Infinity, minY: Infinity,
            maxX: -Infinity, maxY: -Infinity,
        };
        this.disposed = false;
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
    setLegend(legend, clutterFilter) {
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
                rgba = TRANSPARENT;
            }
            this.byteToRgba[i * 4 + 0] = rgba[0];
            this.byteToRgba[i * 4 + 1] = rgba[1];
            this.byteToRgba[i * 4 + 2] = rgba[2];
            this.byteToRgba[i * 4 + 3] = rgba[3];
            this.bytePriority[i] = rgba[3] === 0 ? 0 : pixelPriority(type, i);
        }
    }

    /** Apply the helm's clutter-filter setting to this picture. */
    setClutterFilter(enabled) {
        this.clutterFilter = !!enabled;
        this.setLegend(this.legend, this.clutterFilter);
    }

    /**
     * Blank the picture and every piece of per-revolution paint state:
     * pixels, sweep stamps, and the sparse-fill anchor. Used whenever
     * the painted pixels stop describing the current geometry.
     */
    reset() {
        this._clearCanvas();
        this.stamp.fill(0);
        this.sweep = 1;
        this.lastWireAngle = -1;
        this.lastDisplayIndex = -1;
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
        const d = this.dirty;
        d.minX = Infinity; d.minY = Infinity;
        d.maxX = -Infinity; d.maxY = -Infinity;
    }

    /** Upload the pixels painted since the last upload in the next
     *  animation frame. Nothing is scheduled when no pixel changed
     *  (open water + a spoke matching what was already there). */
    scheduleUpload() {
        const d = this.dirty;
        if (d.maxX < d.minX || d.maxY < d.minY) return;
        if (this._paintPending) return;
        this._paintPending = true;
        requestAnimationFrame(this._onPaintFrame);
    }

    _flushPaint() {
        if (this.disposed) return;
        const d = this.dirty;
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
     * spoke when a sparse radar left a short gap. The changed pixels
     * grow `this.dirty`; scheduleUpload shows them.
     *
     * @param {Spoke} spoke
     * @param {number|null} headingRad  own true heading, null when unknown
     * @param {boolean} useWireBearing  the helm trusts the wire bearing
     * @param {number} alignmentSpokes  helm bearing trim in spoke units
     * @returns {boolean} false when the spoke has no north-up position
     *                    (no true heading and no wire bearing).
     */
    paintSpoke(spoke, headingRad, useWireBearing, alignmentSpokes) {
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

        const index = computeSpokeIndex(spoke, headingRad, n, useWireBearing, alignmentSpokes);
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
        this._paintWedge(first, count, spoke.data, seq, this.dirty);
        return true;
    }

    /**
     * Paints `bytes` over the wedge of north-up spokes first ..
     * first + count - 1, out to `radiusPx`. Rays are spread evenly
     * across the wedge, SUBRAY_SPACING_PX apart at its rim, so the
     * wedge has no holes however coarse the radar or wide the
     * sparse-fill gap. Pixel p along a ray covers cells
     * [p * len / radiusPx, (p+1) * len / radiusPx) (at least one); the
     * cell with the highest priority wins, reduced once per radius for
     * all rays. Multiplied before the division: a rounded quotient can
     * end the last pixel one cell short and lose an echo at the rim.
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
        const centre = this.canvasRadius;
        const w = this.canvasSize;
        const data32 = this.imageData32;
        const stamp = this.stamp;
        const halfRevolution = this.spokes >> 1;
        const lut32 = this.byteToRgba32;
        const prio = this.bytePriority;
        let minX = dirty.minX, maxX = dirty.maxX, minY = dirty.minY, maxY = dirty.maxY;
        for (let p = 0; p < steps; p++) {
            const c0 = (p * len / radiusPx) | 0;
            let c1 = ((p + 1) * len / radiusPx) | 0;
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

    /** Drop the pixel buffers (2 MB at maxSpokeLen 1024) now rather
     *  than whenever the owner is collected; a pending upload finds
     *  the painter disposed and does nothing. */
    dispose() {
        this.disposed = true;
        this.imageData = null;
        this.imageData32 = null;
        this.stamp = null;
        this.canvas = null;
    }
}

// --- helpers --------------------------------------------------------

export function parseHexRgba(hex) {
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
export function parseLegendColor(c) {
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
export function wrapSpoke(i, n) {
    return ((i % n) + n) % n;
}

/** Convert the boat's heading (radians, 0..2pi from true north) into
 *  the spoke-index offset that aligns a bow-relative `angle` field
 *  onto the canvas's north-up grid. Spokes per revolution determines
 *  the discretisation. */
export function headingToSpokeOffset(headingRad, spokesPerRevolution) {
    return Math.round(headingRad * spokesPerRevolution / (2 * Math.PI));
}

/**
 * Whether computeSpokeIndex places this spoke by its wire bearing
 * rather than its angle: the bearing is painted when trusted, or when
 * there is no own heading.
 */
export function paintsWireBearing(spoke, useWireBearing, headingRad) {
    return spoke.bearing != null && (useWireBearing || headingRad === null);
}

/**
 * Whether a spoke's angle (and, when it is the one painted, its
 * bearing) lies inside 0..spokes-1. Wrapping an outside value would
 * paint at a wrong bearing, e.g. a radar whose real spoke count
 * differs from its capabilities.
 */
export function spokeInRange(spoke, spokesPerRevolution, usesBearing) {
    const n = spokesPerRevolution;
    return spoke.angle >= 0 && spoke.angle < n
        && (!usesBearing || (spoke.bearing >= 0 && spoke.bearing < n));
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
export function computeSpokeIndex(spoke, headingRad, spokesPerRevolution, useWireBearing,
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
export function shouldSuppressLowReturn(pixelType, index, mediumReturn, filterEnabled) {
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
export function pixelPriority(pixelType, index) {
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

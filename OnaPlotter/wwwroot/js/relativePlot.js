/**
 * relativePlot.js - the relative-plot fallback renderer. While the chart
 * engine has no GPU context, a plain 2D canvas (no WebGL) shows own boat
 * at the centre, range rings, the anchor circle, the leg to the next
 * waypoint, the AIS targets, the AIS distress beacons and every active MOB.
 *
 * Renderer only: RelativePlotModel (C#) places, classifies, orders and
 * caps everything and packs one flat number array (layout below, pinned
 * against RelativePlotLayout.cs by RelativePlotLayoutParityTests). Positions
 * arrive as metres from own boat in screen axes (x right, y up), already
 * turned to the plot's orientation; this module only scales them.
 *
 * A draw allocates nothing: the record is copied into a reused
 * Float64Array on update, coordinates travel through a typed scratch
 * (never as arguments, which V8 would box), the palette strings are read
 * from the CSS tokens on attach and on a theme change, and the dash
 * patterns are module constants. Draws happen on update, resize, a
 * device-pixel-ratio change and a canvas context restore, never on a timer.
 *
 * Layout: the plot circle keeps clear of the alarm banner's band (top on a
 * wide screen, bottom on a phone), the HUD stacks, the quick bar and the
 * text legend (C# renders it; this module places it): beside the circle
 * when the screen is wide enough, else above it.
 *
 * Draw order, bottom to top: background, rings and north mark, anchor
 * circle, leg, targets (lowest priority first, so the most dangerous is on
 * top), own boat, distress beacons, MOB lines and marks (always last).
 *
 * The fallback element takes every pointer, touch and wheel event that
 * lands on it and stops it there, so no chart gesture (pan, long-press
 * menu) runs on the chart hidden underneath.
 */

/** Slots of the packed record. See RelativePlotLayout.cs. */
export const LAYOUT = Object.freeze({
    flags: 0,
    rangeM: 1,
    ringStepM: 2,
    ringCount: 3,
    upRad: 4,
    ownRotRad: 5,
    legFlags: 6,
    legX: 7,
    legY: 8,
    legArrivalM: 9,
    anchorFlags: 10,
    anchorX: 11,
    anchorY: 12,
    anchorRadiusM: 13,
    targetCount: 14,
    mobCount: 15,
    beaconCount: 16,
    headerLength: 17,
    targetStride: 5,
    beaconStride: 3,
    mobStride: 3,
});

/** Bits of the header flag slots and of a beacon's or MOB's flags. */
export const FLAG = Object.freeze({
    ownPosition: 1,
    fixLost: 2,
    ownRotation: 4,
    legPresent: 1,
    legClipped: 2,
    anchorPresent: 1,
    anchorIncomplete: 2,
    anchorRaising: 4,
    markPinned: 1,
});

/** A target's code: tone in bits 0-1, CPA band in bits 2-3, then flags. */
export const CODE = Object.freeze({
    toneMask: 3,
    toneShip: 0,
    toneBuddy: 1,
    toneDanger: 2,
    toneRadar: 3,
    bandShift: 2,
    bandMask: 12,
    bandNone: 0,
    bandWarn: 1,
    bandAlarm: 2,
    pinned: 32,
    hasRotation: 64,
});

/** Palette role -> CSS token, with the dark-theme value as fallback. */
export const PALETTE_TOKENS = Object.freeze({
    background: ['--sk-bg', '#0f1117'],
    ink: ['--sk-text', '#e2e8f0'],
    ring: ['--map-radar-ring', '#94a3b8'],
    own: ['--map-own', '#ec4899'],
    buddy: ['--map-buddy', '#e9c46a'],
    danger: ['--map-danger', '#c4453e'],
    radar: ['--map-radar', '#b08d5a'],
    warn: ['--sev-warn', '#f59e0b'],
    mob: ['--map-mob', '#ef4444'],
    anchor: ['--map-anchor-ok', '#22c55e'],
    leg: ['--map-bearing', '#06b6d4'],
});

// Sizes in CSS pixels.
/** Room between the plot circle and the edge of its area: the north mark
 * and pinned marks on the rim fit inside it. */
export const RIM_MARGIN_PX = 22;
/** Gap around the legend. */
export const GAP_PX = 8;
/** Band kept clear at the top for the alarm banner even while none shows,
 * so the plot doesn't jump when a MOB or CPA alarm raises one. */
export const BANNER_RESERVE_PX = 56;
/** The widest the legend gets beside the circle, as a fraction of the
 * width; past it the legend goes above the circle. */
export const SIDE_LEGEND_FRACTION = 0.28;
const OWN_SIZE_PX = 13;
const TARGET_SIZE_PX = 8;
const TARGET_DOT_PX = 4.5;
const BAND_RING_PX = 11;
const BEACON_RADIUS_PX = 9;
const MOB_RADIUS_PX = 11;
const WAYPOINT_RADIUS_PX = 4;
const NORTH_MARK_PX = 9;
/** A mark's ink cross reaches this fraction of its radius. */
const CROSS_FRACTION = 0.58;

const SOLID = [];
const DASHED = [7, 5];
const DOTTED = [2, 4];

// Slots of a frame (plotFrame's out array).
export const FRAME = Object.freeze({ cx: 0, cy: 1, rim: 2, legendX: 3, legendY: 4, side: 5, length: 6 });

// Slots of an insets array: how far in from each edge the plot must keep
// clear (the alarm banner, the HUD stacks, the quick bar).
export const INSET = Object.freeze({ top: 0, right: 1, bottom: 2, left: 3, length: 4 });

/** Below this radius the HUD insets give up their room: a circle hidden
 * a little under a HUD card beats one too small to read. The alarm
 * banner's band always holds. */
export const MIN_USEFUL_RIM_PX = 80;

/**
 * Where the plot circle and the legend go on a w x h canvas (CSS px) with
 * a legendW x legendH legend, inside the `insets` (INSET slots). Writes
 * [cx, cy, rim, legendX, legendY, side] into `out`; allocates nothing.
 * Beside the circle when the free area is wide enough for the legend at
 * its widest (SIDE_LEGEND_FRACTION) without shrinking the circle, else
 * above it; the circle never reaches the insets or the legend:
 *   1024 x 700, legend 200 x 80, top inset 56:  side, legend at (8, 64)
 *    768 x 1000, legend 300 x 80, top inset 56: top, circle below y 152
 */
export function plotFrame(w, h, legendW, legendH, insets, out) {
    const x0 = insets[INSET.left];
    const y0 = insets[INSET.top];
    const x1 = w - insets[INSET.right];
    const y1 = h - insets[INSET.bottom];
    const aw = x1 - x0;
    const ah = y1 - y0;
    const sideRoom = aw - w * SIDE_LEGEND_FRACTION - 3 * GAP_PX;
    const side = aw > ah && sideRoom >= ah;
    let areaX0, areaY0, legendX;
    const legendY = y0 + GAP_PX;
    if (side) {
        legendX = x0 + GAP_PX;
        areaX0 = legendX + legendW + GAP_PX;
        areaY0 = y0;
    } else {
        legendX = x0 + (aw - legendW) / 2;
        areaX0 = x0;
        areaY0 = legendY + legendH + GAP_PX;
    }
    const areaW = x1 - areaX0;
    const areaH = y1 - areaY0;
    const half = (areaW < areaH ? areaW : areaH) / 2 - RIM_MARGIN_PX;
    out[FRAME.cx] = areaX0 + areaW / 2;
    out[FRAME.cy] = areaY0 + areaH / 2;
    out[FRAME.rim] = half > 1 ? half : 1;
    out[FRAME.legendX] = legendX;
    out[FRAME.legendY] = legendY;
    out[FRAME.side] = side ? 1 : 0;
}

/** The chart chrome the plot keeps clear of besides the alarm banner. */
export const HUD_OBSTACLES = '.hud-stack, .chart-quick-bar';

/**
 * Measures what the plot must keep clear of, relative to `root` (the
 * fallback element), into `all` (banner, HUD stacks, quick bar) and
 * `banner` (the banner alone), both INSET arrays. The alarm banner stack
 * reserves its band at the edge it sits on: the top on a wide screen, the
 * bottom on a phone, at least BANNER_RESERVE_PX even while empty. A HUD
 * stack or the quick bar reserves the edge it costs least to keep clear of
 * (a tall corner stack the side, a wide one the top or bottom).
 */
export function measureInsets(root, doc, all, banner) {
    for (let i = 0; i < INSET.length; i++) { all[i] = 0; banner[i] = 0; }
    const r = root.getBoundingClientRect();
    if (!(r.width > 0) || !(r.height > 0)) return;
    const stack = doc.querySelector('.alarm-banner-stack');
    if (stack) {
        const b = stack.getBoundingClientRect();
        const atTop = b.top - r.top < r.height / 2;
        const reach = b.height > 0 ? (atTop ? b.bottom - r.top : r.bottom - b.top) + GAP_PX : 0;
        const edge = atTop ? INSET.top : INSET.bottom;
        banner[edge] = reach > BANNER_RESERVE_PX ? reach : BANNER_RESERVE_PX;
    }
    for (let i = 0; i < INSET.length; i++) all[i] = banner[i];
    for (const el of doc.querySelectorAll(HUD_OBSTACLES)) {
        const e = el.getBoundingClientRect();
        if (!(e.width > 0) || !(e.height > 0)) continue;
        if (e.right <= r.left || e.left >= r.right || e.bottom <= r.top || e.top >= r.bottom) continue;
        // The depth each edge would need, as a share of the side it eats.
        const top = e.bottom - r.top + GAP_PX;
        const bottom = r.bottom - e.top + GAP_PX;
        const left = e.right - r.left + GAP_PX;
        const right = r.right - e.left + GAP_PX;
        let edge = INSET.top, cost = top / r.height;
        if (bottom / r.height < cost) { edge = INSET.bottom; cost = bottom / r.height; }
        if (left / r.width < cost) { edge = INSET.left; cost = left / r.width; }
        if (right / r.width < cost) { edge = INSET.right; }
        const depth = edge === INSET.top ? top : edge === INSET.bottom ? bottom : edge === INSET.left ? left : right;
        if (depth > all[edge]) all[edge] = depth;
    }
}

/** A fresh plot state with the fallback palette and room for a typical
 * record; its frame is the canvas centre until a layout runs. */
export function createPlotState() {
    const palette = {};
    for (const role of Object.keys(PALETTE_TOKENS)) palette[role] = PALETTE_TOKENS[role][1];
    return {
        data: new Float64Array(LAYOUT.headerLength + 64 * LAYOUT.targetStride + 8 * LAYOUT.mobStride),
        length: 0,
        cssWidth: 0,
        cssHeight: 0,
        legendWidth: 0,
        legendHeight: 0,
        // What the plot keeps clear of (INSET slots): everything, and the
        // alarm banner alone.
        insets: new Float64Array(INSET.length),
        bannerInsets: new Float64Array(INSET.length),
        frame: new Float64Array(FRAME.length),
        palette,
    };
}

/** Recomputes the state's frame from its size, legend and insets; the HUD
 * insets give way when they would leave the circle under
 * MIN_USEFUL_RIM_PX. */
export function layoutPlot(state) {
    plotFrame(state.cssWidth, state.cssHeight, state.legendWidth, state.legendHeight, state.insets, state.frame);
    if (state.frame[FRAME.rim] >= MIN_USEFUL_RIM_PX) return;
    plotFrame(state.cssWidth, state.cssHeight, state.legendWidth, state.legendHeight, state.bannerInsets, state.frame);
}

/** Copies a packed record into the state, growing its buffer only when the
 * record outgrows it. */
export function setPlotData(state, packed) {
    const n = packed.length;
    if (n > state.data.length) state.data = new Float64Array(Math.max(n, state.data.length * 2));
    const d = state.data;
    for (let i = 0; i < n; i++) d[i] = packed[i];
    state.length = n;
}

/** Re-reads the palette from computed CSS (night mode, theme flips). */
export function readPalette(state, style) {
    for (const role of Object.keys(PALETTE_TOKENS)) {
        const [token, fallback] = PALETTE_TOKENS[role];
        const v = style.getPropertyValue(token).trim();
        state.palette[role] = v || fallback;
    }
}

// Per-frame geometry shared by the draw helpers. Doubles travel through
// this scratch instead of as arguments: V8 boxes a non-integer number
// passed to a function it doesn't inline, so a coordinate argument would
// cost a heap allocation per target per frame. Helpers take only the
// context, the palette, the record and integer slots.
const F = new Float64Array(8);
const F_CX = 0;      // plot centre, CSS px
const F_CY = 1;
const F_SCALE = 2;   // CSS px per metre
const F_RIM = 3;     // plot radius, CSS px
const F_X = 4;       // the mark being drawn, CSS px
const F_Y = 5;
const F_ROT = 6;     // its rotation, radians clockwise from screen up
const F_R = 7;       // its radius, CSS px

/**
 * Draws the record held in `state` on a 2D context whose transform maps
 * CSS pixels (state.cssWidth x state.cssHeight), in the state's frame.
 * Allocates nothing.
 */
export function drawPlot(ctx, state) {
    const w = state.cssWidth;
    const h = state.cssHeight;
    if (!(w > 0) || !(h > 0)) return;
    const p = state.palette;
    ctx.globalAlpha = 1;
    ctx.setLineDash(SOLID);
    ctx.fillStyle = p.background;
    ctx.fillRect(0, 0, w, h);
    if (state.length < LAYOUT.headerLength) return;

    const d = state.data;
    const frame = state.frame;
    F[F_CX] = frame[FRAME.cx];
    F[F_CY] = frame[FRAME.cy];
    F[F_RIM] = frame[FRAME.rim];
    const rangeM = d[LAYOUT.rangeM];
    F[F_SCALE] = rangeM > 0 ? F[F_RIM] / rangeM : 0;
    const flags = d[LAYOUT.flags];

    drawRings(ctx, p, d);
    if ((flags & FLAG.ownPosition) === 0) return;

    drawAnchor(ctx, p, d);
    drawLeg(ctx, p, d);

    const targets = d[LAYOUT.targetCount];
    const beacons = d[LAYOUT.beaconCount];
    const mobs = d[LAYOUT.mobCount];
    const targetStart = LAYOUT.headerLength;
    for (let i = targets - 1; i >= 0; i--) drawTarget(ctx, p, d, targetStart + i * LAYOUT.targetStride);
    ctx.globalAlpha = 1;

    drawOwnBoat(ctx, p, d);

    const beaconStart = targetStart + targets * LAYOUT.targetStride;
    for (let i = 0; i < beacons; i++) drawBeacon(ctx, p, d, beaconStart + i * LAYOUT.beaconStride);
    const mobStart = beaconStart + beacons * LAYOUT.beaconStride;
    for (let i = 0; i < mobs; i++) drawMob(ctx, p, d, mobStart + i * LAYOUT.mobStride);
}

/** Puts the record's screen metres at slots `at`, `at + 1` into F_X /
 * F_Y as CSS px. */
function place(d, at) {
    F[F_X] = F[F_CX] + d[at] * F[F_SCALE];
    F[F_Y] = F[F_CY] - d[at + 1] * F[F_SCALE];
}

function drawRings(ctx, p, d) {
    const cx = F[F_CX];
    const cy = F[F_CY];
    const step = d[LAYOUT.ringStepM] * F[F_SCALE];
    const count = d[LAYOUT.ringCount];
    ctx.strokeStyle = p.ring;
    ctx.lineWidth = 1;
    ctx.globalAlpha = 0.7;
    for (let i = 1; i <= count; i++) {
        ctx.beginPath();
        ctx.arc(cx, cy, i * step, 0, Math.PI * 2);
        ctx.stroke();
    }
    ctx.globalAlpha = 1;
    // North mark on the rim: a small filled triangle pointing outwards.
    const a = -d[LAYOUT.upRad];
    const sx = Math.sin(a);
    const sy = Math.cos(a);
    const rim = F[F_RIM];
    const baseX = cx + sx * rim;
    const baseY = cy - sy * rim;
    const half = NORTH_MARK_PX * 0.55;
    ctx.fillStyle = p.ink;
    ctx.beginPath();
    ctx.moveTo(cx + sx * (rim + NORTH_MARK_PX), cy - sy * (rim + NORTH_MARK_PX));
    ctx.lineTo(baseX + sy * half, baseY + sx * half);
    ctx.lineTo(baseX - sy * half, baseY - sx * half);
    ctx.closePath();
    ctx.fill();
}

function drawAnchor(ctx, p, d) {
    const flags = d[LAYOUT.anchorFlags];
    if ((flags & FLAG.anchorPresent) === 0) return;
    place(d, LAYOUT.anchorX);
    // A comparison, not Math.max: mixing a double and the integer 2 there
    // boxes the result.
    const r = d[LAYOUT.anchorRadiusM] * F[F_SCALE];
    F[F_R] = r > 2 ? r : 2;
    const incomplete = (flags & FLAG.anchorIncomplete) !== 0;
    const color = incomplete ? p.warn : p.anchor;
    ctx.globalAlpha = (flags & FLAG.anchorRaising) !== 0 ? 0.45 : 1;
    ctx.strokeStyle = color;
    ctx.fillStyle = color;
    ctx.lineWidth = 2;
    ctx.setLineDash(incomplete ? DASHED : SOLID);
    strokeCircle(ctx);
    ctx.setLineDash(SOLID);
    F[F_R] = 3;
    fillCircle(ctx);
    ctx.globalAlpha = 1;
}

// A circle of radius F_R round (F_X, F_Y), stroked / filled.
function strokeCircle(ctx) {
    ctx.beginPath();
    ctx.arc(F[F_X], F[F_Y], F[F_R], 0, Math.PI * 2);
    ctx.stroke();
}

function fillCircle(ctx) {
    ctx.beginPath();
    ctx.arc(F[F_X], F[F_Y], F[F_R], 0, Math.PI * 2);
    ctx.fill();
}

function drawLeg(ctx, p, d) {
    const flags = d[LAYOUT.legFlags];
    if ((flags & FLAG.legPresent) === 0) return;
    place(d, LAYOUT.legX);
    const x = F[F_X];
    const y = F[F_Y];
    ctx.strokeStyle = p.leg;
    ctx.lineWidth = 2;
    ctx.setLineDash(DASHED);
    ctx.beginPath();
    ctx.moveTo(F[F_CX], F[F_CY]);
    ctx.lineTo(x, y);
    ctx.stroke();
    ctx.setLineDash(SOLID);
    if ((flags & FLAG.legClipped) !== 0) return;
    ctx.fillStyle = p.leg;
    ctx.beginPath();
    ctx.arc(x, y, WAYPOINT_RADIUS_PX, 0, Math.PI * 2);
    ctx.fill();
    const arrival = d[LAYOUT.legArrivalM] * F[F_SCALE];
    if (arrival > WAYPOINT_RADIUS_PX) {
        ctx.lineWidth = 1;
        ctx.setLineDash(DOTTED);
        ctx.beginPath();
        ctx.arc(x, y, arrival, 0, Math.PI * 2);
        ctx.stroke();
        ctx.setLineDash(SOLID);
    }
}

function toneColor(p, code) {
    switch (code & CODE.toneMask) {
        case CODE.toneBuddy: return p.buddy;
        case CODE.toneDanger: return p.danger;
        case CODE.toneRadar: return p.radar;
        default: return p.ink;
    }
}

function drawTarget(ctx, p, d, at) {
    place(d, at);
    const code = d[at + 3];
    const band = (code & CODE.bandMask) >> CODE.bandShift;
    // The chart marker's staleness fade: a target not heard from for a
    // while dims as it does on the chart.
    ctx.globalAlpha = d[at + 4];
    ctx.lineWidth = 2;
    const color = toneColor(p, code);
    ctx.fillStyle = color;
    ctx.strokeStyle = color;
    if ((code & CODE.hasRotation) !== 0) {
        F[F_ROT] = d[at + 2];
        boatPath(ctx, TARGET_SIZE_PX);
    } else {
        ctx.beginPath();
        ctx.arc(F[F_X], F[F_Y], TARGET_DOT_PX, 0, Math.PI * 2);
    }
    // A target beyond the range sits on the rim, hollow.
    if ((code & CODE.pinned) !== 0) ctx.stroke();
    else ctx.fill();
    if (band !== CODE.bandNone) drawBandRing(ctx, p, band === CODE.bandAlarm);
}

// The CPA band's ring round the mark at (F_X, F_Y): alarm in the danger
// colour and heavier, warning in the warn colour. Kept out of drawTarget
// so every draw helper stays small enough for V8 to inline its context
// calls; a call it doesn't inline boxes each number argument.
function drawBandRing(ctx, p, alarm) {
    ctx.strokeStyle = alarm ? p.danger : p.warn;
    ctx.lineWidth = alarm ? 3 : 2;
    ctx.beginPath();
    ctx.arc(F[F_X], F[F_Y], BAND_RING_PX, 0, Math.PI * 2);
    ctx.stroke();
}

function drawOwnBoat(ctx, p, d) {
    const flags = d[LAYOUT.flags];
    const fixLost = (flags & FLAG.fixLost) !== 0;
    ctx.fillStyle = p.own;
    ctx.strokeStyle = fixLost ? p.warn : p.own;
    ctx.lineWidth = 2;
    F[F_X] = F[F_CX];
    F[F_Y] = F[F_CY];
    if ((flags & FLAG.ownRotation) !== 0) {
        F[F_ROT] = d[LAYOUT.ownRotRad];
        boatPath(ctx, OWN_SIZE_PX);
    } else {
        ctx.beginPath();
        ctx.arc(F[F_X], F[F_Y], OWN_SIZE_PX * 0.5, 0, Math.PI * 2);
    }
    // A stale fix shows the boat hollow, outlined in the warning colour.
    if (fixLost) {
        ctx.setLineDash(DASHED);
        ctx.stroke();
        ctx.setLineDash(SOLID);
    } else {
        ctx.fill();
    }
}

// An AIS distress beacon (SART, AIS-MOB, EPIRB) at its slot: a circle in
// the MOB colour with a cross, filled in range, hollow when pinned to the
// rim beyond it.
function drawBeacon(ctx, p, d, at) {
    place(d, at);
    ctx.strokeStyle = p.mob;
    ctx.fillStyle = p.mob;
    ctx.lineWidth = 2;
    F[F_R] = BEACON_RADIUS_PX;
    if ((d[at + 2] & FLAG.markPinned) !== 0) strokeCircle(ctx);
    else fillCircle(ctx);
    drawCross(ctx, p, BEACON_RADIUS_PX);
}

function drawMob(ctx, p, d, at) {
    place(d, at);
    ctx.strokeStyle = p.mob;
    ctx.fillStyle = p.mob;
    ctx.lineWidth = 2;
    ctx.setLineDash(DASHED);
    ctx.beginPath();
    ctx.moveTo(F[F_CX], F[F_CY]);
    ctx.lineTo(F[F_X], F[F_Y]);
    ctx.stroke();
    ctx.setLineDash(SOLID);
    F[F_R] = MOB_RADIUS_PX;
    // Filled in range, hollow when pinned to the rim beyond it.
    if ((d[at + 2] & FLAG.markPinned) !== 0) strokeCircle(ctx);
    else fillCircle(ctx);
    drawCross(ctx, p, MOB_RADIUS_PX);
}

// An ink cross on the mark of integer radius `radius` at (F_X, F_Y). The
// radius goes in whole: a fractional argument would be boxed.
function drawCross(ctx, p, radius) {
    const k = radius * CROSS_FRACTION;
    const x = F[F_X];
    const y = F[F_Y];
    ctx.strokeStyle = p.ink;
    ctx.lineWidth = 2.5;
    ctx.beginPath();
    ctx.moveTo(x - k, y - k);
    ctx.lineTo(x + k, y + k);
    ctx.moveTo(x + k, y - k);
    ctx.lineTo(x - k, y + k);
    ctx.stroke();
}

// A boat-shaped triangle at (F_X, F_Y) pointing along F_ROT, as a path
// ready to fill or stroke: tip (0, -size), corners (+-0.6 size, 0.7 size)
// in the boat frame (canvas y grows downwards).
function boatPath(ctx, size) {
    const x = F[F_X];
    const y = F[F_Y];
    const s = Math.sin(F[F_ROT]);
    const c = Math.cos(F[F_ROT]);
    const bx = size * 0.6;
    const by = size * 0.7;
    ctx.beginPath();
    ctx.moveTo(x + size * s, y - size * c);
    ctx.lineTo(x + bx * c - by * s, y + bx * s + by * c);
    ctx.lineTo(x - bx * c - by * s, y - bx * s + by * c);
    ctx.closePath();
}

// --- DOM glue: the Blazor entry points ---------------------------------

/** The events the fallback swallows: every way a finger, pen or mouse
 * steers a chart gesture. pointerdown (and keydown, never listened to)
 * go on bubbling: the deadman alarm counts them at the document as "the
 * helm is here", and no chart gesture can start without the moves that
 * follow. */
export const SWALLOWED_EVENTS = Object.freeze([
    'pointermove', 'pointerup', 'pointercancel',
    'touchstart', 'touchmove', 'touchend',
    'mousedown', 'mousemove', 'mouseup', 'click', 'dblclick', 'contextmenu', 'wheel',
]);
// Not passive, so touch and wheel defaults (scroll, zoom, the iOS
// long-press callout) can be cancelled.
const SWALLOW_OPTIONS = Object.freeze({ passive: false });

function swallow(e) {
    e.stopPropagation();
    if (e.cancelable && e.type !== 'mousedown') e.preventDefault();
}

let attached = null;
let updateFailed = false;

/** Re-measures size, legend and what to keep clear of, places the legend
 * and draws. Runs from the resize, theme / banner, pixel-ratio and
 * context-restore hooks, never from update. */
function relayout() {
    if (!attached) return;
    const { canvas, root, legend, state, resize } = attached;
    const rect = canvas.getBoundingClientRect();
    const dpr = window.devicePixelRatio || 1;
    state.cssWidth = rect.width;
    state.cssHeight = rect.height;
    const lr = legend.getBoundingClientRect();
    state.legendWidth = lr.width;
    state.legendHeight = lr.height;
    measureInsets(root, document, state.insets, state.bannerInsets);
    // HUD cards grow and shrink with their content: follow each one.
    for (const el of document.querySelectorAll(HUD_OBSTACLES)) resize.observe(el);
    layoutPlot(state);
    const frame = state.frame;
    legend.dataset.layout = frame[FRAME.side] === 1 ? 'side' : 'top';
    legend.style.left = frame[FRAME.legendX] + 'px';
    legend.style.top = frame[FRAME.legendY] + 'px';
    const pw = Math.max(1, Math.round(rect.width * dpr));
    const ph = Math.max(1, Math.round(rect.height * dpr));
    if (canvas.width !== pw) canvas.width = pw;
    if (canvas.height !== ph) canvas.height = ph;
    attached.ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    drawPlot(attached.ctx, state);
}

/** The resize observer's callback: the relayout runs in the next animation
 * frame, once per frame. Run inside the callback, its own writes (the
 * legend's layout and position, newly observed HUD cards) are sizes the
 * browser must deliver in the same pass, which it reports as a
 * "ResizeObserver loop" error and the error relay turns into a client
 * error. */
function onResize() {
    const a = attached;
    if (!a || a.relayoutQueued) return;
    a.relayoutQueued = true;
    requestAnimationFrame(() => {
        a.relayoutQueued = false;
        if (attached === a) relayout();
    });
}

function onThemeOrBanner() {
    if (!attached) return;
    readPalette(attached.state, getComputedStyle(attached.canvas));
    relayout();
}

// A device-pixel-ratio change (window dragged to another screen, zoom)
// fires a resolution query for the old ratio; re-armed for each new one.
function armDprWatch() {
    if (!attached || typeof window.matchMedia !== 'function') return;
    const mq = window.matchMedia('(resolution: ' + (window.devicePixelRatio || 1) + 'dppx)');
    attached.dprQuery = mq;
    mq.addEventListener('change', onDprChange, { once: true });
}

function onDprChange() {
    if (!attached) return;
    relayout();
    armDprWatch();
}

/**
 * Takes over the fallback's canvas, its root element (input is swallowed
 * there) and its legend (placed beside or above the circle). Called once
 * the fallback first renders, hidden or not, so the module and palette are
 * ready before a context is lost. Returns false when the canvas has no 2D
 * context (the caller retries).
 */
export function attach(canvas, root, legend) {
    if (attached) detach(attached.canvas);
    const ctx = canvas.getContext('2d');
    if (!ctx) return false;
    const state = createPlotState();
    readPalette(state, getComputedStyle(canvas));
    const resize = new ResizeObserver(onResize);
    const theme = new MutationObserver(onThemeOrBanner);
    attached = { canvas, root, legend, ctx, state, resize, theme, dprQuery: null, relayoutQueued: false };
    resize.observe(canvas);
    resize.observe(legend);
    // Theme and night mode are classes on <html>; the banner height is an
    // inline custom property there (alarmBannerLayout.js).
    theme.observe(document.documentElement, { attributes: true, attributeFilter: ['class', 'style'] });
    // A 2D canvas can lose its backing store too (GPU reset, memory
    // pressure); the browser restores it blank.
    canvas.addEventListener('contextrestored', relayout);
    for (const type of SWALLOWED_EVENTS) root.addEventListener(type, swallow, SWALLOW_OPTIONS);
    armDprWatch();
    relayout();
    return true;
}

/** Shows a new packed record. A failure is logged once and never thrown
 * back to the page: the alarm banner and HUD still carry the picture. */
export function update(packed) {
    if (!attached) return;
    try {
        // No layout reads: the legend's own resize (C# re-rendered it)
        // relays out through the observer.
        setPlotData(attached.state, packed);
        drawPlot(attached.ctx, attached.state);
    } catch (e) {
        if (!updateFailed) {
            updateFailed = true;
            console.warn('[relativePlot] update failed; later failures are not logged', e);
        }
    }
}

/** Re-reads the palette (night mode, theme) and redraws. */
export function refreshPalette() {
    onThemeOrBanner();
}

/** Releases `canvas`. A late release from a fallback instance that was
 * replaced leaves the new one attached. */
export function detach(canvas) {
    if (!attached || attached.canvas !== canvas) return;
    const a = attached;
    attached = null;
    a.resize.disconnect();
    a.theme.disconnect();
    a.canvas.removeEventListener('contextrestored', relayout);
    for (const type of SWALLOWED_EVENTS) a.root.removeEventListener(type, swallow, SWALLOW_OPTIONS);
    if (a.dprQuery) a.dprQuery.removeEventListener('change', onDprChange);
}

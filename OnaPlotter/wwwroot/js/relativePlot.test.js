// Tests for the relative-plot fallback renderer: geometry (centre, scale,
// screen axes), the layout that keeps the circle clear of the legend and the
// alarm banner, what each record field draws, the paint order (targets
// lowest priority first, own boat over them, beacons, MOB always last), the
// staleness fade, the palette, records of any length, the Blazor entry points (input
// swallowed, theme / context-restore / pixel-ratio redraws, detach of the
// right canvas, a failing update contained). A fake 2D context records the calls; no browser is needed.
// Run with: node --test OnaPlotter/wwwroot/js/relativePlot.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { appCssText } from '../../../scripts/app-css.mjs';
import { attachDeadman, detachDeadman } from './deadman.js';
import {
    LAYOUT, FLAG, CODE, FRAME, INSET, PALETTE_TOKENS, RIM_MARGIN_PX, GAP_PX, BANNER_RESERVE_PX, SIDE_LEGEND_FRACTION,
    SWALLOWED_EVENTS, MIN_USEFUL_RIM_PX,
    createPlotState, setPlotData, readPalette, drawPlot, plotFrame, layoutPlot, measureInsets,
    attach, update, detach,
} from './relativePlot.js';

// --- helpers ------------------------------------------------------------

/** Builds a packed record as RelativePlotModel does. */
function record({
    flags = FLAG.ownPosition, rangeM = 1000, ringStepM = 250, ringCount = 4, upRad = 0,
    ownRotRad = 0, leg = null, anchor = null, targets = [], beacons = [], mobs = [],
} = {}) {
    const r = new Array(LAYOUT.headerLength).fill(0);
    r[LAYOUT.flags] = flags;
    r[LAYOUT.rangeM] = rangeM;
    r[LAYOUT.ringStepM] = ringStepM;
    r[LAYOUT.ringCount] = ringCount;
    r[LAYOUT.upRad] = upRad;
    r[LAYOUT.ownRotRad] = ownRotRad;
    if (leg) {
        r[LAYOUT.legFlags] = FLAG.legPresent | (leg.clipped ? FLAG.legClipped : 0);
        r[LAYOUT.legX] = leg.x;
        r[LAYOUT.legY] = leg.y;
        r[LAYOUT.legArrivalM] = leg.arrival ?? 0;
    }
    if (anchor) {
        r[LAYOUT.anchorFlags] = FLAG.anchorPresent
            | (anchor.incomplete ? FLAG.anchorIncomplete : 0)
            | (anchor.raising ? FLAG.anchorRaising : 0);
        r[LAYOUT.anchorX] = anchor.x;
        r[LAYOUT.anchorY] = anchor.y;
        r[LAYOUT.anchorRadiusM] = anchor.r;
    }
    r[LAYOUT.targetCount] = targets.length;
    r[LAYOUT.beaconCount] = beacons.length;
    r[LAYOUT.mobCount] = mobs.length;
    for (const t of targets) r.push(t.x, t.y, t.rot ?? 0, t.code ?? 0, t.opacity ?? 1);
    for (const b of beacons) r.push(b.x, b.y, b.pinned ? FLAG.markPinned : 0);
    for (const m of mobs) r.push(m.x, m.y, m.pinned ? FLAG.markPinned : 0);
    return r;
}

const code = ({ tone = CODE.toneShip, band = CODE.bandNone, pinned = false, rot = false } = {}) =>
    tone | (band << CODE.bandShift) | (pinned ? CODE.pinned : 0) | (rot ? CODE.hasRotation : 0);

/** A 2D context that logs each drawing call with the style in force. */
function recordingContext() {
    const ops = [];
    const ctx = {
        ops,
        fillStyle: '', strokeStyle: '', lineWidth: 1, globalAlpha: 1, dash: [],
        setLineDash(d) { this.dash = d; },
        setTransform() {},
        fillRect(x, y, w, h) { ops.push({ op: 'fillRect', args: [x, y, w, h], fill: this.fillStyle }); },
        beginPath() { ops.push({ op: 'beginPath' }); },
        closePath() {},
        moveTo(x, y) { ops.push({ op: 'moveTo', args: [x, y] }); },
        lineTo(x, y) { ops.push({ op: 'lineTo', args: [x, y] }); },
        arc(x, y, r) { ops.push({ op: 'arc', args: [x, y, r] }); },
        fill() { ops.push({ op: 'fill', fill: this.fillStyle, alpha: this.globalAlpha }); },
        stroke() {
            ops.push({ op: 'stroke', stroke: this.strokeStyle, width: this.lineWidth, alpha: this.globalAlpha, dash: this.dash });
        },
    };
    return ctx;
}

/** A state of `w` x `h` CSS px holding `packed`, with recognisable colours,
 * its frame the centred circle (the drawing tests pin the drawing against
 * a frame; the layout tests pin the frame). */
function stateWith(packed, w = 400, h = 400) {
    const s = createPlotState();
    for (const role of Object.keys(s.palette)) s.palette[role] = role;
    s.cssWidth = w;
    s.cssHeight = h;
    s.frame[FRAME.cx] = w / 2;
    s.frame[FRAME.cy] = h / 2;
    s.frame[FRAME.rim] = Math.min(w, h) / 2 - RIM_MARGIN_PX;
    setPlotData(s, packed);
    return s;
}

/** Index of the first paint op (fill / stroke) in the colour `role`. */
const firstPaint = (ops, role) => ops.findIndex(o => (o.op === 'fill' && o.fill === role) || (o.op === 'stroke' && o.stroke === role));
const lastPaint = (ops) => {
    for (let i = ops.length - 1; i >= 0; i--) if (ops[i].op === 'fill' || ops[i].op === 'stroke') return ops[i];
    return null;
};
const arcs = (ops) => ops.filter(o => o.op === 'arc').map(o => o.args);
const close = (a, b) => Math.abs(a - b) < 1e-9;

// 400 x 400, no legend or band: centre (200, 200), rim 200 - 22 = 178 px.
const CX = 200;
const RIM = 200 - RIM_MARGIN_PX;

// --- layout -------------------------------------------------------------------

/** Whether point (x, y) lies inside the rectangle. */
const inside = (x, y, l, t, w, h) => x >= l && x <= l + w && y >= t && y <= t + h;

/** An INSET array. */
const insetsOf = ({ top = 0, right = 0, bottom = 0, left = 0 } = {}) => {
    const a = new Float64Array(INSET.length);
    a[INSET.top] = top; a[INSET.right] = right; a[INSET.bottom] = bottom; a[INSET.left] = left;
    return a;
};

/**
 * Asserts that no position the plot can draw (anywhere on the disc, a mark
 * pinned on the rim, the north mark just past it) falls under the legend,
 * under any of `keepOut` ([left, top, width, height] rectangles) or off the
 * w x h canvas.
 */
function assertClear(f, w, h, lw, lh, keepOut, label) {
    const cx = f[FRAME.cx], cy = f[FRAME.cy], rim = f[FRAME.rim];
    const lx = f[FRAME.legendX], ly = f[FRAME.legendY];
    for (const [l, t, ow, oh] of keepOut) {
        for (const [px, py] of [[lx, ly], [lx + lw, ly], [lx, ly + lh], [lx + lw, ly + lh]]) {
            assert.ok(!inside(px, py, l, t, ow, oh), `legend corner under ${[l, t, ow, oh]}: ${label}`);
        }
    }
    assert.ok(lx >= 0 && lx + lw <= w && ly >= 0 && ly + lh <= h, `legend off the canvas: ${label}`);
    for (let deg = 0; deg < 360; deg += 5) {
        const a = deg * Math.PI / 180;
        for (const r of [0.25 * rim, 0.5 * rim, 0.75 * rim, 0.87 * rim, rim, rim + 9]) {
            const x = cx + Math.sin(a) * r;
            const y = cy - Math.cos(a) * r;
            const at = `${deg}° at ${r.toFixed(0)} px: ${label}`;
            assert.ok(x >= 0 && x <= w && y >= 0 && y <= h, `off the canvas, ${at}`);
            assert.ok(!inside(x, y, lx, ly, lw, lh), `under the legend, ${at}`);
            for (const [l, t, ow, oh] of keepOut) assert.ok(!inside(x, y, l, t, ow, oh), `under ${[l, t, ow, oh]}, ${at}`);
        }
    }
}

// iPad portrait and landscape, a phone, the 24" helm screen and a landscape
// just wide enough for the side legend; a one-line, a four-line (title,
// scale, a warning, a MOB) and a seven-line legend (two MOBs and beacons
// more), the empty and a two-banner band.
const SCREENS = [[768, 954], [1024, 698], [390, 700], [1920, 1000], [1180, 760], [930, 700]];
const LEGENDS = [[220, 22], [260, 84], [260, 150]];
const BANDS = [BANNER_RESERVE_PX, 130];

test('the plot circle never reaches the alarm banner band or the legend', () => {
    const f = new Float64Array(FRAME.length);
    for (const [w, h] of SCREENS) {
        for (const [lw0, lh] of LEGENDS) {
            for (const band of BANDS) {
                const insets = insetsOf({ top: band });
                plotFrame(w, h, lw0, lh, insets, f);
                // A side legend is never wider than the CSS lets it be.
                const lw = f[FRAME.side] === 1 ? Math.min(lw0, w * SIDE_LEGEND_FRACTION) : lw0;
                plotFrame(w, h, lw, lh, insets, f);
                assertClear(f, w, h, lw, lh, [[0, 0, w, band]], `${w}x${h} legend ${lw}x${lh} band ${band}`);
            }
        }
    }
});

test('a wide screen puts the legend beside the circle, a tall one above it', () => {
    const f = new Float64Array(FRAME.length);
    const top = insetsOf({ top: BANNER_RESERVE_PX });
    plotFrame(1024, 698, 260, 84, top, f);
    assert.equal(f[FRAME.side], 1);
    assert.equal(f[FRAME.legendX], GAP_PX);
    assert.equal(f[FRAME.legendY], BANNER_RESERVE_PX + GAP_PX);
    // Beside: the circle is as large as the height allows.
    assert.ok(close(f[FRAME.rim], (698 - BANNER_RESERVE_PX) / 2 - RIM_MARGIN_PX));

    plotFrame(768, 954, 260, 84, top, f);
    assert.equal(f[FRAME.side], 0);
    assert.equal(f[FRAME.legendX], (768 - 260) / 2);
    // Above: the circle starts under the legend.
    assert.ok(f[FRAME.cy] - f[FRAME.rim] - RIM_MARGIN_PX >= BANNER_RESERVE_PX + GAP_PX + 84 + GAP_PX - 1e-9);

    // Barely wider than tall: the side legend would shrink the circle.
    plotFrame(800, 760, 220, 22, top, f);
    assert.equal(f[FRAME.side], 0);
});

test('a tiny canvas still gets a circle of at least a pixel', () => {
    const f = new Float64Array(FRAME.length);
    plotFrame(20, 20, 10, 10, insetsOf({ top: BANNER_RESERVE_PX }), f);
    assert.equal(f[FRAME.rim], 1);
});

const rect = ([l, t, rw, rh]) => ({ left: l, top: t, width: rw, height: rh, right: l + rw, bottom: t + rh });
const element = (r, children = []) => ({ getBoundingClientRect: () => rect(r), children });
/** A corner HUD stack as the CSS lays it out: a size container, so its own
 * box is zero wide and its cards overflow it. */
const stack = (...cards) => element([8, 8, 0, 100], cards.map((c) => element(c)));

/** A document with the given alarm banner stack rectangle
 * ([left, top, width, height]) and HUD obstacles, and the root rectangle. */
function layoutDocument(w, h, { banner = null, hud = [] } = {}) {
    return {
        root: element([0, 0, w, h]),
        doc: {
            querySelector: (sel) => (sel === '.alarm-banner-stack' && banner ? element(banner) : null),
            querySelectorAll: () => hud,
        },
    };
}

/** Lays a state out as relayout() does, from a layout document. */
function layoutIn(w, h, lw, lh, layout) {
    const s = createPlotState();
    s.cssWidth = w;
    s.cssHeight = h;
    s.legendWidth = lw;
    s.legendHeight = lh;
    measureInsets(layout.root, layout.doc, s.insets, s.bannerInsets);
    layoutPlot(s);
    return s;
}

test('on a phone the alarm banner at the bottom keeps the plot above it, not off screen', () => {
    // The compact tier puts the banner stack at the bottom: a MOB banner
    // showing must not collapse the plot to a pixel. Portrait and landscape.
    for (const [w, h, banner] of [[390, 760, [10, 640, 370, 100]], [760, 390, [100, 300, 560, 80]]]) {
        const layout = layoutDocument(w, h, { banner });
        const s = layoutIn(w, h, 240, 64, layout);
        const label = `${w}x${h}`;
        assert.equal(s.insets[INSET.top], 0, label);
        assert.equal(s.insets[INSET.bottom], h - banner[1] + GAP_PX, label);
        assert.ok(s.frame[FRAME.rim] >= MIN_USEFUL_RIM_PX, `rim ${s.frame[FRAME.rim]}: ${label}`);
        assertClear(s.frame, w, h, 240, 64, [banner], label);
    }
});

test('an empty banner stack still reserves its band at the edge it sits on', () => {
    const top = layoutIn(1024, 698, 200, 40, layoutDocument(1024, 698, { banner: [200, 0, 600, 0] }));
    const bottom = layoutIn(390, 760, 200, 40, layoutDocument(390, 760, { banner: [0, 700, 390, 0] }));

    assert.equal(top.insets[INSET.top], BANNER_RESERVE_PX);
    assert.equal(bottom.insets[INSET.bottom], BANNER_RESERVE_PX);
    assert.equal(bottom.insets[INSET.top], 0);
});

test('the HUD stacks and the quick bar keep the circle and the legend clear of them', () => {
    // A tall top-left stack (position, speed, depth), a bottom-right stack
    // (anchor watch), the bottom-centre route card and the quick bar, on an
    // iPad both ways and the helm screen.
    for (const [w, h] of [[1024, 698], [768, 954], [1920, 1000]]) {
        const cards = [
            [8, 8, 170, 130],
            [8, 146, 150, 160],
            [w - 230, h - 150, 222, 142],
            [w / 2 - 160, h - 90, 320, 82],
        ];
        const quickBar = [w / 2 - 200, 64, 400, 36];
        const hud = [stack(cards[0], cards[1]), stack(cards[2]), stack(cards[3]), element(quickBar)];
        const banner = [w / 2 - 300, 0, 600, 0];
        const s = layoutIn(w, h, 230, 64, layoutDocument(w, h, { banner, hud }));
        assert.ok(s.frame[FRAME.rim] >= MIN_USEFUL_RIM_PX, `${w}x${h} rim ${s.frame[FRAME.rim]}`);
        assertClear(s.frame, w, h, 230, 64, [...cards, quickBar, [0, 0, w, BANNER_RESERVE_PX]], `${w}x${h}`);
    }
});

test('HUD stacks that would leave no useful circle give up their room, the banner band does not', () => {
    // A phone with tall stacks down both sides: the circle may slide under
    // a HUD card rather than shrink to nothing.
    const w = 390, h = 700;
    const hud = [stack([0, 0, 180, 700]), stack([210, 0, 180, 700])];
    const s = layoutIn(w, h, 200, 40, layoutDocument(w, h, { banner: [0, 0, 390, 0], hud }));

    assert.ok(s.frame[FRAME.rim] >= MIN_USEFUL_RIM_PX);
    assert.ok(s.frame[FRAME.cy] - s.frame[FRAME.rim] - RIM_MARGIN_PX >= BANNER_RESERVE_PX);
});

test('a hidden or empty HUD stack takes no room', () => {
    // No card, a hidden card, a flat element and one off the plot.
    const hud = [stack(), stack([8, 8, 0, 0]), element([8, 8, 100, 0]), stack([2000, 8, 100, 100])];
    const layout = layoutDocument(1024, 698, { hud });
    const s = createPlotState();
    measureInsets(layout.root, layout.doc, s.insets, s.bannerInsets);

    assert.deepEqual([...s.insets], [0, 0, 0, 0]);
});

test('a fallback that is not shown measures nothing, also no banner band', () => {
    const layout = layoutDocument(0, 0, { banner: [0, 0, 0, 0] });
    const s = createPlotState();
    s.insets.fill(9);
    s.bannerInsets.fill(9);
    measureInsets(layout.root, layout.doc, s.insets, s.bannerInsets);

    assert.deepEqual([...s.insets, ...s.bannerInsets], [0, 0, 0, 0, 0, 0, 0, 0]);
});

// --- geometry -------------------------------------------------------------------

test('rings are concentric on the centre at ring step x scale', () => {
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({ rangeM: 1000, ringStepM: 250, ringCount: 4 })));

    const rings = arcs(ctx.ops).slice(0, 4);
    assert.deepEqual(rings.map(a => [a[0], a[1]]), [[CX, CX], [CX, CX], [CX, CX], [CX, CX]]);
    assert.ok(rings.every((a, i) => close(a[2], (i + 1) * 250 * RIM / 1000)));
    assert.equal(ctx.ops[0].fill, 'background');
});

test('the drawing follows the layout frame', () => {
    // A frame placed below a legend: the rings centre where it says.
    const s = stateWith(record(), 400, 600);
    s.legendWidth = 200;
    s.legendHeight = 60;
    s.insets[INSET.top] = BANNER_RESERVE_PX;
    layoutPlot(s);
    const ctx = recordingContext();
    drawPlot(ctx, s);

    const ring = arcs(ctx.ops)[0];
    assert.equal(ring[0], s.frame[FRAME.cx]);
    assert.equal(ring[1], s.frame[FRAME.cy]);
    assert.ok(s.frame[FRAME.cy] > 300);
});

test('a target sits at its screen metres scaled to the range, y up', () => {
    // 500 m east and 250 m north of own boat on a 1000 m plot.
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({ targets: [{ x: 500, y: 250 }] })));

    const dot = arcs(ctx.ops).find(a => !close(a[0], CX));
    assert.ok(close(dot[0], CX + 500 * RIM / 1000));
    assert.ok(close(dot[1], CX - 250 * RIM / 1000));
});

test('the north mark points up the screen when north is up and turns with the plot', () => {
    const north = recordingContext();
    drawPlot(north, stateWith(record({ upRad: 0 })));
    const tipNorth = north.ops.find(o => o.op === 'moveTo').args;
    assert.ok(close(tipNorth[0], CX));
    assert.ok(tipNorth[1] < CX - RIM);

    // Course-up heading east (90 degrees): north is to the left.
    const east = recordingContext();
    drawPlot(east, stateWith(record({ upRad: Math.PI / 2 })));
    const tipEast = east.ops.find(o => o.op === 'moveTo').args;
    assert.ok(tipEast[0] < CX - RIM);
    assert.ok(Math.abs(tipEast[1] - CX) < 1e-6);
});

test('the own boat points along its rotation from screen up', () => {
    // Rotation 90 degrees clockwise: the tip lies right of the centre.
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({ flags: FLAG.ownPosition | FLAG.ownRotation, ownRotRad: Math.PI / 2 })));

    const ownFill = ctx.ops.findIndex(o => o.op === 'fill' && o.fill === 'own');
    const path = ctx.ops.slice(0, ownFill).reverse();
    const tip = path.find(o => o.op === 'moveTo').args;
    assert.ok(tip[0] > CX + 10 && Math.abs(tip[1] - CX) < 1e-6);
});

test('a target with a known heading is a boat pointing that way, and a tiny anchor circle stays visible', () => {
    // 500 m east, heading south: the tip lies under the mark.
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({
        targets: [{ x: 500, y: 0, rot: Math.PI, code: code({ tone: CODE.toneBuddy, rot: true }) }],
        anchor: { x: 0, y: 0, r: 0.1 },
    })));

    const fill = ctx.ops.findIndex(o => o.op === 'fill' && o.fill === 'buddy');
    const tip = ctx.ops.slice(0, fill).reverse().find(o => o.op === 'moveTo').args;
    assert.ok(close(tip[0], CX + 500 * RIM / 1000) && tip[1] > CX);
    assert.equal(arcs(ctx.ops).filter(a => a[2] === 2).length, 1);
});

test('zero size or an empty record draws only what it can', () => {
    const none = recordingContext();
    drawPlot(none, stateWith(record(), 0, 300));
    assert.equal(none.ops.length, 0);

    const empty = recordingContext();
    const s = createPlotState();
    s.cssWidth = 100;
    s.cssHeight = 100;
    drawPlot(empty, s);
    assert.deepEqual(empty.ops.map(o => o.op), ['fillRect']);
});

test('without an own position only the frame is drawn', () => {
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({ flags: 0, ringCount: 2 })));

    assert.equal(firstPaint(ctx.ops, 'own'), -1);
    assert.equal(firstPaint(ctx.ops, 'mob'), -1);
    assert.equal(arcs(ctx.ops).length, 2);
});

// --- what each field draws ---------------------------------------------------

test('CPA bands ring the target: alarm in the danger colour, warning in the warn colour', () => {
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({
        targets: [
            { x: 100, y: 0, code: code({ tone: CODE.toneDanger, band: CODE.bandAlarm }) },
            { x: -100, y: 0, code: code({ band: CODE.bandWarn }) },
        ],
    })));

    const alarm = ctx.ops.find(o => o.op === 'stroke' && o.stroke === 'danger');
    const warn = ctx.ops.find(o => o.op === 'stroke' && o.stroke === 'warn');
    assert.equal(alarm.width, 3);
    assert.equal(warn.width, 2);
    assert.ok(ctx.ops.some(o => o.op === 'fill' && o.fill === 'danger'));
});

test('tones pick the palette roles; a pinned target is hollow', () => {
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({
        targets: [
            { x: 10, y: 0, code: code({ tone: CODE.toneBuddy }) },
            { x: 20, y: 0, code: code({ tone: CODE.toneRadar }) },
            { x: 30, y: 0, code: code({ tone: CODE.toneShip }) },
            { x: 1000, y: 0, code: code({ tone: CODE.toneShip, band: CODE.bandWarn, pinned: true }) },
        ],
    })));

    for (const role of ['buddy', 'radar']) assert.equal(ctx.ops.filter(o => o.op === 'fill' && o.fill === role).length, 1, role);
    // One ship filled, the pinned one stroked; plus the north mark in ink.
    assert.equal(ctx.ops.filter(o => o.op === 'fill' && o.fill === 'ink').length, 2);
    assert.equal(ctx.ops.filter(o => o.op === 'stroke' && o.stroke === 'ink').length, 1);
});

test('a target paints with the chart markers staleness fade', () => {
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({
        targets: [{ x: 10, y: 0, code: code({ tone: CODE.toneBuddy }), opacity: 0.25 }],
        mobs: [{ x: 50, y: 50 }],
    })));

    assert.equal(ctx.ops.find(o => o.op === 'fill' && o.fill === 'buddy').alpha, 0.25);
    // Nothing after the targets inherits the fade.
    assert.equal(ctx.ops.find(o => o.op === 'fill' && o.fill === 'own').alpha, 1);
    assert.equal(ctx.ops.find(o => o.op === 'fill' && o.fill === 'mob').alpha, 1);
});

test('a beacon is a crossed circle in the MOB colour, hollow when pinned', () => {
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({ beacons: [{ x: 50, y: 50 }, { x: 0, y: 1000, pinned: true }] })));

    assert.equal(ctx.ops.filter(o => o.op === 'fill' && o.fill === 'mob').length, 1);
    assert.equal(ctx.ops.filter(o => o.op === 'stroke' && o.stroke === 'mob').length, 1);
    // Each carries its ink cross.
    assert.equal(ctx.ops.filter(o => o.op === 'stroke' && o.stroke === 'ink' && o.width === 2.5).length, 2);
    // No bearing line: that is the MOB's.
    assert.equal(ctx.ops.filter(o => o.op === 'stroke' && o.stroke === 'mob' && o.dash.length > 0).length, 0);
});

test('the leg ends at the waypoint with its arrival ring, or on the rim when clipped', () => {
    const open = recordingContext();
    drawPlot(open, stateWith(record({ leg: { x: 0, y: 500, arrival: 100 } })));
    const waypoint = arcs(open.ops).filter(a => close(a[0], CX) && close(a[1], CX - 500 * RIM / 1000));
    assert.equal(waypoint.length, 2);
    assert.ok(close(waypoint[1][2], 100 * RIM / 1000));
    assert.deepEqual(open.ops.find(o => o.op === 'stroke' && o.stroke === 'leg').dash, [7, 5]);

    const clipped = recordingContext();
    drawPlot(clipped, stateWith(record({ leg: { x: 0, y: 1000, clipped: true, arrival: 100 } })));
    assert.equal(arcs(clipped.ops).filter(a => close(a[1], CX - RIM)).length, 0);
    assert.equal(clipped.ops.filter(o => o.op === 'fill' && o.fill === 'leg').length, 0);
});

test('the anchor circle is dashed amber while incomplete and dimmed while raising', () => {
    const armed = recordingContext();
    drawPlot(armed, stateWith(record({ anchor: { x: 20, y: -10, r: 40 } })));
    const ring = armed.ops.find(o => o.op === 'stroke' && o.stroke === 'anchor');
    assert.deepEqual(ring.dash, []);
    assert.equal(ring.alpha, 1);
    assert.ok(arcs(armed.ops).some(a => close(a[2], 40 * RIM / 1000)));

    const pending = recordingContext();
    drawPlot(pending, stateWith(record({ anchor: { x: 0, y: 0, r: 40, incomplete: true, raising: true } })));
    const amber = pending.ops.find(o => o.op === 'stroke' && o.stroke === 'warn');
    assert.deepEqual(amber.dash, [7, 5]);
    assert.ok(amber.alpha < 1);
});

test('a stale fix outlines the own boat in the warning colour instead of filling it', () => {
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({ flags: FLAG.ownPosition | FLAG.fixLost })));

    assert.equal(ctx.ops.filter(o => o.op === 'fill' && o.fill === 'own').length, 0);
    assert.ok(ctx.ops.some(o => o.op === 'stroke' && o.stroke === 'warn'));
});

// --- paint order ---------------------------------------------------------------

test('targets paint lowest priority first, then the own boat, the beacons and the MOB last', () => {
    // Record order is priority order: index 0 is the alarm target.
    const ctx = recordingContext();
    drawPlot(ctx, stateWith(record({
        targets: [
            { x: 100, y: 0, code: code({ tone: CODE.toneDanger, band: CODE.bandAlarm }) },
            { x: 100, y: 0, code: code({ tone: CODE.toneBuddy }) },
        ],
        beacons: [{ x: -100, y: -100 }],
        mobs: [{ x: -300, y: 300 }, { x: 5000, y: 0, pinned: true }],
        anchor: { x: 0, y: 0, r: 30 },
        leg: { x: 0, y: 200 },
    })));

    const buddy = firstPaint(ctx.ops, 'buddy');
    const danger = firstPaint(ctx.ops, 'danger');
    const own = firstPaint(ctx.ops, 'own');
    const beaconOrMob = firstPaint(ctx.ops, 'mob');
    assert.ok(firstPaint(ctx.ops, 'anchor') < buddy);
    assert.ok(firstPaint(ctx.ops, 'leg') < buddy);
    assert.ok(buddy < danger, 'the alarm target is painted over the buddy');
    assert.ok(danger < own);
    assert.ok(own < beaconOrMob, 'beacons and MOBs are painted over the own boat');
    // The MOB's dashed bearing line comes after the beacon.
    const mobLine = ctx.ops.findIndex(o => o.op === 'stroke' && o.stroke === 'mob' && o.dash.length > 0);
    assert.ok(mobLine > beaconOrMob);
    // Nothing but MOB marks after the MOB line.
    const after = ctx.ops.slice(mobLine).filter(o => o.op === 'fill' || o.op === 'stroke');
    assert.ok(after.every(o => o.fill === 'mob' || o.stroke === 'mob' || o.stroke === 'ink'));
    assert.equal(lastPaint(ctx.ops).stroke, 'ink');
    // The beacon and the near MOB are filled; the pinned MOB is a ring.
    assert.equal(ctx.ops.filter(o => o.op === 'fill' && o.fill === 'mob').length, 2);
});

// --- state, palette ---------------------------------------------------------------

test('a longer record draws all its targets, a shorter one after it none of the old', () => {
    const drawn = (s) => {
        const ctx = recordingContext();
        drawPlot(ctx, s);
        return arcs(ctx.ops).length;
    };
    const targets = (n) => record({ targets: Array.from({ length: n }, (_, i) => ({ x: i, y: i })) });
    const s = stateWith(targets(0));
    const none = drawn(s);
    setPlotData(s, targets(1));
    const perTarget = drawn(s) - none;
    assert.ok(perTarget > 0);

    setPlotData(s, targets(300));
    assert.equal(drawn(s), none + 300 * perTarget);
    setPlotData(s, targets(2));
    assert.equal(drawn(s), none + 2 * perTarget);
});

test('readPalette takes each token and falls back for one the page lacks', () => {
    const s = createPlotState();
    readPalette(s, { getPropertyValue: (name) => (name === '--map-mob' ? '  #ff0000 ' : '') });

    assert.equal(s.palette.mob, '#ff0000');
    assert.equal(s.palette.background, PALETTE_TOKENS.background[1]);
    assert.deepEqual(Object.keys(s.palette).sort(), Object.keys(PALETTE_TOKENS).sort());
});

test('each role falls back to the colour its token has in the dark theme', () => {
    const tokens = new Map();
    for (const [, selectors, body] of appCssText().replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/([^{}]*)\{([^{}]*)\}/g)) {
        if (!selectors.split(',').some((s) => s.trim() === ':root')) continue;
        for (const [, name, value] of body.matchAll(/(--[\w-]+)\s*:\s*([^;]+);/g)) tokens.set(name, value.trim());
    }
    const value = (name) => tokens.get(name).replace(/^var\((--[\w-]+)\)$/, (_, alias) => tokens.get(alias));

    for (const [role, [token, fallback]] of Object.entries(PALETTE_TOKENS)) assert.equal(fallback, value(token), role);
});

// --- Blazor entry points ---------------------------------------------------------

/** An element that records its listeners and can dispatch to them. */
function fakeElement(rect = { width: 300, height: 200, top: 0, bottom: 200 }) {
    const listeners = new Map();
    return {
        rect,
        width: 0, height: 0,
        style: {},
        dataset: {},
        listeners,
        getBoundingClientRect() { return this.rect; },
        addEventListener(type, fn, opts) { listeners.set(type, { fn, opts }); },
        removeEventListener(type, fn) { if (listeners.get(type)?.fn === fn) listeners.delete(type); },
        dispatch(type, extra = {}) {
            const e = {
                type, cancelable: true, stopped: false, prevented: false,
                stopPropagation() { this.stopped = true; },
                preventDefault() { this.prevented = true; },
                ...extra,
            };
            listeners.get(type)?.fn(e);
            return e;
        },
    };
}

/** Installs fake browser globals for the DOM glue and returns handles. */
function fakeBrowser({ dpr = 2, tokens = {} } = {}) {
    const resizeObservers = [];
    const mutationObservers = [];
    const queries = [];
    const banner = { height: 0, top: 0, bottom: 0 };
    const hud = [];
    const html = {};
    const style = { tokens: { ...tokens } };
    globalThis.window = {
        devicePixelRatio: dpr,
        matchMedia(q) {
            const mq = {
                query: q, listener: null, removed: false,
                addEventListener(type, fn) { this.listener = fn; },
                removeEventListener() { this.removed = true; },
            };
            queries.push(mq);
            return mq;
        },
    };
    globalThis.document = {
        documentElement: html,
        querySelector: (sel) => (sel === '.alarm-banner-stack'
            ? { getBoundingClientRect: () => ({ ...banner }) }
            : null),
        querySelectorAll: () => hud,
    };
    globalThis.getComputedStyle = () => ({ getPropertyValue: (n) => style.tokens[n] ?? '' });
    globalThis.ResizeObserver = class {
        constructor(cb) { this.cb = cb; this.targets = []; this.disconnected = false; resizeObservers.push(this); }
        observe(t) { this.targets.push(t); }
        unobserve(t) { this.targets.splice(this.targets.indexOf(t), 1); }
        disconnect() { this.disconnected = true; }
    };
    globalThis.MutationObserver = class {
        constructor(cb) { this.cb = cb; this.disconnected = false; mutationObservers.push(this); }
        observe(target, opts) { this.target = target; this.opts = opts; }
        disconnect() { this.disconnected = true; }
    };
    return {
        resizeObservers, mutationObservers, queries, banner, hud, html, style,
        restore() {
            delete globalThis.window;
            delete globalThis.document;
            delete globalThis.getComputedStyle;
            delete globalThis.ResizeObserver;
            delete globalThis.MutationObserver;
        },
    };
}

function fakeCanvas(ctx, rect) {
    const canvas = fakeElement(rect);
    canvas.getContext = (kind) => (kind === '2d' ? ctx : null);
    return canvas;
}

test('attach draws on the canvas, places the legend, update redraws, detach lets go', () => {
    const b = fakeBrowser({ tokens: { '--sk-bg': '#000001' } });
    try {
        const ctx = recordingContext();
        const canvas = fakeCanvas(ctx, { width: 300, height: 200, top: 0, bottom: 200 });
        const root = fakeElement();
        const legend = fakeElement({ width: 100, height: 40, top: 0, bottom: 40 });

        update(record());
        assert.equal(ctx.ops.length, 0, 'nothing attached yet');
        assert.equal(attach(canvas, root, legend), true);
        assert.equal(canvas.width, 600);
        assert.equal(canvas.height, 400);
        assert.equal(ctx.ops[0].fill, '#000001');
        assert.deepEqual(b.resizeObservers[0].targets, [canvas, legend]);
        // 300 x 200 is wide: the legend sits beside the circle, under the band.
        assert.equal(legend.dataset.layout, 'side');
        assert.equal(legend.style.left, GAP_PX + 'px');
        assert.equal(legend.style.top, BANNER_RESERVE_PX + GAP_PX + 'px');

        ctx.ops.length = 0;
        update(record({ mobs: [{ x: 10, y: 10 }] }));
        assert.notEqual(firstPaint(ctx.ops, PALETTE_TOKENS.mob[1]), -1);

        detach(canvas);
        assert.equal(b.resizeObservers[0].disconnected, true);
        assert.equal(b.mutationObservers[0].disconnected, true);
        assert.equal(root.listeners.size, 0);
        assert.equal(canvas.listeners.size, 0);
        assert.equal(b.queries[0].removed, true);
        ctx.ops.length = 0;
        update(record());
        b.mutationObservers[0].cb([]);
        assert.equal(ctx.ops.length, 0);

        assert.equal(attach(fakeCanvas(null), fakeElement(), fakeElement()), false);
    } finally {
        b.restore();
    }
});

test('input landing on the fallback stops there, so no chart gesture runs underneath', () => {
    // A long-press, a drag, a pinch, a wheel turn and a right click on the
    // plot: every steering event is stopped; the ones with a default
    // (scroll, zoom, the context menu, the iOS long-press callout) have it
    // cancelled.
    const b = fakeBrowser();
    try {
        const canvas = fakeCanvas(recordingContext());
        const root = fakeElement();
        attach(canvas, root, fakeElement());

        for (const type of SWALLOWED_EVENTS) {
            assert.ok(root.listeners.has(type), type);
            assert.equal(root.listeners.get(type).opts.passive, false, type);
            const e = root.dispatch(type);
            assert.equal(e.stopped, true, type);
        }
        for (const type of ['touchstart', 'touchmove', 'contextmenu', 'wheel', 'dblclick']) {
            assert.equal(root.dispatch(type).prevented, true, type);
        }
        // pointerdown and keydown bubble on, untouched (the deadman alarm
        // counts them at the document).
        assert.ok(!root.listeners.has('pointerdown'));
        assert.ok(!root.listeners.has('keydown'));
        assert.ok(SWALLOWED_EVENTS.includes('contextmenu') && SWALLOWED_EVENTS.includes('touchstart'));
        detach(canvas);
    } finally {
        b.restore();
    }
});

test('a theme or night-mode change re-reads the palette and redraws', () => {
    // themeApply.js flips classes on <html>; the renderer follows on its own.
    const b = fakeBrowser({ tokens: { '--map-mob': '#ef4444' } });
    try {
        const ctx = recordingContext();
        const canvas = fakeCanvas(ctx);
        attach(canvas, fakeElement(), fakeElement());
        update(record({ mobs: [{ x: 10, y: 10 }] }));
        const mo = b.mutationObservers[0];
        assert.equal(mo.target, b.html);
        assert.deepEqual(mo.opts.attributeFilter, ['class', 'style']);

        b.style.tokens['--map-mob'] = '#ff6f6f';
        ctx.ops.length = 0;
        mo.cb([]);

        assert.notEqual(firstPaint(ctx.ops, '#ff6f6f'), -1);
        assert.equal(firstPaint(ctx.ops, '#ef4444'), -1);
        detach(canvas);
    } finally {
        b.restore();
    }
});

test('a resize relays out in the next animation frame, once, never inside the observer', () => {
    // Relaid out inside the callback, the legend's own layout and position
    // writes are sizes the browser must deliver in the same pass: Chromium
    // reports a "ResizeObserver loop" error, relayed as a client error.
    const b = fakeBrowser();
    const frames = [];
    globalThis.requestAnimationFrame = (fn) => frames.push(fn);
    try {
        const ctx = recordingContext();
        const canvas = fakeCanvas(ctx);
        attach(canvas, fakeElement(), fakeElement());
        const ro = b.resizeObservers[0];

        ctx.ops.length = 0;
        ro.cb([]);
        ro.cb([]);
        assert.equal(ctx.ops.length, 0, 'nothing drawn inside the callback');
        assert.equal(frames.length, 1, 'one frame for a burst');
        frames.shift()();
        assert.ok(ctx.ops.length > 0, 'drawn in the frame');

        ro.cb([]);
        assert.equal(frames.length, 1, 'a later resize asks again');
        detach(canvas);
        ctx.ops.length = 0;
        frames.shift()();
        assert.equal(ctx.ops.length, 0, 'nothing after detach');
    } finally {
        delete globalThis.requestAnimationFrame;
        b.restore();
    }
});

test('every card of a HUD stack is observed once, and one that is gone no more', () => {
    const b = fakeBrowser();
    try {
        const card = () => element([8, 8, 100, 50]);
        const [first, second, third] = [card(), card(), card()];
        const corner = { ...stack(), children: [first, second], classList: { contains: (c) => c === 'hud-stack' } };
        const quickBar = { ...element([0, 0, 200, 40], [card()]), classList: { contains: () => false } };
        b.hud.push(corner, quickBar);
        const canvas = fakeCanvas(recordingContext());
        const legend = fakeElement();
        attach(canvas, fakeElement(), legend);
        const observed = b.resizeObservers[0].targets;
        assert.deepEqual(observed, [canvas, legend, corner, first, second, quickBar]);

        corner.children = [second, third];
        b.mutationObservers[0].cb([]);

        assert.deepEqual(observed, [canvas, legend, corner, second, quickBar, third]);
        detach(canvas);
    } finally {
        b.restore();
    }
});

test('a tap on the plot resets the deadman timer', (t) => {
    // The helm is at the plot, tapping it: that is presence, and the
    // DEADMAN alarm must not fire because the fallback ate the tap.
    const b = fakeBrowser();
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const docListeners = new Map();
    document.addEventListener = (type, fn) => docListeners.set(type, fn);
    document.removeEventListener = (type) => docListeners.delete(type);
    let touches = 0;
    const dotNet = { invokeMethodAsync: () => { touches++; return Promise.resolve(); } };
    try {
        const canvas = fakeCanvas(recordingContext());
        const root = fakeElement();
        attach(canvas, root, fakeElement());
        attachDeadman(dotNet, 'OnDeadmanTouch');
        const upfront = touches;

        // The tap bubbles from the plot to the document, unless stopped.
        const e = root.dispatch('pointerdown');
        if (!e.stopped) docListeners.get('pointerdown')?.(e);
        t.mock.timers.tick(5000);

        assert.equal(e.stopped, false);
        assert.equal(touches, upfront + 1);
        detach(canvas);
    } finally {
        detachDeadman();
        b.restore();
    }
});

test('a taller alarm banner pushes the layout down', () => {
    const b = fakeBrowser();
    try {
        const canvas = fakeCanvas(recordingContext(), { width: 400, height: 800, top: 0, bottom: 800 });
        const legend = fakeElement({ width: 200, height: 40, top: 0, bottom: 40 });
        attach(canvas, fakeElement({ width: 400, height: 800, top: 0, bottom: 800 }), legend);
        assert.equal(legend.style.top, BANNER_RESERVE_PX + GAP_PX + 'px');

        // Two banners stacked (alarmBannerLayout.js updates the root style).
        b.banner.height = 120;
        b.banner.top = 0;
        b.banner.bottom = 120;
        b.mutationObservers[0].cb([]);

        assert.equal(legend.style.top, 120 + GAP_PX + GAP_PX + 'px');
        detach(canvas);
    } finally {
        b.restore();
    }
});

test('a restored canvas context and a pixel-ratio change redraw, and the ratio watch re-arms', () => {
    const b = fakeBrowser({ dpr: 1 });
    try {
        const ctx = recordingContext();
        const canvas = fakeCanvas(ctx);
        attach(canvas, fakeElement(), fakeElement());
        update(record());

        ctx.ops.length = 0;
        canvas.dispatch('contextrestored');
        assert.ok(ctx.ops.length > 0, 'redrawn after a context restore');

        assert.equal(b.queries.length, 1);
        assert.equal(b.queries[0].query, '(resolution: 1dppx)');
        window.devicePixelRatio = 2;
        ctx.ops.length = 0;
        b.queries[0].listener();
        assert.ok(ctx.ops.length > 0, 'redrawn after the ratio changed');
        assert.equal(canvas.width, 600);
        assert.equal(b.queries.length, 2);
        assert.equal(b.queries[1].query, '(resolution: 2dppx)');
        detach(canvas);
    } finally {
        b.restore();
    }
});

test('a late detach of a replaced fallback leaves the new one attached', () => {
    // Page remount: the new instance attaches before the old one's
    // disposal reaches the module.
    const b = fakeBrowser();
    try {
        const oldCtx = recordingContext();
        const newCtx = recordingContext();
        const oldCanvas = fakeCanvas(oldCtx);
        const newCanvas = fakeCanvas(newCtx);
        attach(oldCanvas, fakeElement(), fakeElement());
        attach(newCanvas, fakeElement(), fakeElement());

        detach(oldCanvas);
        newCtx.ops.length = 0;
        update(record());

        assert.ok(newCtx.ops.length > 0);
        detach(newCanvas);
        newCtx.ops.length = 0;
        update(record());
        assert.equal(newCtx.ops.length, 0);
    } finally {
        b.restore();
    }
});

test('a failing update is logged once and never thrown to the page', () => {
    const b = fakeBrowser();
    const warn = console.warn;
    const warnings = [];
    console.warn = (...a) => warnings.push(a);
    try {
        const canvas = fakeCanvas(recordingContext());
        attach(canvas, fakeElement(), fakeElement());
        const broken = { get length() { throw new Error('bad record'); } };

        assert.doesNotThrow(() => update(broken));
        assert.doesNotThrow(() => update(broken));

        assert.equal(warnings.length, 1);
        assert.match(String(warnings[0][0]), /update failed/);
        detach(canvas);
    } finally {
        console.warn = warn;
        b.restore();
    }
});

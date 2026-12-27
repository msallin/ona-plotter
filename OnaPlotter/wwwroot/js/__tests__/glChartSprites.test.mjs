// Tests for gl/glChartSprites.js: the symbols of an electronic chart,
// rasterised into the sprite atlas (glAtlas.js rasterizeSprites) on a fake 2D
// canvas: every shape draws in its box, in the colours it is given.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glChartSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { rasterizeSprites } from '../gl/glAtlas.js';
import * as chart from '../gl/glChartSprites.js';

globalThis.Path2D = class { constructor(d) { this.d = d; } };

const RED = (0xff << 24 | 0x1f << 8 | 0x2f << 16 | 0xd6) | 0;
const GREEN = (0xff << 24 | 0x4a << 16 | 0x91 << 8 | 0x12) | 0;
const WHITE = -1;
const EDGE = (0xff << 24 | 0x10 << 8 | 0x10) | 0;
const NONE = 0;
const css = (word) => `rgba(${word & 255}, ${(word >>> 8) & 255}, ${(word >>> 16) & 255}, 1)`;

// One sprite of `box` CSS px: the ops that drew it.
function draw(shape, box = 58, { fill = RED, fill2 = NONE, fill3 = NONE, pattern = 0, dpr = 1 } = {}) {
    const ops = [];
    const ctx = new Proxy({ ops }, {
        get(target, prop) {
            if (prop in target) return target[prop];
            return (...args) => ops.push([prop, ...args]);
        },
        set(target, prop, value) { target[prop] = value; ops.push(['set', prop, value]); return true; },
    });
    const side = (box + 2) * dpr;
    rasterizeSprites(() => ({ getContext: () => ctx }), side + 2, side + 2, dpr,
        Float64Array.of(shape, box, 1.5, fill, EDGE, 0, 0, fill2, fill3, pattern), Float64Array.of(1, 1, side, side));
    return ops;
}

// [fill style, path] of every fill, in order.
function fills(ops) {
    let style = null;
    const out = [];
    for (const o of ops) {
        if (o[0] === 'set' && o[1] === 'fillStyle') style = o[2];
        if (o[0] === 'fill') out.push([style, o[1].d]);
    }
    return out;
}

// The points a path reaches: of M and L their ends, of A also the four
// extremes of its circle that the arc passes.
function reach(d) {
    const out = [];
    let at = [0, 0];
    for (const [, command, rest] of d.matchAll(/([MLAZ])([^MLAZ]*)/g)) {
        const n = rest.split(/[\s,]+/).filter(Boolean).map(Number);
        if (command === 'Z') continue;
        if (command === 'A') {
            const [rx, ry, , large, sweep, x, y] = n;
            // The centre, by the SVG end point conversion without rotation.
            const [hx, hy] = [(at[0] - x) / 2, (at[1] - y) / 2];
            const scale = Math.max(1, Math.sqrt((hx / rx) ** 2 + (hy / ry) ** 2));
            const [sx, sy] = [rx * scale, ry * scale];
            const num = sx * sx * sy * sy - sx * sx * hy * hy - sy * sy * hx * hx;
            const f = (large === sweep ? -1 : 1) * Math.sqrt(Math.max(0, num / (sx * sx * hy * hy + sy * sy * hx * hx)));
            const [cx, cy] = [(at[0] + x) / 2 + (f * sx * hy) / sy, (at[1] + y) / 2 - (f * sy * hx) / sx];
            const angle = (px, py) => Math.atan2((py - cy) / sy, (px - cx) / sx);
            const turn = (a) => ((a % (2 * Math.PI)) + 2 * Math.PI) % (2 * Math.PI);
            const from = angle(at[0], at[1]);
            const span = sweep ? turn(angle(x, y) - from) : turn(from - angle(x, y));
            for (const a of [0, Math.PI / 2, Math.PI, -Math.PI / 2]) {
                const past = sweep ? turn(a - from) : turn(from - a);
                if (past <= span) out.push([cx + sx * Math.cos(a), cy + sy * Math.sin(a)]);
            }
            at = [x, y];
        } else {
            at = [n[0], n[1]];
        }
        out.push(at);
    }
    return out;
}

const ALL = Array.from({ length: chart.SHAPE_CHART_AREA_DEPTH - chart.SHAPE_CHART_ISLET + 1 },
    (_, i) => chart.SHAPE_CHART_ISLET + i);

// The boxes of S57MarkLooks, by shape.
function boxOf(shape) {
    const b = {
        [chart.SHAPE_CHART_ISLET]: 10, [chart.SHAPE_CHART_STAKE]: 32, [chart.SHAPE_CHART_TOWER]: 32,
        [chart.SHAPE_CHART_BUOY_CAN]: 30, [chart.SHAPE_CHART_BUOY_CONE]: 30, [chart.SHAPE_CHART_BUOY_SPHERE]: 30,
        [chart.SHAPE_CHART_BUOY_PILLAR]: 36, [chart.SHAPE_CHART_BUOY_SPAR]: 38, [chart.SHAPE_CHART_BUOY_BARREL]: 24,
        [chart.SHAPE_CHART_BUOY_SUPER]: 32, [chart.SHAPE_CHART_BUOY]: 28, [chart.SHAPE_CHART_WRECK_DEEP]: 26,
        [chart.SHAPE_CHART_WRECK_DANGER]: 26, [chart.SHAPE_CHART_WRECK_SHOWING]: 28,
        [chart.SHAPE_CHART_ROCK_DRY]: 14, [chart.SHAPE_CHART_OBSTRUCTION_DRY]: 14,
    }[shape];
    if (b !== undefined) return b;
    if (shape >= chart.SHAPE_CHART_DIGIT0 && shape <= chart.SHAPE_CHART_POINT) return 15;
    if (shape === chart.SHAPE_CHART_DRY_LINE) return 10;
    if (shape >= chart.SHAPE_CHART_WRECK_DEPTH) return 30;
    if (shape >= chart.SHAPE_CHART_TOP_TRIANGLE_UP && shape <= chart.SHAPE_CHART_TOP_BOARD) return 58;
    if (shape >= chart.SHAPE_CHART_FLARE_WHITE && shape <= chart.SHAPE_CHART_FLARE_OTHER) return 36;
    return 20;
}

// The stroked paths: every outline is stroked, and what is only filled lies
// inside one (a band by its clip, the dot of a flare).
test('every shape draws something and stays in its box', () => {
    for (const shape of ALL) {
        assert.ok(chart.isChartSprite(shape), `shape ${shape}`);
        const box = boxOf(shape);
        const ops = draw(shape, box);
        const painted = ops.filter((o) => o[0] === 'stroke' || o[0] === 'fill');
        assert.ok(painted.length > 0 || ops.some((o) => o[0] === 'fillText'), `shape ${shape} draws nothing`);
        for (const [, path] of painted) {
            for (const [x, y] of reach(path.d)) {
                assert.ok(Math.abs(x) <= box / 2 && Math.abs(y) <= box / 2, `shape ${shape}: ${x},${y} outside ${box}`);
            }
        }
    }
    assert.ok(!chart.isChartSprite(chart.SHAPE_CHART_ISLET - 1));
    assert.ok(!chart.isChartSprite(chart.SHAPE_CHART_AREA_DEPTH + 1));
});

test('horizontal bands start with the first colour at the top', () => {
    const banded = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: RED, fill2: GREEN }));
    assert.deepEqual(banded, [
        [css(RED), 'M-5,-12 L5,-12 L5,-7 L-5,-7 Z'], [css(GREEN), 'M-5,-7 L5,-7 L5,-2 L-5,-2 Z'],
    ]);
    const upright = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: RED, fill2: WHITE, pattern: chart.PATTERN_VERTICAL }));
    assert.deepEqual(upright.map((f) => f[0]), [css(RED), css(WHITE), css(RED), css(WHITE)]);
});

test('a border goes round the second colour', () => {
    const out = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: RED, fill2: WHITE, pattern: chart.PATTERN_BORDER }));
    assert.deepEqual(out.map((f) => f[0]), [css(RED), css(WHITE)]);
});

test('squares inside a border', () => {
    const out = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30,
        { fill: WHITE, fill2: RED, fill3: GREEN, pattern: chart.PATTERN_BORDERED_SQUARES }));
    assert.deepEqual(out.map((f) => f[0]), [css(WHITE), css(RED), css(GREEN), css(GREEN), css(RED)]);
});

test('an unknown pattern or a missing second colour is solid', () => {
    for (const style of [{ fill: RED, pattern: 3 }, { fill: RED, fill2: GREEN, pattern: 99 }]) {
        assert.deepEqual(fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, style)).map((f) => f[0]), [css(RED)]);
    }
});

// The angles the drop of a flare covers, in degrees clockwise from up.
function arcOf(shape) {
    const angle = { [chart.SHAPE_CHART_FLARE_RED]: 110, [chart.SHAPE_CHART_FLARE_WHITE]: 135,
        [chart.SHAPE_CHART_FLARE_GREEN]: 160, [chart.SHAPE_CHART_FLARE_OTHER]: 185 }[shape];
    const points = reach(chart.flarePath(angle)).filter(([x, y]) => Math.hypot(x, y) > 10);
    const degrees = points.map(([x, y]) => ((Math.atan2(x, -y) * 180) / Math.PI + 360) % 360);
    return [Math.min(...degrees), Math.max(...degrees)];
}

test('the flares of different colours do not overlap', () => {
    const flares = [chart.SHAPE_CHART_FLARE_RED, chart.SHAPE_CHART_FLARE_WHITE, chart.SHAPE_CHART_FLARE_GREEN,
        chart.SHAPE_CHART_FLARE_OTHER].map(arcOf);
    for (let i = 1; i < flares.length; i++) assert.ok(flares[i - 1][1] < flares[i][0], `${i}: ${flares}`);
});

test('a flare has a dot at its position and its second colour further out', () => {
    const one = fills(draw(chart.SHAPE_CHART_FLARE_RED, 36));
    assert.deepEqual(one.map((f) => f[0]), [css(RED), css(EDGE)]);
    const two = fills(draw(chart.SHAPE_CHART_FLARE_RED, 36, { fill: RED, fill2: GREEN }));
    assert.deepEqual(two.map((f) => f[0]), [css(RED), css(GREEN), css(EDGE)]);
});

test('a dangerous hazard is filled and edged with dots, a deep one is open', () => {
    const dots = (ops) => ops.filter((o) => o[0] === 'setLineDash').map((o) => o[1].join(' '));
    const danger = draw(chart.SHAPE_CHART_ROCK_DANGER, 20);
    assert.equal(fills(danger)[0][0], css(RED));
    assert.ok(dots(danger).includes('2 2'));
    const deep = draw(chart.SHAPE_CHART_ROCK_DEEP, 20, { fill: NONE });
    assert.deepEqual(fills(deep), []);
    const open = draw(chart.SHAPE_CHART_OBSTRUCTION_DEEP, 20, { fill: NONE });
    assert.deepEqual(fills(open).map((f) => f[0]), [css(EDGE)]);
});

// A plain obstruction has no dot, which the open one has; both discs have a
// radius of 5 and a thin dotted edge, so that they crowd a harbour less.
test('a hazard disc is small and thin edged, and only the open one has a dot', () => {
    const disc = 'M5,0 A5,5 0 1 1 -5,0 A5,5 0 1 1 5,0 Z';
    for (const shape of [chart.SHAPE_CHART_OBSTRUCTION_DANGER, chart.SHAPE_CHART_OBSTRUCTION_COVERS]) {
        const ops = draw(shape, 20);
        assert.deepEqual(fills(ops), [[css(RED), disc]]);
        assert.deepEqual(ops.filter((o) => o[1] === 'lineWidth').map((o) => o[2]), [1]);
    }
    for (const shape of [chart.SHAPE_CHART_ROCK_DANGER, chart.SHAPE_CHART_ROCK_AWASH, chart.SHAPE_CHART_ROCK_COVERS]) {
        assert.equal(fills(draw(shape, 20))[0][1], disc);
    }
});

test('a symbol draws at the device pixel ratio', () => {
    const ops = draw(chart.SHAPE_CHART_ISLET, 10, { dpr: 2 });
    assert.deepEqual(ops.find((o) => o[0] === 'scale'), ['scale', 2, 2]);
});

test('a digit is written in the fill colour, in the size of its box', () => {
    const ops = draw(chart.SHAPE_CHART_DIGIT0 + 7, 15, { fill: WHITE });
    assert.equal(ops.find((o) => o[0] === 'fillText')[1], '7');
    assert.ok(ops.some((o) => o[1] === 'fillStyle' && o[2] === css(WHITE)));
    assert.ok(ops.some((o) => o[1] === 'font' && o[2] === '600 11px sans-serif'));
});

test('the rings of the hazards differ, and an area has a plain oval', () => {
    const paths = (shape) => draw(shape, 30).filter((o) => o[0] === 'stroke').map((o) => o[1].d).join('|');
    const rings = [chart.SHAPE_CHART_WRECK_DEPTH, chart.SHAPE_CHART_ROCK_DEPTH, chart.SHAPE_CHART_OBSTRUCTION_DEPTH];
    assert.equal(new Set(rings.map(paths)).size, 3);
    for (const shape of rings) assert.equal(fills(draw(shape, 30))[0][0], css(RED));
    const area = draw(chart.SHAPE_CHART_AREA_DEPTH, 30);
    assert.equal(fills(area)[0][0], css(RED));
    assert.ok(!area.some((o) => o[0] === 'stroke'));
});

test('a wider ring keeps its height', () => {
    const [, path] = draw(chart.SHAPE_CHART_OBSTRUCTION_DEPTH, 36).find((o) => o[0] === 'fill');
    assert.ok(path.d.startsWith('M15,0 A15,8'));
});

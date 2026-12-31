// Tests for gl/glChartSprites.js: what the symbols of an electronic chart
// paint in the sprite atlas (glAtlas.js rasterizeSprites): every shape draws in
// its box, in the colours it is given.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glChartSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spriteLayers } from './fakeCanvas.mjs';
import { cssRgba as css } from '../gl/glAtlas.js';
import { circle } from '../gl/glMarkSprites.js';
import * as chart from '../gl/glChartSprites.js';

const RED = (0xff << 24 | 0x1f << 8 | 0x2f << 16 | 0xd6) | 0;
// No red at all: only a colour's alpha says that there is none.
const GREEN = (0xff << 24 | 0x4a << 16 | 0x91 << 8) | 0;
const WHITE = -1;
const EDGE = (0xff << 24 | 0x10 << 8 | 0x10) | 0;
const NONE = 0;

// What one sprite of `box` CSS px paints.
const draw = (shape, box = 58, { fill = RED, fill2 = NONE, fill3 = NONE, pattern = 0, dpr = 1 } = {}) =>
    spriteLayers(box + 2, [shape, box, 1.5, fill, EDGE, 0, 0, fill2, fill3, pattern], { dpr });

// What follows "fill <colour>" or "stroke <colour>" in each such layer.
const layersOf = (op, layers) => layers.filter((layer) => layer.startsWith(op + ' '));
const pathOf = (layer) => layer.slice((layer.includes(' clip ') ? layer.lastIndexOf(' M') : layer.indexOf(' M')) + 1);

// [fill style, path] of every fill, in order. What is clipped has one subpath.
const fills = (layers) => layersOf('fill', layers).map((layer) => [/^fill (rgba\([^)]*\))/.exec(layer)[1], pathOf(layer)]);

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

// What a painted path covers, [left, top, right, bottom]: a filled or closed
// one with half its stroke all round, an open line with butt ends only across.
function cover(d, width, roundEnds) {
    const h = width / 2;
    const points = [];
    for (const [sub] of d.matchAll(/M[^M]*/g)) {
        const at = reach(sub);
        if (roundEnds || /[AZ]/.test(sub)) {
            for (const [x, y] of at) points.push([x - h, y - h], [x + h, y + h]);
            continue;
        }
        for (let i = 1; i < at.length; i++) {
            const [[ax, ay], [bx, by]] = [at[i - 1], at[i]];
            const length = Math.hypot(bx - ax, by - ay);
            const [nx, ny] = [(h * (by - ay)) / length, (h * (ax - bx)) / length];
            for (const [x, y] of [at[i - 1], at[i]]) points.push([x + nx, y + ny], [x - nx, y - ny]);
        }
    }
    const xs = points.map((p) => p[0]);
    const ys = points.map((p) => p[1]);
    return [Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys)];
}

// What a symbol covers. What is painted inside a clip stays inside the outline,
// which is stroked afterwards.
function extent(shape, size) {
    let out = [Infinity, Infinity, -Infinity, -Infinity];
    for (const layer of draw(shape, size, { fill2: GREEN })) {
        if (layer.includes(' clip ')) continue;
        const width = Number(/ ([\d.]+)px /.exec(layer)?.[1] ?? 0);
        const [l, t, r, b] = cover(pathOf(layer), width, layer.includes(' round round '));
        out = [Math.min(out[0], l), Math.min(out[1], t), Math.max(out[2], r), Math.max(out[3], b)];
    }
    // Outwards to hundredths.
    return out.map((v, i) => (i < 2 ? Math.floor(v * 100 + 1e-6) : Math.ceil(v * 100 - 1e-6)) / 100 + 0);
}

// What each symbol and ring covers. RenderPartsTests reads this table and holds
// the boxes of S57MarkLooks against it, so a symbol drawn larger needs both.
const EXTENTS = {
    58: [-4.25, -4.25, 4.25, 4.25], 59: [-4, -14.5, 4, 0.75], 60: [-5, -14.5, 5, 0.5],
    61: [-5.5, -12.5, 5.5, 2.1], 62: [-6, -13.5, 6, 2.1], 63: [-6, -13.5, 6, 2.1], 64: [-6, -16.5, 6, 2.1],
    65: [-2.25, -17.5, 2.25, 2.1], 66: [-7.5, -9.5, 7.5, 2.1], 67: [-8.5, -13.5, 8.5, 2.1],
    68: [-5.5, -11.5, 5.5, 2.1], 69: [-6.5, -28, 6.5, 0], 70: [-6.5, -28, 6.5, 0], 71: [-5.5, -27.5, 5.5, 0],
    72: [-3.25, -28.75, 3.25, 0], 73: [-4, -27.5, 4, 0], 74: [-5.45, -27.45, 5.45, 0],
    75: [-6.75, -28.75, 6.75, 0], 76: [-4.5, -28.75, 4.5, 0], 77: [-4.5, -28.75, 4.5, 0], 78: [-7, -29, 7, 0],
    79: [-5.5, -27.5, 5.5, 0], 80: [-4.5, -28.75, 4.5, 0], 81: [-4.5, -28.75, 4.5, 0],
    82: [-6.5, -26.5, 6.5, 0], 83: [-1.5, -1.5, 12.58, 12.58], 84: [-1.5, -1.5, 15.66, 7.68],
    85: [-1.5, -1.5, 7.68, 15.66], 86: [-4.27, -1.5, 1.93, 16.43], 87: [-6.5, -3.5, 6.5, 3.5],
    88: [-4.5, -4.5, 4.5, 4.5], 89: [-5.5, -5.5, 5.5, 5.5], 90: [-11, -12.22, 11, 2.1],
    91: [-5.5, -5.5, 5.5, 5.5], 92: [-5.5, -5.5, 5.5, 5.5], 93: [-5.75, -5.75, 5.75, 4.75],
    94: [-5.5, -5.5, 5.5, 5.5], 95: [-4.75, -4.75, 4.75, 4.75], 96: [-8, -5.5, 8, 5.5],
    97: [-5.5, -5.5, 5.5, 5.5], 98: [-5.5, -5.5, 5.5, 5.5], 111: [-15, -8.5, 15, 8.5],
    112: [-12.5, -11, 12.5, 11], 113: [-12.5, -8.5, 12.5, 8.5], 114: [-12, -8, 12, 8],
    '111w': [-18, -8.5, 18, 8.5], '112w': [-15.5, -11, 15.5, 11], '113w': [-15.5, -8.5, 15.5, 8.5],
    '114w': [-15, -8, 15, 8],
};

test('every symbol and ring covers what is pinned', () => {
    const drawn = {};
    for (const shape of ALL) {
        if (shape >= chart.SHAPE_CHART_DIGIT0 && shape <= chart.SHAPE_CHART_DRY_LINE) continue;
        if (shape === chart.SHAPE_CHART_AREA_DEPTH) continue;
        drawn[shape] = extent(shape, boxOf(shape));
        if (shape >= chart.SHAPE_CHART_WRECK_DEPTH) drawn[`${shape}w`] = extent(shape, boxOf(shape) + 6);
    }
    drawn[chart.SHAPE_CHART_AREA_DEPTH] = extent(chart.SHAPE_CHART_AREA_DEPTH, 30);
    drawn[`${chart.SHAPE_CHART_AREA_DEPTH}w`] = extent(chart.SHAPE_CHART_AREA_DEPTH, 36);
    assert.deepEqual(drawn, EXTENTS);
});

// The boxes of the sprites, by shape.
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
        const layers = draw(shape, box);
        assert.ok(layers.length > 0, `shape ${shape} draws nothing`);
        for (const layer of [...layersOf('stroke', layers), ...layersOf('fill', layers)]) {
            for (const [x, y] of reach(pathOf(layer))) {
                assert.ok(Math.abs(x) <= box / 2 && Math.abs(y) <= box / 2, `shape ${shape}: ${x},${y} outside ${box}`);
            }
        }
    }
    assert.ok(!chart.isChartSprite(chart.SHAPE_CHART_ISLET - 1));
    assert.ok(!chart.isChartSprite(chart.SHAPE_CHART_AREA_DEPTH + 1));
});

// The symbols that bands of colour fill, and the outline of each.
const BANDED = ALL.filter((s) => s >= chart.SHAPE_CHART_STAKE && s <= chart.SHAPE_CHART_TOP_BOARD
    && s !== chart.SHAPE_CHART_TOP_X && s !== chart.SHAPE_CHART_TOP_CROSS);
const outlineOf = (shape) => layersOf('stroke', draw(shape, boxOf(shape))).map(pathOf).find((d) => d.endsWith('Z'));
const boundsOf = (points) => {
    const [xs, ys] = [points.map((p) => p[0]), points.map((p) => p[1])];
    return [Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys)].map((v) => Math.round(v * 100) / 100);
};

test('the bands of a mark are clipped to its outline and share out all of it', () => {
    for (const shape of BANDED) {
        const outline = outlineOf(shape);
        const layers = layersOf('fill', draw(shape, boxOf(shape), { fill2: GREEN }));
        const [first, second] = layers.map((layer) => boundsOf(reach(pathOf(layer))));
        assert.ok(layers.every((layer) => layer.includes(` clip ${outline} `)), `shape ${shape}`);
        const [left, top, right, bottom] = boundsOf(reach(outline));
        assert.deepEqual([first, second],
            [[left, top, right, (top + bottom) / 2], [left, (top + bottom) / 2, right, bottom]], `shape ${shape}`);
    }
});

test('a mark is as wide to the left of its position as to the right', () => {
    const px = (v) => Math.round(v * 1000) / 1000 + 0;
    const points = (d, side) => reach(d).map(([x, y]) => `${px(side * x)},${px(y)}`).sort();
    for (const shape of BANDED) {
        const outline = outlineOf(shape);
        assert.deepEqual([...new Set(points(outline, 1))], [...new Set(points(outline, -1))], `shape ${shape}`);
    }
});

test('the cones of a topmark point as its name says', () => {
    // Each cone's tip against its base: up or down.
    const pointing = (shape) => outlineOf(shape).split(' M').map((d) => {
        const at = reach(d.startsWith('M') ? d : `M${d}`);
        const tip = at.find(([x]) => x === 0);
        return tip[1] < at.find(([x]) => x !== 0)[1] ? 'up' : 'down';
    });
    assert.deepEqual(pointing(chart.SHAPE_CHART_TOP_CONES_UP), ['up', 'up']);
    assert.deepEqual(pointing(chart.SHAPE_CHART_TOP_CONES_DOWN), ['down', 'down']);
    assert.deepEqual(pointing(chart.SHAPE_CHART_TOP_CONES_POINT), ['down', 'up']);
    assert.deepEqual(pointing(chart.SHAPE_CHART_TOP_CONES_BASE), ['up', 'down']);
});

test('the crosses of a topmark are strokes of the colour over wider ones of the edge, on the stem', () => {
    const stem = `stroke ${css(EDGE)} 1.25px round butt M0,0 L0,-16`;
    for (const [shape, d] of [[chart.SHAPE_CHART_TOP_X, 'M-3.2,-25.2 L3.2,-18.8 M3.2,-25.2 L-3.2,-18.8'],
        [chart.SHAPE_CHART_TOP_CROSS, 'M0,-26.5 L0,-17.5 M-4.5,-22 L4.5,-22']]) {
        assert.deepEqual(draw(shape), [stem, `stroke ${css(EDGE)} 4.5px round round ${d}`, `stroke ${css(RED)} 2.5px round round ${d}`]);
    }
});

test('horizontal bands start with the first colour at the top', () => {
    const banded = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: RED, fill2: GREEN }));
    assert.deepEqual(banded, [
        [css(RED), 'M-5,-12 L5,-12 L5,-7 L-5,-7 Z'], [css(GREEN), 'M-5,-7 L5,-7 L5,-2 L-5,-2 Z'],
    ]);
    const upright = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: RED, fill2: WHITE, pattern: chart.PATTERN_VERTICAL }));
    assert.deepEqual(upright, [[RED, -5], [WHITE, -2.5], [RED, 0], [WHITE, 2.5]].map(([color, x]) =>
        [css(color), `M${x},-12 L${x + 2.5},-12 L${x + 2.5},-2 L${x},-2 Z`]));
});

// The can shrunk to 0.55 about its middle, (0, -7).
const INSIDE = 'at 0,-3.15 x0.55';
const CAN = 'M-5,-12 L5,-12 L5,-2 L-5,-2 Z';

test('a border goes round the second colour, which has the shape of the mark', () => {
    assert.deepEqual(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: RED, fill2: WHITE, pattern: chart.PATTERN_BORDER }), [
        `fill ${css(RED)} clip ${CAN} ${CAN}`, `fill ${css(WHITE)} ${INSIDE} clip ${CAN} ${CAN}`,
        `stroke ${css(EDGE)} 1px round butt ${CAN}`, `stroke ${css(EDGE)} 1px round butt ${circle(0, 0, 1.6)}`,
    ]);
});

test('three colours are three bands, whichever way they lie', () => {
    const colors = { fill: RED, fill2: WHITE, fill3: GREEN };
    const heights = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, colors));
    assert.deepEqual(heights.map((f) => f[0]), [css(RED), css(WHITE), css(GREEN)]);
    const upright = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { ...colors, pattern: chart.PATTERN_VERTICAL }));
    assert.deepEqual(upright.map((f) => f[0]), [css(RED), css(WHITE), css(GREEN)]);
});

test('squares alternate, from the first colour at the top left', () => {
    const out = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: RED, fill2: WHITE, pattern: chart.PATTERN_SQUARES }));
    assert.deepEqual(out, [
        [css(RED), 'M-5,-12 L0,-12 L0,-7 L-5,-7 Z'], [css(WHITE), 'M0,-12 L5,-12 L5,-7 L0,-7 Z'],
        [css(WHITE), 'M-5,-7 L0,-7 L0,-2 L-5,-2 Z'], [css(RED), 'M0,-7 L5,-7 L5,-2 L0,-2 Z'],
    ]);
});

test('a diagonal parts the outline from its top right to its bottom left', () => {
    const out = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: RED, fill2: WHITE, pattern: chart.PATTERN_DIAGONAL }));
    assert.deepEqual(out, [
        [css(RED), 'M-5,-12 L5,-12 L-5,-2 Z'], [css(WHITE), 'M5,-12 L5,-2 L-5,-2 Z'],
    ]);
});

test('squares inside a border', () => {
    const layers = draw(chart.SHAPE_CHART_BUOY_CAN, 30,
        { fill: WHITE, fill2: RED, fill3: GREEN, pattern: chart.PATTERN_BORDERED_SQUARES });
    const out = fills(layers);
    // Clipped to the shape of the mark, and to that shrunk.
    assert.deepEqual(layersOf('fill', layers).map((layer) => layer.includes(` ${INSIDE} clip ${CAN} clip ${CAN} `)),
        [false, true, true, true, true]);
    assert.deepEqual(out.map((f) => f[0]), [css(WHITE), css(RED), css(GREEN), css(GREEN), css(RED)]);
    // Of two colours the border's is also that of the other squares.
    const two = fills(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { fill: WHITE, fill2: RED, pattern: chart.PATTERN_BORDERED_SQUARES }));
    assert.deepEqual(two.map((f) => f[0]), [css(WHITE), css(RED), css(WHITE), css(WHITE), css(RED)]);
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
    const layers = draw(chart.SHAPE_CHART_FLARE_RED, 36, { fill: RED, fill2: GREEN });
    const two = fills(layers);
    assert.deepEqual(two.map((f) => f[0]), [css(RED), css(GREEN), css(EDGE)]);
    const drop = chart.flarePath(110);
    assert.deepEqual(layers.map((layer) => layer.includes(` clip ${drop} `)), [false, true, false, false]);
    // The clipped half: from the middle of the drop to past its end, and wider.
    const a = (110 * Math.PI) / 180;
    const corners = reach(two[1][1]).map(([x, y]) => [x * Math.sin(a) - y * Math.cos(a), x * Math.cos(a) + y * Math.sin(a)]);
    for (const end of [corners.filter(([along]) => Math.abs(along - 9.5) < 0.01), corners.filter(([along]) => along >= 16)]) {
        assert.equal(end.length, 2, `${corners}`);
        assert.ok(end.some(([, side]) => side <= -2.6) && end.some(([, side]) => side >= 2.6), `${corners}`);
    }
});

test('a hazard is a disc in the colour within dots, or bare lines when it is deep, with its own sign', () => {
    const edge = (width, d) => `stroke ${css(EDGE)} ${width}px round butt ${d}`;
    const within = (outline) => [`fill ${css(RED)} ${outline}`, edge(1, `dash 2,2 ${outline}`)];
    const disc = circle(0, 0, 5);
    const plus = edge(1.5, 'M-3.5,0 L3.5,0 M0,-3.5 L0,3.5');
    const dots = [[-2.4, -2.4], [2.4, -2.4], [-2.4, 2.4], [2.4, 2.4]].map(([x, y]) => circle(x, y, 0.8)).join(' ');
    const expected = {
        [chart.SHAPE_CHART_WRECK_DANGER]: [...within('M7.5,0 A7.5,5 0 0 1 -7.5,0 A7.5,5 0 0 1 7.5,0 Z'),
            edge(1.25, 'M-5,0 L5,0 M-3,-1.5 L-3,1.5 M0,-3 L0,3 M3,-1.5 L3,1.5')],
        [chart.SHAPE_CHART_WRECK_DEEP]: [edge(1.5, 'M-6.5,0 L6.5,0 M-3.5,-2 L-3.5,2 M0,-3.5 L0,3.5 M3.5,-2 L3.5,2')],
        // The hull heeled over, its mast, the water line and its position.
        [chart.SHAPE_CHART_WRECK_SHOWING]: [`fill ${css(RED)} M-9,0 L-7,-5 L7,-3 L6,0 Z`, edge(1, 'M-9,0 L-7,-5 L7,-3 L6,0 Z'),
            edge(1.25, 'M-1,-4 L2,-12'), edge(1.25, 'M-11,0 L11,0'), edge(1, circle(0, 0, 1.6))],
        [chart.SHAPE_CHART_ROCK_DANGER]: [...within(disc), plus],
        [chart.SHAPE_CHART_ROCK_AWASH]: [...within(disc), plus, `fill ${css(EDGE)} ${dots}`],
        [chart.SHAPE_CHART_ROCK_COVERS]: [...within(disc), edge(1.25, 'M-3.5,0 L3.5,0 M-1.75,-3 L1.75,3 M1.75,-3 L-1.75,3')],
        [chart.SHAPE_CHART_ROCK_DEEP]: [edge(1.75, 'M-4.5,0 L4.5,0 M0,-4.5 L0,4.5')],
        [chart.SHAPE_CHART_ROCK_DRY]: [`fill ${css(RED)} M-5,3 L-3,-4 L1,-5 L5,-1 L4,4 Z`, edge(1.5, 'M-5,3 L-3,-4 L1,-5 L5,-1 L4,4 Z')],
        // A plain obstruction has no dot, which the deep one has.
        [chart.SHAPE_CHART_OBSTRUCTION_DANGER]: within(disc),
        [chart.SHAPE_CHART_OBSTRUCTION_COVERS]: within(disc),
        [chart.SHAPE_CHART_OBSTRUCTION_DEEP]: [...within(disc), `fill ${css(EDGE)} ${circle(0, 0, 1.25)}`],
        [chart.SHAPE_CHART_OBSTRUCTION_DRY]: [`fill ${css(RED)} M-4,-4 L4,-4 L4,4 L-4,4 Z`, edge(1.5, 'M-4,-4 L4,-4 L4,4 L-4,4 Z')],
    };
    for (const [shape, layers] of Object.entries(expected)) assert.deepEqual(draw(Number(shape), 28), layers, `shape ${shape}`);
    // A deep one has no colour: it is open.
    assert.deepEqual(draw(chart.SHAPE_CHART_OBSTRUCTION_DEEP, 20, { fill: NONE }), expected[chart.SHAPE_CHART_OBSTRUCTION_DEEP].slice(1));
});

test('a symbol at another ratio is the same picture, larger', () => {
    assert.deepEqual(draw(chart.SHAPE_CHART_BUOY_CAN, 30, { dpr: 2 }), draw(chart.SHAPE_CHART_BUOY_CAN, 30));
});

test('the figures of a depth are of the colour, on one line in the size of their box; one that dries is underlined', () => {
    // 11 px figures stand 0.36 of that below the middle, and so does the point.
    for (const digit of [0, 7]) {
        assert.deepEqual(draw(chart.SHAPE_CHART_DIGIT0 + digit, 15), [`fillText ${css(RED)} 600 11px sans-serif center "${digit}" 0,3.96`]);
    }
    assert.deepEqual(draw(chart.SHAPE_CHART_POINT, 15), [`fill ${css(RED)} ${circle(0, 2.76, 1.2)}`]);
    assert.deepEqual(draw(chart.SHAPE_CHART_DRY_LINE, 10), [`stroke ${css(RED)} 1.25px round butt M-5,0 L5,0`]);
});

test('a hazard\'s depth has a dotted ring, a wreck\'s struck through sideways and a rock\'s upright; an area\'s a plain oval', () => {
    const oval = 'M12,0 A12,8 0 0 1 -12,0 A12,8 0 0 1 12,0 Z';
    const area = [`fill ${css(RED)} ${oval}`];
    const ring = [...area, `stroke ${css(EDGE)} 1px round butt dash 2,2 ${oval}`];
    const strokes = `stroke ${css(EDGE)} 1.5px round butt`;
    assert.deepEqual(draw(chart.SHAPE_CHART_AREA_DEPTH, 30), area);
    assert.deepEqual(draw(chart.SHAPE_CHART_OBSTRUCTION_DEPTH, 30), ring);
    assert.deepEqual(draw(chart.SHAPE_CHART_WRECK_DEPTH, 30), [...ring, `${strokes} M-15,0 L-12,0 M12,0 L15,0`]);
    assert.deepEqual(draw(chart.SHAPE_CHART_ROCK_DEPTH, 30), [...ring, `${strokes} M0,-11 L0,-8 M0,8 L0,11`]);
});

test('a wider ring keeps its height', () => {
    assert.ok(fills(draw(chart.SHAPE_CHART_OBSTRUCTION_DEPTH, 36))[0][1].startsWith('M15,0 A15,8'));
});

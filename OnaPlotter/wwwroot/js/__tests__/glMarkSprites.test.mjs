// Tests for gl/glMarkSprites.js: the AtoN and marine POI marks, rasterised
// into the sprite atlas (glAtlas.js rasterizeSprites) on a fake 2D canvas:
// every shape draws in its own box, in its fixed colours, a virtual
// AtoN dashed.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glMarkSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { rasterizeSprites, SPRITE_STRIDE } from '../gl/glAtlas.js';
import {
    circle, isMarkSprite, SHAPE_ATON_NORTH, SHAPE_ATON_EAST, SHAPE_ATON_SOUTH, SHAPE_ATON_WEST, SHAPE_ATON_PORT,
    SHAPE_ATON_STARBOARD, SHAPE_ATON_PORT_B, SHAPE_ATON_STARBOARD_B, SHAPE_ATON_ISOLATED_DANGER, SHAPE_ATON_SAFE_WATER, SHAPE_ATON_SPECIAL, SHAPE_ATON_BASE_STATION,
    SHAPE_ATON_UNKNOWN, SHAPE_POI_FUEL, SHAPE_POI_MOORING, SHAPE_POI_PIER, SHAPE_POI_PUMP_OUT, VARIANT_VIRTUAL,
} from '../gl/glMarkSprites.js';

globalThis.Path2D = class { constructor(d) { this.d = d; } };

function fakeCanvasFactory() {
    const canvases = [];
    const create = (w, h) => {
        const ops = [];
        const ctx = new Proxy({ ops }, {
            get(target, prop) {
                if (prop in target) return target[prop];
                return (...args) => ops.push([prop, ...args]);
            },
            set(target, prop, value) { target[prop] = value; ops.push(['set', prop, value]); return true; },
        });
        const canvas = { width: w, height: h, getContext: () => ctx, ctx };
        canvases.push(canvas);
        return canvas;
    };
    return { create, canvases };
}

// One sprite rasterised alone into its square: the ops that drew it.
function draw(shape, box, variant = 0, dpr = 1) {
    const f = fakeCanvasFactory();
    const side = (box + 2) * dpr;
    const canvas = rasterizeSprites(f.create, side + 2, side + 2, dpr, Float64Array.of(shape, box, 0, 0, 0, variant, 0, 0, 0, 0),
        Float64Array.of(1, 1, side, side));
    return { ops: canvas.ctx.ops };
}

// The fill colour in force at each fill of a path, in order.
function fills(ops) {
    let style = null;
    const out = [];
    for (const o of ops) {
        if (o[0] === 'set' && o[1] === 'fillStyle') style = o[2];
        if (o[0] === 'fill') out.push([style, o[1].d]);
    }
    return out;
}

const texts = (ops) => ops.filter((o) => o[0] === 'fillText').map((o) => o.slice(1));
const dashes = (ops) => ops.filter((o) => o[0] === 'setLineDash').map((o) => o[1].join(' '));

test('every AtoN and POI shape is a mark sprite, and nothing else is', () => {
    for (let s = SHAPE_ATON_NORTH; s <= SHAPE_POI_PUMP_OUT; s++) assert.ok(isMarkSprite(s), `shape ${s}`);
    assert.ok(!isMarkSprite(SHAPE_ATON_NORTH - 1));
    assert.ok(!isMarkSprite(SHAPE_POI_PUMP_OUT + 1));
});

test('circle is SVG path data of two half arcs from 3 o\'clock, clockwise, as SVG draws a circle', () => {
    assert.equal(circle(14, 14, 9), 'M23,14 A9,9 0 1 1 5,14 A9,9 0 1 1 23,14 Z');
});

test('a mark draws in its SVG viewBox, centred in its sprite at the ratio', () => {
    const { ops } = draw(SHAPE_ATON_NORTH, 28, 0, 2);
    assert.deepEqual(ops.find((o) => o[0] === 'translate'), ['translate', 31, 31]);
    const i = ops.findIndex((o) => o[0] === 'scale');
    assert.deepEqual(ops[i], ['scale', 2, 2]);
    assert.deepEqual(ops[i + 1], ['translate', -14, -14]);
    const { ops: mooring } = draw(SHAPE_POI_MOORING, 22);
    assert.ok(mooring.some((o) => o[0] === 'translate' && o[1] === -11 && o[2] === -11));
});

test('the cardinals stack two squares in black and yellow and read their quadrant', () => {
    const K = '#1b1b1b';
    const Y = '#f4c430';
    const expected = [
        [SHAPE_ATON_NORTH, K, Y, 'N'], [SHAPE_ATON_EAST, K, K, 'E'],
        [SHAPE_ATON_SOUTH, Y, K, 'S'], [SHAPE_ATON_WEST, Y, Y, 'W'],
    ];
    for (const [shape, top, bottom, letter] of expected) {
        const { ops } = draw(shape, 28);
        assert.deepEqual(fills(ops), [[top, 'M9,3 H19 V13 H9 Z'], [bottom, 'M9,13 H19 V23 H9 Z']]);
        assert.deepEqual(texts(ops), [[letter, 14, 18]]);
        assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'font' && o[2] === '700 11px sans-serif'));
    }
});

test('the other AtoNs are a can, cone, discs and diamond in their colours', () => {
    assert.deepEqual(fills(draw(SHAPE_ATON_PORT, 28).ops), [['#d62828', 'M6,6 H22 V22 H6 Z']]);
    assert.deepEqual(fills(draw(SHAPE_ATON_STARBOARD, 28).ops), [['#06a13a', 'M14,4 L22,22 L6,22 Z']]);
    // Region B: the same shapes, the colours the other way round.
    assert.deepEqual(fills(draw(SHAPE_ATON_PORT_B, 28).ops), [['#06a13a', 'M6,6 H22 V22 H6 Z']]);
    assert.deepEqual(fills(draw(SHAPE_ATON_STARBOARD_B, 28).ops), [['#d62828', 'M14,4 L22,22 L6,22 Z']]);
    const danger = draw(SHAPE_ATON_ISOLATED_DANGER, 28).ops;
    assert.deepEqual(fills(danger), [['#1b1b1b', circle(14, 14, 9)], ['#d62828', 'M5,11 H23 V17 H5 Z']]);
    assert.deepEqual(texts(danger), [['!', 14, 18]]);
    assert.deepEqual(fills(draw(SHAPE_ATON_SAFE_WATER, 28).ops), [['#fff', circle(14, 14, 9)]]);
    assert.deepEqual(fills(draw(SHAPE_ATON_SPECIAL, 28).ops), [['#f4c430', circle(14, 14, 9)]]);
    assert.deepEqual(fills(draw(SHAPE_ATON_BASE_STATION, 28).ops), [['#3b82f6', 'M6,14 H22 V24 H6 Z']]);
    assert.deepEqual(fills(draw(SHAPE_ATON_UNKNOWN, 28).ops), [['#6b7280', 'M14,5 L23,14 L14,23 L5,14 Z']]);
});

test('a virtual AtoN dashes its outline 4 2; the base station and the marks\' own lines stay solid', () => {
    assert.deepEqual(dashes(draw(SHAPE_ATON_NORTH, 28, VARIANT_VIRTUAL).ops), ['4 2', '', '4 2', '']);
    assert.deepEqual(dashes(draw(SHAPE_ATON_NORTH, 28).ops), ['', '', '', '']);
    // The disc dashed, the stripe solid.
    assert.deepEqual(dashes(draw(SHAPE_ATON_SAFE_WATER, 28, VARIANT_VIRTUAL).ops), ['4 2', '', '', '']);
    assert.ok(dashes(draw(SHAPE_ATON_BASE_STATION, 28, VARIANT_VIRTUAL).ops).every((d) => d === ''));
});

test('a POI is its category\'s shape and colour with a white edge and its letter', () => {
    const fuel = draw(SHAPE_POI_FUEL, 28).ops;
    assert.deepEqual(fills(fuel), [['#0066cc', circle(14, 14, 11)]]);
    assert.deepEqual(texts(fuel), [['F', 14, 19]]);
    assert.ok(fuel.some((o) => o[0] === 'set' && o[1] === 'strokeStyle' && o[2] === '#fff'));
    assert.ok(fuel.some((o) => o[0] === 'set' && o[1] === 'font' && o[2] === '700 14px sans-serif'));
    assert.deepEqual(fills(draw(SHAPE_POI_PIER, 26).ops), [['#555', 'M4,9 H22 V17 H4 Z']]);
    assert.deepEqual(texts(draw(SHAPE_POI_PUMP_OUT, 22).ops), [['PO', 11, 15]]);
});

test('every mark shape draws something in its own save and restore', () => {
    const specs = [];
    for (let s = SHAPE_ATON_NORTH; s <= SHAPE_POI_PUMP_OUT; s++) specs.push(s, 28, 0, 0, 0, 0, 0, 0, 0, 0);
    const f = fakeCanvasFactory();
    const count = specs.length / SPRITE_STRIDE;
    const rects = Float64Array.from(Array.from({ length: count }, (_, i) => [1 + i * 31, 1, 30, 30]).flat());
    const { ctx: { ops } } = rasterizeSprites(f.create, 1024, 32, 1, Float64Array.from(specs), rects);
    assert.equal(ops.filter((o) => o[0] === 'save').length, count);
    assert.equal(ops.filter((o) => o[0] === 'restore').length, count);
    assert.ok(fills(ops).length >= count);
});

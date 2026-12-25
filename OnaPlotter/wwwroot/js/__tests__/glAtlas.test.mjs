// Tests for gl/glAtlas.js: shelf packing of the sprites (tallest first,
// padding, entries that do not fit), the colour helper, rasterising sprites
// at the device pixel ratio, and measuring and drawing labels in their looks
// (the name pill and the CPA chip) on a fake 2D canvas.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glAtlas.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
    packShelves, cssRgba, rasterizeSprites, addSprites, measureLabel, measureLabels, drawLabel, rasterizeLabels, lineFont, labelLines, baselineY,
    lineHeight, PADDING, SPRITE_STRIDE, SHAPE_CIRCLE, SHAPE_CHEVRON, VARIANT_OWN, CATEGORY_SAIL,
    CATEGORY_COMMERCIAL, LOOK_STRIDE, PLACEMENT_STRIDE, SHAPE_RADAR_TARGET, SHAPE_BEACON, SHAPE_SART_BEACON,
    SHAPE_MOB_BEACON, SHAPE_EPIRB_BEACON, SHAPE_CROSS, SHAPE_OWN_RING,
} from '../gl/glAtlas.js';

// Canvas 2D's Path2D, recorded (node has none).
globalThis.Path2D = class { constructor(d) { this.d = d; } };

// The px size of a CSS font: "700 23px x" -> 23.
const fontSize = (font) => Number(/(\d+(?:\.\d+)?)px/.exec(font ?? '10px x')[1]);

function fakeCanvasFactory() {
    const canvases = [];
    const create = (w, h) => {
        const ops = [];
        const ctx = new Proxy({ ops }, {
            get(target, prop) {
                if (prop in target) return target[prop];
                // Half an em per character at the current font.
                if (prop === 'measureText') return (text) => ({ width: text.length * fontSize(target.font) * 0.5 });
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

// LabelLooks.Dark's table: the Name pill, the danger chip, the warn chip.
const NAME = 0;
const DANGER = 1;
const WATER = 3;
const RED = (0xef | (0x44 << 8) | (0x44 << 16) | (255 << 24)) | 0;
const LOOKS = Float64Array.of(
    11, 400, 11, 400, 1.5, 6, 2, 0, 4, 0x1912_0f | (255 << 24), -1, 0, 0, 0, 0,
    11, 500, 11.5, 700, 1.25, 8, 3, 1, 4, -1, -1, RED, 0, 0, 0,
    11, 500, 11.5, 700, 1.25, 8, 3, 1, 4, -1, -1, -1, 0, 0, 0,
    11, 400, 11, 400, 1.2, 1, 0, 0, 0, 0, -1, 0, 1.5, RED, 1);

test('packing places the tallest first, left to right, with padding', () => {
    const p = packShelves(Float64Array.of(10, 10, 4, 20), 64);

    assert.deepEqual(Array.from(p.rects), [6, 1, 10, 10, 1, 1, 4, 20]);
    assert.equal(p.width, 17);
    assert.equal(p.height, 22);
});

test('a full row starts a new shelf; an entry that cannot fit stays empty', () => {
    // Two 10 x 5 entries need 23 px side by side: the second goes below.
    const p = packShelves(Float64Array.of(10, 5, 10, 5, 100, 5, 0, 0), 22);

    assert.deepEqual(Array.from(p.rects.subarray(0, 8)), [1, 1, 10, 5, 1, 7, 10, 5]);
    assert.deepEqual(Array.from(p.rects.subarray(8)), [0, 0, 0, 0, 0, 0, 0, 0]);
    assert.equal(p.height, 7 + 5 + PADDING);
    assert.equal(p.dropped, 1);
});

test('an entry past the bottom of the largest atlas stays empty', () => {
    const p = packShelves(Float64Array.of(10, 10, 10, 10), 13);

    assert.deepEqual(Array.from(p.rects.subarray(4)), [0, 0, 0, 0]);
    assert.equal(p.dropped, 1);
});

test('cssRgba reads Rgba.Packed: little-endian R, G, B, A', () => {
    assert.equal(cssRgba((0x11 | (0x22 << 8) | (0x33 << 16) | (0x80 << 24)) | 0), `rgba(17, 34, 51, ${128 / 255})`);
});

test('sprites rasterise at the ratio and report device-pixel rects', () => {
    const f = fakeCanvasFactory();
    const specs = Float64Array.of(SHAPE_CIRCLE, 14, 2, 0xff0000ff | 0, 0xff00ff00 | 0, 0, 0, SHAPE_CIRCLE, 20, 1.5, -1, -1, 0, 0);

    const r = rasterizeSprites(f.create, 4096, 2, specs);

    assert.equal(r.rects.length, 2 * 4);
    // Circle: (14 + 2 + 2) * 2 = 36 device px square.
    assert.deepEqual(Array.from(r.rects.subarray(2, 4)), [36, 36]);
    const atlas = f.canvases.at(-1);
    const ops = atlas.ctx.ops;
    assert.ok(ops.some((o) => o[0] === 'arc' && o[3] === 14));
    assert.equal(ops.filter((o) => o[0] === 'fillText').length, 0, 'no text in the sprite atlas');
    assert.equal(SPRITE_STRIDE, 7);
});

const circles = (count, sizePx) =>
    Float64Array.from({ length: count * SPRITE_STRIDE }, (_, k) => [SHAPE_CIRCLE, sizePx, 0, -1, -1, 0, 0][k % SPRITE_STRIDE]);

test('added sprites go into the free room of the sheet, one slot each, and overlap nothing', () => {
    const f = fakeCanvasFactory();
    const sheet = rasterizeSprites(f.create, 4096, 1, circles(60, 28));
    const placed = [];
    const keep = (rects) => { for (let i = 0; i < rects.length; i += 4) placed.push(Array.from(rects.subarray(i, i + 4))); };
    keep(sheet.rects);
    const uploads = [];
    const slot = f.create(1, 1);

    for (const size of [20, 40, 28]) {
        keep(addSprites(sheet, slot, 1, circles(5, size), (c, x, y) => uploads.push([x, y, c.width, c.height])));
    }

    assert.equal(placed.length, 75);
    assert.deepEqual(uploads, placed.slice(60).map(([x, y, w, h]) => [x - PADDING, y - PADDING, w + 2 * PADDING, h + 2 * PADDING]));
    for (const [i, a] of placed.entries()) {
        assert.ok(a[0] >= PADDING && a[1] >= PADDING && a[0] + a[2] + PADDING <= sheet.width && a[1] + a[3] + PADDING <= sheet.height);
        for (const b of placed.slice(i + 1)) {
            const apart = a[0] + a[2] < b[0] || b[0] + b[2] < a[0] || a[1] + a[3] < b[1] || b[1] + b[3] < a[1];
            assert.ok(apart, `${a} overlaps ${b}`);
        }
    }
});

test('sprites that do not all fit the sheet are not drawn, and its free room stays', () => {
    const f = fakeCanvasFactory();
    const sheet = rasterizeSprites(f.create, 128, 1, circles(4, 28));
    const { end } = sheet;

    assert.equal(addSprites(sheet, f.create(1, 1), 1, circles(20, 28), () => assert.fail('nothing is drawn')), null);

    assert.equal(sheet.end, end);
    assert.ok(addSprites(sheet, f.create(1, 1), 1, circles(1, 28), () => {}));
});

test('a chevron is the vessel polygon, outlined by variant, with its ship glyph', () => {
    const f = fakeCanvasFactory();
    const specs = Float64Array.of(
        SHAPE_CHEVRON, 28, 0, -1, -1, VARIANT_OWN, CATEGORY_SAIL,
        SHAPE_CHEVRON, 28, 0, -1, -1, 0, CATEGORY_COMMERCIAL);

    const r = rasterizeSprites(f.create, 4096, 2, specs);

    assert.deepEqual(Array.from(r.rects.subarray(2, 4)), [60, 60]);
    const ops = f.canvases.at(-1).ctx.ops;
    const hulls = ops.filter((o) => o[0] === 'fill' && o[1] instanceof globalThis.Path2D).map((o) => o[1].d);
    // h = 14: 0,-(h-2) h-6,h-4 0,h-8 -(h-6),h-4.
    assert.deepEqual(hulls, ['M0,-12 L8,10 L0,6 L-8,10 Z', 'M0,-12 L8,10 L0,6 L-8,10 Z']);
    const widths = ops.filter((o) => o[0] === 'set' && o[1] === 'lineWidth').map((o) => o[2]);
    // Own: halo 3.4, white outline 1.2; target: halo 2.8, outline 0.8 (glyph strokes 0.9).
    assert.deepEqual(widths.slice(0, 6), [3.4, 1.2, 0.9, 2.8, 0.8, 0.9]);
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'globalAlpha' && o[2] === 0.9));
    // Sail: a diamond (moveTo 0,-3); commercial: a dot (arc r 1.8).
    assert.ok(ops.some((o) => o[0] === 'moveTo' && o[1] === 0 && o[2] === -3));
    assert.ok(ops.some((o) => o[0] === 'arc' && o[3] === 1.8));
});

test('a radar target is an open triangle over a halo, with a centre dot, in the tone', () => {
    const f = fakeCanvasFactory();
    const tone = (0xb0 | (0x8d << 8) | (0x5a << 16) | (255 << 24)) | 0;
    const specs = Float64Array.of(SHAPE_RADAR_TARGET, 26, 0, tone, 0, 0, 0);

    const r = rasterizeSprites(f.create, 4096, 1, specs);

    // (26 + 0 + 2) device px square at 1.
    assert.deepEqual(Array.from(r.rects.subarray(2, 4)), [28, 28]);
    const ops = f.canvases.at(-1).ctx.ops;
    // h = 13: 0,-(h-3) h-4,h-5 -(h-4),h-5, stroked twice (halo, tone), never filled.
    const strokes = ops.filter((o) => o[0] === 'stroke' && o[1] instanceof globalThis.Path2D).map((o) => o[1].d);
    assert.deepEqual(strokes, ['M0,-10 L9,8 L-9,8 Z', 'M0,-10 L9,8 L-9,8 Z']);
    assert.ok(!ops.some((o) => o[0] === 'fill' && o[1] instanceof globalThis.Path2D));
    const widths = ops.filter((o) => o[0] === 'set' && o[1] === 'lineWidth').map((o) => o[2]);
    assert.deepEqual(widths, [3.4, 1.6]);
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'strokeStyle' && o[2] === cssRgba(tone)));
    assert.ok(ops.some((o) => o[0] === 'arc' && o[3] === 2.4));
    assert.ok(ops.some((o) => o[0] === 'arc' && o[3] === 1.6));
});

test('a beacon is the red bullseye with its glow, and reads its category', () => {
    const f = fakeCanvasFactory();
    const specs = Float64Array.of(
        SHAPE_SART_BEACON, 44, 0, 0, 0, 0, 0,
        SHAPE_MOB_BEACON, 44, 0, 0, 0, 0, 0,
        SHAPE_EPIRB_BEACON, 44, 0, 0, 0, 0, 0,
        SHAPE_BEACON, 44, 0, 0, 0, 0, 0);

    const r = rasterizeSprites(f.create, 4096, 2, specs);

    // (44 + 2 + 2 x 8 of glow) x 2 = 124 device px square.
    assert.deepEqual(Array.from(r.rects.subarray(2, 4)), [124, 124]);
    const ops = f.canvases.at(-1).ctx.ops;
    assert.ok(ops.some((o) => o[0] === 'arc' && o[3] === 18));
    assert.ok(ops.some((o) => o[0] === 'arc' && o[3] === 10));
    // The glow is in device px, so it scales with the ratio by hand.
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'shadowBlur' && o[2] === 12));
    const texts = ops.filter((o) => o[0] === 'fillText').map((o) => o[1]);
    assert.deepEqual(texts, ['SART', 'MOB', 'EPIRB']);
    assert.equal(ops.filter((o) => o[0] === 'strokeText').length, 3);
});

test('a cross is the bold severity "×" under its two dark shadows', () => {
    const f = fakeCanvasFactory();
    const red = (0xef | (0x44 << 8) | (0x44 << 16) | (255 << 24)) | 0;
    const r = rasterizeSprites(f.create, 4096, 1, Float64Array.of(SHAPE_CROSS, 18, 0, red, 0, 0, 0));

    // (18 + 2 + 2 x 4 of shadow) at 1.
    assert.deepEqual(Array.from(r.rects.subarray(0, 4)).slice(2), [28, 28]);
    const ops = f.canvases.at(-1).ctx.ops;
    assert.deepEqual(ops.filter((o) => o[0] === 'fillText').map((o) => o[1]), ['\u00d7', '\u00d7']);
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'fillStyle' && o[2] === cssRgba(red)));
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'font' && o[2] === '700 22px sans-serif'));
    const blurs = ops.filter((o) => o[0] === 'set' && o[1] === 'shadowBlur').map((o) => o[2]);
    assert.deepEqual(blurs, [4, 2]);
});

test('the own boat without a heading is a ring: halo, white, the fill, then the outlined dot', () => {
    const f = fakeCanvasFactory();
    const pink = (0xec | (0x48 << 8) | (0x99 << 16) | (255 << 24)) | 0;
    const r = rasterizeSprites(f.create, 4096, 2, Float64Array.of(SHAPE_OWN_RING, 30, 0, pink, -1, 0, 0));

    // (30 + 0 + 2) x 2 device px square.
    assert.deepEqual(Array.from(r.rects.subarray(2, 4)), [64, 64]);
    const ops = f.canvases.at(-1).ctx.ops;
    // r = h - 6 = 9 for the three rings, 2.2 for the dot.
    assert.deepEqual(ops.filter((o) => o[0] === 'arc').map((o) => o[3]), [9, 9, 9, 2.2]);
    const widths = ops.filter((o) => o[0] === 'set' && o[1] === 'lineWidth').map((o) => o[2]);
    assert.deepEqual(widths, [6, 4.4, 2.6, 1]);
    const strokes = ops.filter((o) => o[0] === 'set' && o[1] === 'strokeStyle').map((o) => o[2]);
    assert.deepEqual(strokes, ['rgba(0,0,0,0.4)', '#fff', cssRgba(pink), '#fff']);
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'fillStyle' && o[2] === cssRgba(pink)));
    // Never turned: no rotation in the sprite itself.
    assert.ok(!ops.some((o) => o[0] === 'rotate'));
});

// --- Labels ------------------------------------------------------------------------

test('a chip\'s first line is its bold 11.5 px title, the rest the 11 px body', () => {
    assert.equal(lineFont(LOOKS, DANGER, 0, 'Helvetica', 2), '700 23px Helvetica');
    assert.equal(lineFont(LOOKS, DANGER, 1, 'Helvetica', 2), '500 22px Helvetica');
    assert.equal(lineFont(LOOKS, NAME, 0, 'Helvetica', 1), '400 11px Helvetica');
    // Line heights: the title line at 1.25 of 11.5, the body at 1.25 of 11;
    // the pill at 1.5.
    assert.equal(lineHeight(LOOKS, DANGER, 0), 14.375);
    assert.equal(lineHeight(LOOKS, DANGER, 1), 13.75);
    assert.equal(lineHeight(LOOKS, NAME, 0), 16.5);
    assert.equal(LOOK_STRIDE, 15);
});

test('a label measures as its widest line plus padding and border, at the ratio, in whole device px', () => {
    const f = fakeCanvasFactory();
    const ctx = f.create(1, 1).getContext('2d');
    const out = new Float64Array(4);

    // "Ona" at 11 px x 2: 3 x 11 = 33 wide + 2 x 6 x 2 = 57; (16.5 + 4) x 2 = 41.
    measureLabel(ctx, 2, 'x', LOOKS, NAME, 'Ona', out, 0);
    // A chip at 1: the bold title (5 x 5.75 = 28.75) is wider than the
    // figures (4 x 5.5 = 22): 28.75 + 2 x 9 = 46.75 -> 47; 14.375 + 13.75 + 8 = 36.125 -> 37.
    measureLabel(ctx, 1, 'x', LOOKS, DANGER, 'Freya\n0.12', out, 2);

    assert.deepEqual(Array.from(out), [57, 41, 47, 37]);
});

test('measureLabels measures each text in its own look', () => {
    const f = fakeCanvasFactory();
    const ctx = f.create(1, 1).getContext('2d');
    const out = new Float64Array(4);

    measureLabels(ctx, 1, 'x', LOOKS, ['Ona', 'Ona'], Float64Array.of(NAME, DANGER), 2, out);

    assert.notEqual(out[0], out[2]);
    assert.ok(out[3] > out[1], 'the chip is taller than the pill');
});

test('a chip draws its fill, a red border inside the box, and each line centred, the title first', () => {
    const f = fakeCanvasFactory();
    const ctx = f.create(100, 100).getContext('2d');

    drawLabel(ctx, 2, 'x', LOOKS, DANGER, 'Freya\n0.12nm', 10, 20, 94, 74);

    const ops = ctx.ops;
    const texts = ops.filter((o) => o[0] === 'fillText');
    assert.deepEqual(texts.map((o) => o[1]), ['Freya', '0.12nm']);
    // Centred: x = 10 + 94 / 2; line 1 middle at 20 + 4 x 2 + 14.375; line 2 below it.
    assert.deepEqual(texts.map((o) => o[2]), [57, 57]);
    assert.equal(texts[0][3], 20 + 8 + 14.375);
    assert.equal(texts[1][3], 20 + 8 + 28.75 + 13.75);
    const fonts = ops.filter((o) => o[0] === 'set' && o[1] === 'font').map((o) => o[2]);
    assert.deepEqual(fonts, ['700 23px x', '500 22px x']);
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'strokeStyle' && o[2] === cssRgba(RED)));
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'lineWidth' && o[2] === 2));
    // The border is stroked on a path inset by half its width.
    const moves = ops.filter((o) => o[0] === 'moveTo');
    assert.deepEqual(moves.at(-1), ['moveTo', 11 + 7, 21]);
});

test('a name of the map is italic, its halo stroked under the letters and counted in its box', () => {
    const f = fakeCanvasFactory();
    const ctx = f.create(100, 100).getContext('2d');
    const out = new Float64Array(2);

    measureLabel(ctx, 2, 'x', LOOKS, WATER, 'Elbe', out, 0);
    // 4 x 11 = 44 wide + 2 x (1 + 1.5) x 2 = 54; (13.2 + 3) x 2 = 32.4 -> 33.
    assert.deepEqual(Array.from(out), [54, 33]);

    ctx.ops.length = 0;
    drawLabel(ctx, 2, 'x', LOOKS, WATER, 'Elbe', 0, 0, 54, 33);
    const ops = ctx.ops;
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'font' && o[2] === 'italic 400 22px x'));
    const texts = ops.filter((o) => o[0] === 'strokeText' || o[0] === 'fillText');
    assert.deepEqual(texts.map((o) => o[0]), ['strokeText', 'fillText']);
    assert.deepEqual(texts[0].slice(1), texts[1].slice(1));
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'lineWidth' && o[2] === 6));
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'strokeStyle' && o[2] === cssRgba(RED)));
});

test('a pill has no border and an empty line draws no text', () => {
    const f = fakeCanvasFactory();
    const ctx = f.create(100, 100).getContext('2d');

    drawLabel(ctx, 1, 'x', LOOKS, NAME, '', 0, 0, 48, 21);

    assert.equal(ctx.ops.filter((o) => o[0] === 'stroke').length, 0);
    assert.equal(ctx.ops.filter((o) => o[0] === 'fillText').length, 0);
    assert.equal(ctx.ops.filter((o) => o[0] === 'fill').length, 1);
});

test('rasterizeLabels draws every placement into one canvas as large as the slots reach', () => {
    const f = fakeCanvasFactory();
    const placements = Float64Array.of(NAME, 1, 1, 30, 21, DANGER, 1, 24, 60, 37);

    const canvas = rasterizeLabels(f.create, 1, 'x', LOOKS, ['Ona', 'Freya\n0.12'], placements, 2);

    assert.equal(canvas.width, 1 + 60 + PADDING);
    assert.equal(canvas.height, 24 + 37 + PADDING);
    assert.deepEqual(canvas.ctx.ops.filter((o) => o[0] === 'fillText').map((o) => o[1]), ['Ona', 'Freya', '0.12']);
    assert.equal(rasterizeLabels(f.create, 1, 'x', LOOKS, [], new Float64Array(0), 0), null);
    assert.equal(PLACEMENT_STRIDE, 5);
});

test('spaces collapse as HTML lays them out, in measuring and drawing alike', () => {
    assert.deepEqual(labelLines('Freya\n0.12nm  T -9′ '), ['Freya', '0.12nm T -9′']);
    assert.deepEqual(labelLines('  Ona\t Tern  '), ['Ona Tern']);
    assert.deepEqual(labelLines(''), ['']);
    const f = fakeCanvasFactory();
    const ctx = f.create(1, 1).getContext('2d');
    const a = new Float64Array(2);
    const b = new Float64Array(2);
    measureLabel(ctx, 1, 'x', LOOKS, DANGER, 'Freya\n0.12nm  T -9', a, 0);
    measureLabel(ctx, 1, 'x', LOOKS, DANGER, 'Freya\n0.12nm T -9', b, 0);
    assert.deepEqual(Array.from(a), Array.from(b));
    drawLabel(ctx, 1, 'x', LOOKS, DANGER, 'Freya\n0.12nm  T -9', 0, 0, 80, 40);
    assert.ok(ctx.ops.some((o) => o[0] === 'fillText' && o[1] === '0.12nm T -9'));
});

test('a line sits on the alphabetic baseline CSS gives it when the font reports its ascent', () => {
    // A 33 px line, ascent 17, descent 5: half the 11 px of leading above.
    assert.equal(baselineY(100, 33, { fontBoundingBoxAscent: 17, fontBoundingBoxDescent: 5 }), 100 + 5.5 + 17);
    assert.equal(baselineY(100, 33, { width: 10 }), null);

    const ops = [];
    const ctx = new Proxy({ ops }, {
        get(target, prop) {
            if (prop in target) return target[prop];
            if (prop === 'measureText') return () => ({ width: 10, fontBoundingBoxAscent: 10, fontBoundingBoxDescent: 3 });
            return (...args) => ops.push([prop, ...args]);
        },
        set(target, prop, value) { target[prop] = value; ops.push(['set', prop, value]); return true; },
    });
    drawLabel(ctx, 1, 'x', LOOKS, NAME, 'Ona', 0, 0, 30, 21);

    // Line top 2 (padding), 16.5 high: 2 + (16.5 - 13) / 2 + 10.
    const text = ops.find((o) => o[0] === 'fillText');
    assert.equal(text[3], 2 + 1.75 + 10);
    assert.ok(ops.some((o) => o[0] === 'set' && o[1] === 'textBaseline' && o[2] === 'alphabetic'));
});

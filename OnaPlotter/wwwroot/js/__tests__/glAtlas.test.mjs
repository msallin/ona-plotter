// Tests for gl/glAtlas.js: the colour helper, what the vessels, targets and
// beacons paint in the squares C# placed them in, and measuring and drawing
// labels in their looks (the name pill, the CPA chip, a name of the map).
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glAtlas.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createCanvas, spriteLayers } from './fakeCanvas.mjs';
import {
    cssRgba, rasterizeSprites, addSprites, addLabels, measureLabel, measureLabels, drawLabel, rasterizeLabels, lineFont, labelLines, baselineY,
    lineHeight, PADDING, SPRITE_STRIDE, SHAPE_CIRCLE, SHAPE_CHEVRON, VARIANT_OWN, CATEGORY_SAIL, CATEGORY_FISH,
    CATEGORY_COMMERCIAL, CATEGORY_SERVICE, LOOK_STRIDE, PLACEMENT_STRIDE, SHAPE_RADAR_TARGET, SHAPE_BEACON, SHAPE_SART_BEACON,
    SHAPE_MOB_BEACON, SHAPE_EPIRB_BEACON, SHAPE_CROSS, SHAPE_OWN_RING,
} from '../gl/glAtlas.js';

// LabelLooks.Dark's table: the Name pill, the danger chip, the warn chip and a
// name of the water.
const NAME = 0;
const DANGER = 1;
const WATER = 3;
const RED = (0xef | (0x44 << 8) | (0x44 << 16) | (255 << 24)) | 0;
const PILL = 0x1912_0f | (255 << 24);
const LOOKS = Float64Array.of(
    11, 400, 11, 400, 1.5, 6, 2, 0, 4, PILL, -1, 0, 0, 0, 0,
    11, 500, 11.5, 700, 1.25, 8, 3, 1, 4, PILL, -1, RED, 0, 0, 0,
    11, 500, 11.5, 700, 1.25, 8, 3, 1, 4, -1, -1, -1, 0, 0, 0,
    11, 400, 11, 400, 1.2, 1, 0, 0, 0, 0, -1, 0, 1.5, RED, 1);
const red = cssRgba(RED);
const pill = cssRgba(PILL);
const white = cssRgba(-1);

// The path of a box (x, y, w, h) with corners of `r`.
const box = (x, y, w, h, r) => `M${x + r},${y} T${x + w},${y} ${x + w},${y + h} r${r} T${x + w},${y + h} ${x},${y + h} r${r} `
    + `T${x},${y + h} ${x},${y} r${r} T${x},${y} ${x + w},${y} r${r} Z`;

test('cssRgba reads Rgba.Packed: little-endian R, G, B, A', () => {
    assert.equal(cssRgba((0x11 | (0x22 << 8) | (0x33 << 16) | (0x80 << 24)) | 0), `rgba(17, 34, 51, ${128 / 255})`);
});

test('sprites are drawn into their squares at the ratio, into a canvas of the drawn size; an empty square is none', () => {
    const specs = Float64Array.of(
        SHAPE_CIRCLE, 14, 2, RED, -1, 0, 0, 0, 0, 0,
        SHAPE_CIRCLE, 14, 2, RED, -1, 0, 0, 0, 0, 0,
        SHAPE_CIRCLE, 20, 0, -1, RED, 0, 0, 0, 0, 0);

    const canvas = rasterizeSprites(createCanvas, 90, 50, 2, specs, Float64Array.of(1, 1, 36, 36, 0, 0, 0, 0, 38, 1, 48, 48));

    assert.deepEqual([canvas.width, canvas.height], [90, 50]);
    // The edge centred on the first disc's; the second has none.
    assert.deepEqual(canvas.layers, [
        `fill ${red} at 19,19 x1 O0,0 r14`, `stroke ${white} 4px round butt at 19,19 x1 O0,0 r14`,
        `fill ${white} at 62,25 x1 O0,0 r20`,
    ]);
    assert.equal(SPRITE_STRIDE, 10);
});

const circles = (count, sizePx) =>
    Float64Array.from({ length: count * SPRITE_STRIDE }, (_, k) => [SHAPE_CIRCLE, sizePx, 0, -1, -1, 0, 0, 0, 0, 0][k % SPRITE_STRIDE]);

test('added sprites are each drawn alone into the slot canvas, padding included, and uploaded at their rect', () => {
    const uploads = [];
    // The second as large as the first, which is wiped for it.
    addSprites(createCanvas(1, 1), 1, circles(3, 14), Float64Array.of(40, 20, 16, 16, 60, 20, 16, 16, 80, 20, 30, 30),
        (c, x, y) => uploads.push([x, y, c.width, c.height, c.layers]));

    assert.deepEqual(uploads, [
        [39, 19, 18, 18, [`fill ${white} at 9,9 x1 O0,0 r7`]], [59, 19, 18, 18, [`fill ${white} at 9,9 x1 O0,0 r7`]],
        [79, 19, 32, 32, [`fill ${white} at 16,16 x1 O0,0 r7`]],
    ]);
});

test('a chevron is the vessel polygon in its tone over a halo, the own one bolder and opaque', () => {
    const hull = 'M0,-12 L8,10 L0,6 L-8,10 Z';
    for (const dpr of [1, 2]) {
        assert.deepEqual(spriteLayers(30, [SHAPE_CHEVRON, 28, 0, RED, 0, VARIANT_OWN], { dpr }), [
            `stroke rgba(0,0,0,0.4) 3.4px round butt ${hull}`, `fill ${red} ${hull}`, `stroke #fff 1.2px round butt ${hull}`,
        ]);
    }
    assert.deepEqual(spriteLayers(30, [SHAPE_CHEVRON, 28, 0, RED]), [
        `stroke rgba(0,0,0,0.4) 2.8px round butt ${hull}`, `fill ${red} 0.9 ${hull}`,
        `stroke rgba(255,255,255,0.5) 0.8px round butt 0.9 ${hull}`,
    ]);
});

test('each ship type has its own glyph, and an unknown one none', () => {
    const glyph = (category) => spriteLayers(30, [SHAPE_CHEVRON, 28, 0, RED, 0, 0, category]).slice(3);
    const ink = 'stroke rgba(0,0,0,0.7) 0.9px round round';

    // A sail, crossed nets, a cargo hold and a plus.
    const sail = 'M0,-3 L2.5,0 L0,3 L-2.5,0 Z';
    assert.deepEqual(glyph(CATEGORY_SAIL), [`fill rgba(255,255,255,0.85) ${sail}`, `${ink} ${sail}`]);
    assert.deepEqual(glyph(CATEGORY_FISH), [`${ink} M-2.5,-2 L2.5,2 M-2.5,2 L2.5,-2`]);
    assert.deepEqual(glyph(CATEGORY_COMMERCIAL), ['fill rgba(0,0,0,0.75) O0,0.5 r1.8']);
    assert.deepEqual(glyph(CATEGORY_SERVICE), [`${ink} M-2.5,0 L2.5,0 M0,-2.5 L0,2.5`]);
    assert.deepEqual(glyph(9), []);
});

test('a radar target is an open triangle over a halo, with a centre dot, in the tone', () => {
    const hull = 'M0,-10 L9,8 L-9,8 Z';
    assert.deepEqual(spriteLayers(28, [SHAPE_RADAR_TARGET, 26, 0, RED], { dpr: 2 }), [
        `stroke rgba(0,0,0,0.4) 3.4px round butt ${hull}`, `stroke ${red} 1.6px round butt 0.95 ${hull}`,
        'fill rgba(0,0,0,0.4) O0,0 r2.4', `fill ${red} O0,0 r1.6`,
    ]);
});

test('a beacon is the red bullseye with its glow, and reads its category', () => {
    for (const [shape, text] of [[SHAPE_SART_BEACON, 'SART'], [SHAPE_MOB_BEACON, 'MOB'], [SHAPE_EPIRB_BEACON, 'EPIRB'], [SHAPE_BEACON, null]]) {
        // The glow is in device px, so it scales with the ratio by hand.
        const glow = 'shadow rgba(239,68,68,0.65) 0,12';
        const type = `700 7px sans-serif center 0.35px ${glow}`;
        assert.deepEqual(spriteLayers(62, [shape, 44], { dpr: 2 }), [
            `fill rgba(239,68,68,0.18) ${glow} O0,0 r18`, `stroke #ef4444 2px ${glow} O0,0 r18`,
            `fill rgba(239,68,68,0.35) ${glow} O0,0 r10`, `stroke #ef4444 1.2px ${glow} O0,0 r10`,
            ...(text ? [`strokeText #7f1d1d 0.6px ${type} "${text}" 0,3`, `fillText #fff ${type} "${text}" 0,3`] : []),
        ]);
    }
});

test('a cross is two arms of its stroke width in the severity colour under two dark shadows', () => {
    const arms = 'M-5.5,-5.5 L5.5,5.5 M5.5,-5.5 L-5.5,5.5';
    for (const width of [4.5, 2]) {
        assert.deepEqual(spriteLayers(28, [SHAPE_CROSS, 18, width, RED], { dpr: 2 }), [
            `stroke ${red} ${width}px shadow rgba(0,0,0,0.55) 0,8 ${arms}`,
            `stroke ${red} ${width}px shadow rgba(0,0,0,0.85) 0,4 ${arms}`,
        ]);
    }
});

test('the own boat without a heading is a ring: halo, white, the fill, then the outlined dot', () => {
    assert.deepEqual(spriteLayers(32, [SHAPE_OWN_RING, 30, 0, RED, -1], { dpr: 2 }), [
        'stroke rgba(0,0,0,0.4) 6px O0,0 r9', 'stroke #fff 4.4px O0,0 r9', `stroke ${red} 2.6px O0,0 r9`,
        `fill ${red} O0,0 r2.2`, 'stroke #fff 1px O0,0 r2.2',
    ]);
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
    const ctx = createCanvas(1, 1).getContext('2d');
    const out = new Float64Array(4);

    // "Ona" at 11 px x 2: 3 x 11 = 33 wide + 2 x 6 x 2 = 57; (16.5 + 4) x 2 = 41.
    measureLabel(ctx, 2, 'x', LOOKS, NAME, 'Ona', out, 0);
    // A chip at 1: the bold title (5 x 5.75 = 28.75) is wider than the
    // figures (4 x 5.5 = 22): 28.75 + 2 x 9 = 46.75 -> 47; 14.375 + 13.75 + 8 = 36.125 -> 37.
    measureLabel(ctx, 1, 'x', LOOKS, DANGER, 'Freya\n0.12', out, 2);

    assert.deepEqual(Array.from(out), [57, 41, 47, 37]);
});

test('measureLabels measures each text in its own look', () => {
    const ctx = createCanvas(1, 1).getContext('2d');
    const out = new Float64Array(4);

    measureLabels(ctx, 1, 'x', LOOKS, ['Ona', 'Ona'], Float64Array.of(NAME, DANGER), 2, out);

    assert.notEqual(out[0], out[2]);
    assert.ok(out[3] > out[1], 'the chip is taller than the pill');
});

test('added labels are each drawn alone into the slot canvas, padding included, and uploaded at their box', () => {
    const uploads = [];
    const sizes = [[60, 33], [60, 33], [60, 21], [48, 21]];
    const placements = Float64Array.from([...sizes, [9, 9]].flatMap(([w, h], i) => [WATER, 1 + 70 * i, 1, w, h]));

    addLabels(createCanvas(1, 1), 2, 'x', LOOKS, ['Elbe', 'Oste', 'Eider', '', 'Weser'], placements, 4,
        (c, x, y) => uploads.push([x, y, c.width, c.height, c.layers.filter((l) => l.startsWith('fillText')).map((l) => l.split('"')[1])]));

    assert.deepEqual(uploads, [
        [0, 0, 62, 35, ['Elbe']], [70, 0, 62, 35, ['Oste']], [140, 0, 62, 23, ['Eider']], [210, 0, 50, 23, []],
    ]);
});

// What a label paints into a canvas.
function label(look, text, dpr, rect, { looks = LOOKS, font } = {}) {
    const canvas = createCanvas(200, 200, font);
    drawLabel(canvas.getContext('2d'), dpr, 'x', looks, look, text, ...rect);
    return canvas.layers;
}

test('a chip draws its fill, a red border inside the box, and each line centred, the title first', () => {
    // Centred on 10 + 94 / 2; the middle of line 1 at 20 + 4 x 2 + 14.375, line 2 below it.
    assert.deepEqual(label(DANGER, 'Freya\n0.12nm', 2, [10, 20, 94, 74]), [
        `fill ${pill} ${box(10, 20, 94, 74, 8)}`, `stroke ${red} 2px ${box(11, 21, 92, 72, 7)}`,
        `fillText ${white} 700 23px x center middle "Freya" 57,42.375`,
        `fillText ${white} 500 22px x center middle "0.12nm" 57,70.5`,
    ]);
});

test('a border without round corners is a plain box', () => {
    const looks = LOOKS.slice();
    looks[DANGER * LOOK_STRIDE + 8] = 0;
    assert.equal(label(DANGER, '', 1, [0, 0, 20, 10], { looks })[1], `stroke ${red} 1px ${box(0.5, 0.5, 19, 9, 0)}`);
});

test('a name of the map is italic, its halo stroked under the letters and counted in its box', () => {
    const out = new Float64Array(2);
    measureLabel(createCanvas(1, 1).getContext('2d'), 2, 'x', LOOKS, WATER, 'Elbe', out, 0);
    // 4 x 11 = 44 wide + 2 x (1 + 1.5) x 2 = 54; (13.2 + 3) x 2 = 32.4 -> 33.
    assert.deepEqual(Array.from(out), [54, 33]);

    // The line's middle at 1.5 x 2 + 13.2.
    const line = 'italic 400 22px x center middle "Elbe" 27,16.2';
    assert.deepEqual(label(WATER, 'Elbe', 2, [0, 0, 54, 33]).slice(1), [
        `strokeText ${red} 6px round butt ${line}`, `fillText ${white} ${line}`,
    ]);
});

test('a pill has no border and an empty line draws no text', () => {
    assert.deepEqual(label(NAME, '', 1, [0, 0, 48, 21]), [`fill ${pill} ${box(0, 0, 48, 21, 4)}`]);
});

test('rasterizeLabels draws every placement at its box into one canvas as large as the slots reach', () => {
    const placements = Float64Array.of(NAME, 1, 2, 30, 21, DANGER, 1, 24, 60, 37);

    const canvas = rasterizeLabels(createCanvas, 1, 'x', LOOKS, ['Ona', 'Freya\n0.12'], placements, 2);

    assert.deepEqual([canvas.width, canvas.height], [1 + 60 + PADDING, 24 + 37 + PADDING]);
    assert.deepEqual(canvas.layers, [
        ...label(NAME, 'Ona', 1, [1, 2, 30, 21]), ...label(DANGER, 'Freya\n0.12', 1, [1, 24, 60, 37]),
    ]);
    assert.equal(rasterizeLabels(createCanvas, 1, 'x', LOOKS, [], new Float64Array(0), 0), null);
    assert.equal(PLACEMENT_STRIDE, 5);
});

test('spaces collapse as HTML lays them out, in measuring and drawing alike', () => {
    assert.deepEqual(labelLines('Freya\n0.12nm  T -9′ '), ['Freya', '0.12nm T -9′']);
    assert.deepEqual(labelLines('  Ona\t Tern  '), ['Ona Tern']);
    assert.deepEqual(labelLines(''), ['']);
    const ctx = createCanvas(1, 1).getContext('2d');
    const sizeOf = (text) => {
        const out = new Float64Array(2);
        measureLabel(ctx, 1, 'x', LOOKS, DANGER, text, out, 0);
        return Array.from(out);
    };
    assert.deepEqual(sizeOf('Freya\n0.12nm  T -9'), sizeOf('Freya\n0.12nm T -9'));
    assert.ok(label(DANGER, 'Freya\n0.12nm  T -9', 1, [0, 0, 80, 40]).at(-1).includes('"0.12nm T -9"'));
});

test('a line sits on the alphabetic baseline CSS gives it when the font reports its ascent', () => {
    // A 33 px line, ascent 17, descent 5: half the 11 px of leading above.
    assert.equal(baselineY(100, 33, { fontBoundingBoxAscent: 17, fontBoundingBoxDescent: 5 }), 100 + 5.5 + 17);
    assert.equal(baselineY(100, 33, { width: 10 }), null);

    // Line top 2 (padding), 16.5 high: 2 + (16.5 - 13) / 2 + 10.
    assert.equal(label(NAME, 'Ona', 1, [0, 0, 30, 21], { font: { ascent: 10, descent: 3 } })[1],
        `fillText ${white} 400 11px x center "Ona" 15,13.75`);
});

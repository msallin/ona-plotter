// Tests for gl/glMarkSprites.js: what the AtoN and marine POI marks paint in
// the sprite atlas (glAtlas.js rasterizeSprites): each its own shape, colours
// and letter in its own box, a virtual AtoN dashed.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glMarkSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spriteLayers } from './fakeCanvas.mjs';
import {
    circle, isMarkSprite, SHAPE_ATON_NORTH, SHAPE_ATON_EAST, SHAPE_ATON_SOUTH, SHAPE_ATON_WEST, SHAPE_ATON_PORT,
    SHAPE_ATON_STARBOARD, SHAPE_ATON_PORT_B, SHAPE_ATON_STARBOARD_B, SHAPE_ATON_ISOLATED_DANGER, SHAPE_ATON_SAFE_WATER, SHAPE_ATON_SPECIAL, SHAPE_ATON_BASE_STATION,
    SHAPE_ATON_UNKNOWN, SHAPE_POI_FUEL, SHAPE_POI_MARINA, SHAPE_POI_HARBOUR, SHAPE_POI_MOORING, SHAPE_POI_SLIPWAY, SHAPE_POI_PIER,
    SHAPE_POI_CHANDLERY, SHAPE_POI_DRINKING_WATER, SHAPE_POI_PUMP_OUT, VARIANT_VIRTUAL,
} from '../gl/glMarkSprites.js';

// The layers of a mark of `box` px, from the top left corner of its viewBox.
const draw = (shape, box, variant = 0, dpr = 1) =>
    spriteLayers(box + 2, [shape, box, 0, 0, 0, variant], { dpr, corner: box / 2 });

const RED = '#d62828';
const GREEN = '#06a13a';
const YELLOW = '#f4c430';
const BLACK = '#1b1b1b';

// A shape filled in `fill` under its edge.
const edged = (fill, edge, d) => [`fill ${fill} ${d}`, `stroke ${edge} ${d}`];
const aton = (fill, d) => edged(fill, '#000 1.5px', d);
const poi = (fill, d) => edged(fill, '#fff 1.5px', d);
const letter = (text, px, x, y) => `fillText #fff 700 ${px}px sans-serif center "${text}" ${x},${y}`;

test('every AtoN and POI shape is a mark sprite, and nothing else is', () => {
    for (let s = SHAPE_ATON_NORTH; s <= SHAPE_POI_PUMP_OUT; s++) assert.ok(isMarkSprite(s), `shape ${s}`);
    assert.ok(!isMarkSprite(SHAPE_ATON_NORTH - 1));
    assert.ok(!isMarkSprite(SHAPE_POI_PUMP_OUT + 1));
});

test('circle is SVG path data of two half arcs from 3 o\'clock, clockwise, as SVG draws a circle', () => {
    assert.equal(circle(14, 14, 9), 'M23,14 A9,9 0 1 1 5,14 A9,9 0 1 1 23,14 Z');
});

test('the cardinals stack two squares in black and yellow and read their quadrant', () => {
    const cardinal = (top, bottom, text) => [
        ...aton(top, 'M9,3 H19 V13 H9 Z'), ...aton(bottom, 'M9,13 H19 V23 H9 Z'), letter(text, 11, 14, 18),
    ];
    assert.deepEqual(draw(SHAPE_ATON_NORTH, 28), cardinal(BLACK, YELLOW, 'N'));
    assert.deepEqual(draw(SHAPE_ATON_EAST, 28), cardinal(BLACK, BLACK, 'E'));
    assert.deepEqual(draw(SHAPE_ATON_SOUTH, 28), cardinal(YELLOW, BLACK, 'S'));
    assert.deepEqual(draw(SHAPE_ATON_WEST, 28), cardinal(YELLOW, YELLOW, 'W'));
});

test('the lateral marks are a can and a cone, in the colours of their region', () => {
    const can = 'M6,6 H22 V22 H6 Z';
    const cone = 'M14,4 L22,22 L6,22 Z';
    assert.deepEqual(draw(SHAPE_ATON_PORT, 28), aton(RED, can));
    assert.deepEqual(draw(SHAPE_ATON_STARBOARD, 28), aton(GREEN, cone));
    assert.deepEqual(draw(SHAPE_ATON_PORT_B, 28), aton(GREEN, can));
    assert.deepEqual(draw(SHAPE_ATON_STARBOARD_B, 28), aton(RED, cone));
});

test('the other AtoNs are discs, a mast and a diamond in their colours', () => {
    const disc = circle(14, 14, 9);
    assert.deepEqual(draw(SHAPE_ATON_ISOLATED_DANGER, 28),
        [...aton(BLACK, disc), `fill ${RED} M5,11 H23 V17 H5 Z`, letter('!', 11, 14, 18)]);
    assert.deepEqual(draw(SHAPE_ATON_SAFE_WATER, 28), [...aton('#fff', disc), `stroke ${RED} 6px M14,5 L14,23`]);
    assert.deepEqual(draw(SHAPE_ATON_SPECIAL, 28), [...aton(YELLOW, disc), 'stroke #000 2px M9,9 L19,19 M19,9 L9,19']);
    assert.deepEqual(draw(SHAPE_ATON_BASE_STATION, 28),
        [...aton('#3b82f6', 'M6,14 H22 V24 H6 Z'), 'stroke #3b82f6 2px M14,14 L14,4 M10,7 L18,7 M11,4 L17,4']);
    assert.deepEqual(draw(SHAPE_ATON_UNKNOWN, 28), aton('#6b7280', 'M14,5 L23,14 L14,23 L5,14 Z'));
});

test('a virtual AtoN dashes its outline; the marks\' own lines and the base station stay solid', () => {
    const dashed = (shape) => draw(shape, 28, VARIANT_VIRTUAL).filter((layer) => layer.startsWith('stroke'))
        .map((layer) => layer.includes('dash 4,2'));
    for (const shape of [SHAPE_ATON_NORTH, SHAPE_ATON_WEST]) assert.deepEqual(dashed(shape), [true, true]);
    for (const shape of [SHAPE_ATON_PORT, SHAPE_ATON_STARBOARD_B, SHAPE_ATON_ISOLATED_DANGER, SHAPE_ATON_UNKNOWN]) {
        assert.deepEqual(dashed(shape), [true], `shape ${shape}`);
    }
    for (const shape of [SHAPE_ATON_SAFE_WATER, SHAPE_ATON_SPECIAL]) assert.deepEqual(dashed(shape), [true, false]);
    assert.deepEqual(dashed(SHAPE_ATON_BASE_STATION), [false, false]);
});

test('a POI is its category\'s shape and colour with a white edge and its letter', () => {
    const large = circle(14, 14, 11);
    const small = circle(11, 11, 8);
    assert.deepEqual(draw(SHAPE_POI_FUEL, 28), [...poi('#0066cc', large), letter('F', 14, 14, 19)]);
    assert.deepEqual(draw(SHAPE_POI_MARINA, 28), [...poi('#5a3fb8', large), letter('M', 14, 14, 19)]);
    assert.deepEqual(draw(SHAPE_POI_HARBOUR, 28), [...poi('#0a5b8c', large), letter('H', 14, 14, 19)]);
    assert.deepEqual(draw(SHAPE_POI_MOORING, 22), [...poi('#2b8a3e', small), 'stroke #fff 2px M11,3 L11,6']);
    assert.deepEqual(draw(SHAPE_POI_SLIPWAY, 26), [...poi('#8a4f00', 'M13,4 L23,22 L3,22 Z'), letter('S', 9, 13, 20)]);
    assert.deepEqual(draw(SHAPE_POI_PIER, 26), [...poi('#555', 'M4,9 H22 V17 H4 Z'), letter('P', 9, 13, 16)]);
    assert.deepEqual(draw(SHAPE_POI_CHANDLERY, 26), [...poi('#b8417e', circle(13, 13, 10)), letter('C', 11, 13, 17)]);
    assert.deepEqual(draw(SHAPE_POI_DRINKING_WATER, 22), [...poi('#06b6d4', small), letter('W', 11, 11, 15)]);
    assert.deepEqual(draw(SHAPE_POI_PUMP_OUT, 22), [...poi('#777', small), letter('PO', 9, 11, 15)]);
});

test('a mark at another ratio is the same picture, larger', () => {
    assert.deepEqual(draw(SHAPE_ATON_NORTH, 28, 0, 2), draw(SHAPE_ATON_NORTH, 28));
});

// Tests for gl/glAnnotationSprites.js: what the note pin, the hazard region's
// glyph and the search pin paint in the sprite atlas (glAtlas.js
// rasterizeSprites): their geometry, their colours, and shadows that never
// blur a later path.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glAnnotationSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spriteLayers } from './fakeCanvas.mjs';
import { cssRgba } from '../gl/glAtlas.js';
import { circle } from '../gl/glMarkSprites.js';
import {
    isAnnotationSprite, SHAPE_NOTE_PIN, SHAPE_REGION_HAZARD, SHAPE_SEARCH_PIN,
} from '../gl/glAnnotationSprites.js';

const FILL = 0x112233ff;
const STROKE = 0x445566ff;
const [fill, stroke] = [FILL, STROKE].map(cssRgba);

const draw = (shape, box, options) => spriteLayers(box + 18, [shape, box, 0, FILL, STROKE], options);

test('the three annotation shapes are annotation sprites, and nothing else is', () => {
    for (const s of [SHAPE_NOTE_PIN, SHAPE_REGION_HAZARD, SHAPE_SEARCH_PIN]) assert.ok(isAnnotationSprite(s));
    assert.ok(!isAnnotationSprite(SHAPE_NOTE_PIN - 1));
    assert.ok(!isAnnotationSprite(SHAPE_SEARCH_PIN + 1));
});

test('the note pin is a pin with a sheet of paper, its tip at the bottom middle, and only the pin has a shadow', () => {
    // 22 wide, its tip 27 down, in the 28 px box.
    const pin = 'M11,27 C8,22 1.5,17.5 1.5,11 A9.5,9.5 0 0 1 20.5,11 C20.5,17.5 14,22 11,27 Z';
    assert.deepEqual(draw(SHAPE_NOTE_PIN, 28), [
        `fill ${fill} shadow rgba(0,0,0,0.35) 1.5,4 at -11,-14 x1 ${pin}`,
        `stroke ${stroke} 1.4px round round at -11,-14 x1 ${pin}`,
        'fill #ffffff at -11,-14 x1 M7,5.5 H12.5 L15.5,8.5 V16 H7 Z',
        `stroke ${stroke} 1px round round at -11,-14 x1 M12.5,5.5 V8.5 H15.5`,
        `stroke ${stroke} 1.2px round round at -11,-14 x1 M8.8,11 H13.7 M8.8,13.5 H13.7`,
    ]);
});

test('a shadow is given in device px, which a canvas does not scale', () => {
    assert.ok(draw(SHAPE_NOTE_PIN, 28, { dpr: 2 })[0].includes('shadow rgba(0,0,0,0.35) 3,8 at -11,-14 x1 '));
});

test('the hazard glyph is a red disc, whatever colours the slot carries, with a light triangle and mark', () => {
    // The glyph's 16 units are 14 px.
    const glyph = 'at -7,-7 x0.875';
    assert.deepEqual(draw(SHAPE_REGION_HAZARD, 24), [
        `fill rgba(220,38,38,0.92) shadow rgba(0,0,0,0.45) 1,3 ${circle(0, 0, 12)}`,
        `stroke rgba(255,255,255,0.85) 2px ${circle(0, 0, 11)}`,
        `stroke #fff7ed 1.8px round butt ${glyph} M8,1.8 L14.4,13 L1.6,13 Z`,
        `stroke #fff7ed 1.8px round round ${glyph} M8,6 V9.5`,
        `fill #fff7ed ${glyph} ${circle(8, 11.4, 0.95)}`,
    ]);
});

test('the search pin is a dot in a halo in a glow that has faded out within its margin', () => {
    const glow = [[0, 0.25], [0.25, 0.15], [0.5, 0.08], [0.75, 0.03], [1, 0]].map(([at, a]) => `${at} rgba(56,189,248,${a})`);
    assert.deepEqual(draw(SHAPE_SEARCH_PIN, 14), [
        `stroke radial(0,0,7,0,0,15: ${glow.join('; ')}) 8px ${circle(0, 0, 11)}`,
        `stroke rgba(56,189,248,0.18) 4px ${circle(0, 0, 9)}`,
        `fill rgba(56,189,248,0.35) ${circle(0, 0, 7)}`,
        `stroke ${stroke} 2px ${circle(0, 0, 6)}`,
    ]);
});

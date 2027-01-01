// Tests for gl/glCrowsNestSprites.js: every Crow's Nest symbol is the same
// plate with a glyph of its own.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glCrowsNestSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spriteLayers } from './fakeCanvas.mjs';
import { isCrowsNestSprite, SHAPE_CROWS_NEST_MARINA, SHAPE_CROWS_NEST_OTHER } from '../gl/glCrowsNestSprites.js';

const draw = (shape) => spriteLayers(26, [shape, 24], { corner: 12 });

test('every shape draws the plate and a white glyph of its own', () => {
    const glyphs = new Set();
    for (let shape = SHAPE_CROWS_NEST_MARINA; shape <= SHAPE_CROWS_NEST_OTHER; shape++) {
        const [plateFill, plateEdge, ...glyph] = draw(shape);
        assert.match(plateFill, /^fill #475569 /);
        assert.match(plateEdge, /^stroke #fff 1\.5px /);
        assert.ok(glyph.length > 0, `shape ${shape}`);
        for (const layer of glyph) assert.match(layer, /^(fill|stroke) #fff /);
        glyphs.add(glyph.join());
    }
    assert.equal(glyphs.size, SHAPE_CROWS_NEST_OTHER - SHAPE_CROWS_NEST_MARINA + 1);
});

test('the range is the Crow\'s Nest shapes', () => {
    assert.ok(!isCrowsNestSprite(SHAPE_CROWS_NEST_MARINA - 1));
    assert.ok(!isCrowsNestSprite(SHAPE_CROWS_NEST_OTHER + 1));
});

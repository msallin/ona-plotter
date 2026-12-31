// Tests for cssColor.js: a plain colour, a token's value and its fallback.
// Run with: node --test OnaPlotter/wwwroot/js/cssColor.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { resolveColor } from './cssColor.js';

// As getPropertyValue: the value as the sheet wrote it, '' for a token it lacks.
const read = (name) => (name === '--map-own' ? ' #112233 ' : '');

test('a plain colour is itself', () => {
    assert.equal(resolveColor('#a78bfa', read), '#a78bfa');
    assert.equal(resolveColor('rgba(10, 12, 18, 0.88)', read), 'rgba(10, 12, 18, 0.88)');
    // Anything but one token with its fallback is the browser's to work out.
    for (const spec of ['color-mix(in srgb, #fff, var(--map-own, #ec4899))', 'var(--map-own, #ec4899) 1px'])
        assert.equal(resolveColor(spec, read), spec);
});

test('a token has the value of the page, or its fallback where the page has none', () => {
    assert.equal(resolveColor('var(--map-own, #ec4899)', read), '#112233');
    assert.equal(resolveColor('var(--map-wind, #1e3a8a)', read), '#1e3a8a');
    assert.equal(resolveColor('var(--map-wind,#1e3a8a)', read), '#1e3a8a');
    assert.equal(resolveColor('var(--map-wind-halo, rgba(255, 255, 255, 0.85))', read), 'rgba(255, 255, 255, 0.85)');
});

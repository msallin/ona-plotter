// Tests for gl/glEditCursor.js: the class app.css draws the crosshair by
// goes on and off the GL map's element.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glEditCursor.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { setCrosshair } from '../gl/glEditCursor.js';

test('the measuring class goes on and off the GL map', () => {
    const classes = new Set();
    const map = { classList: { toggle: (c, on) => (on ? classes.add(c) : classes.delete(c)) } };
    const page = { querySelector: (sel) => (sel === '[data-ona-map="gl"]' ? map : null) };
    const doc = { getElementById: (id) => (id === 'chart' ? page : null) };
    setCrosshair('chart', true, doc);
    assert.deepEqual([...classes], ['ona-gl-measuring']);
    const css = readFileSync(new URL('../../css/app.css', import.meta.url), 'utf8');
    assert.match(css, /\.ona-gl-map\.ona-gl-measuring \.ona-gl-canvas[^{]*\{\s*cursor: crosshair;/);
    setCrosshair('chart', false, doc);
    assert.equal(classes.size, 0);
});

test('without a GL map it does nothing', () => {
    setCrosshair('chart', true, { getElementById: () => null });
    setCrosshair('chart', true, { getElementById: () => ({ querySelector: () => null }) });
});

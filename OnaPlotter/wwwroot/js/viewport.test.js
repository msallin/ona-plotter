// Tests for the screen probes in platform/viewport.js. Its focus trap is in
// focusTrap.test.js.
// Run with: node --test OnaPlotter/wwwroot/js/viewport.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { isMobile, prefersCollapsedRail, screenProbe } from './platform/viewport.js';

/** A window of `width` x `height` with a finger or a mouse as its pointer. */
function screenOf(width, height, { coarse = false } = {}) {
    globalThis.window = {
        screen: { width, height },
        matchMedia: (query) => {
            const max = /^\(max-width: (\d+)px\)$/.exec(query);
            if (max) return { matches: width <= Number(max[1]) };
            assert.equal(query, '(pointer: coarse)');
            return { matches: coarse };
        },
    };
}

test('a phone held upright is mobile up to 600 px, a landscape one is not', () => {
    for (const [width, expected] of [[390, true], [600, true], [601, false], [844, false]]) {
        screenOf(width, 390);
        assert.equal(isMobile(), expected, `${width} px`);
    }
});

test('the rail starts collapsed below 1024 px', () => {
    for (const [width, expected] of [[768, true], [1023, true], [1024, false]]) {
        screenOf(width, 768);
        assert.equal(prefersCollapsedRail(), expected, `${width} px`);
    }
});

test('the screen probe tells the size and whether the pointer is a finger', () => {
    screenOf(1920, 1080, { coarse: true });
    assert.deepEqual(screenProbe(), { width: 1920, height: 1080, coarsePrimaryPointer: true });
    screenOf(1280, 800);
    assert.deepEqual(screenProbe(), { width: 1280, height: 800, coarsePrimaryPointer: false });
});

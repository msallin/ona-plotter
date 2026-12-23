// Tests for gl/glPageOverlay.js: an alarm banner or the auth chip on top at
// a chart point (canvas px moved into the page by the canvas's box) covers
// it, anything else does not, no map covers nothing; and the buzz where
// the device has one.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glPageOverlay.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { coveredAt, vibrate, COVERING } from '../gl/glPageOverlay.js';

function doc(topAt) {
    const asked = [];
    return {
        asked,
        getElementById: (id) => ({
            querySelector: (sel) => (id === 'mapDiv' && sel === 'canvas'
                ? { getBoundingClientRect: () => ({ left: 10, top: 50 }) }
                : null),
        }),
        elementFromPoint: (x, y) => {
            asked.push([x, y]);
            const match = topAt(x, y);
            return match === undefined ? null : { closest: (s) => (s === COVERING && match ? {} : null) };
        },
    };
}

test('a banner or chip on top at the point covers it, measured in the page', () => {
    const d = doc((x, y) => y < 130);
    assert.equal(coveredAt('mapDiv', 100, 40, d), true);
    assert.equal(coveredAt('mapDiv', 100, 200, d), false);
    assert.deepEqual(d.asked, [[110, 90], [110, 250]]);
});

test('nothing at the point, or no map, covers nothing', () => {
    assert.equal(coveredAt('mapDiv', 1, 1, doc(() => undefined)), false);
    assert.equal(coveredAt('otherDiv', 1, 1, doc(() => true)), false, 'an element without a canvas');
    assert.equal(coveredAt('mapDiv', 1, 1, { getElementById: () => null }), false);
});

test('vibrate buzzes where the device can, and is quiet elsewhere', () => {
    const buzzed = [];
    vibrate(30, { vibrate: (ms) => buzzed.push(ms) });
    vibrate(30, {});
    vibrate(30, undefined);
    assert.deepEqual(buzzed, [30]);
});

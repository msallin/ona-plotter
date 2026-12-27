// The numbers measure-map.mjs works out: of the frames it measured, and how
// far the chart moved. Run via:
//   node --test scripts/__tests__/measure-map.test.mjs

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { movedPx, summarize } from '../measure-map.mjs';

describe('movedPx', () => {
    // At zoom 0 the world is 256 px wide.
    it('counts the pixels east and west', () => {
        assert.equal(movedPx([0, 0, 0], [0, 90]), 64);
        assert.equal(movedPx([0, 0, 1], [0, -90]), 128);
    });

    it('takes the short way across the date line', () => {
        assert.equal(movedPx([0, 135, 0], [0, -135]), 64);
    });

    it('stretches north by the latitude', () => {
        assert.ok(Math.abs(movedPx([60, 0, 0], [61, 0]) - 2 * 256 / 360) < 1e-9);
    });
});

describe('summarize', () => {
    it('tells the median, the p95, the longest and how many were slow', () => {
        const gaps = [...Array.from({ length: 18 }, () => 16), 50, 120];
        assert.deepEqual(summarize(gaps), { frames: 20, median: 16, p95: 50, longest: 120, slow: 1 });
    });

    it('does not count a frame of 50 ms as slow', () => {
        assert.equal(summarize([50, 50.1]).slow, 1);
    });

    it('takes one frame', () => {
        assert.deepEqual(summarize([60]), { frames: 1, median: 60, p95: 60, longest: 60, slow: 1 });
    });

    it('refuses none', () => {
        assert.throws(() => summarize([]), /no frames/);
    });
});

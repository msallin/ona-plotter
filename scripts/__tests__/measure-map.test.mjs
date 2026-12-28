// The numbers measure-map.mjs works out: of the frames it measured, and how
// far the chart moved. Run via:
//   node --test scripts/__tests__/measure-map.test.mjs

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { legs, movedPx, panSeconds, summarize } from '../measure-map.mjs';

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

describe('panSeconds', () => {
    it('takes a positive number', () => {
        assert.equal(panSeconds('2.5'), 2.5);
    });

    for (const value of ['0', '-1', 'Infinity', 'ten', '']) {
        it(`refuses "${value}", which no pan would end after`, () => {
            assert.throws(() => panSeconds(value), /--seconds/);
        });
    }
});

describe('the pan', () => {
    const [pan] = legs(20);
    const camera = (lon, zoom) => [0, lon, zoom, 0];
    // At zoom 1 the world is 512 px wide, at zoom 13 far wider than the pan.
    it('is enough with a quarter of the world where the world is narrow', () => {
        assert.ok(pan.moved([camera(91, 1)], camera(0, 1)));
        assert.ok(!pan.moved([camera(89, 1)], camera(0, 1)));
    });

    it('asks for half its way where there is room for it', () => {
        const perPx = 360 / (256 * 2 ** 13);
        assert.ok(pan.moved([camera(501 * perPx, 13)], camera(0, 13)));
        assert.ok(!pan.moved([camera(499 * perPx, 13)], camera(0, 13)));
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

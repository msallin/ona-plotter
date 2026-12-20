// Tests for aisLayer.js pure helpers.
// Run with: node --test OnaPlotter/wwwroot/js/aisLayer.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import {
    applyTrailUpdate, acceptsUpdate, toneColor, cpaChipCompact, tipDotPartsByColor,
    isCollapsedDot, labelShown,
} from './aisLayer.js';

// applyTrailUpdate replays AisTrailBuffer deltas onto the renderer's
// copy; the C# side pins the same contract in
// AisTrailBufferTests.ConsumeDelta_ReplayedOnRendererCopy_MatchesBuffer.
describe('applyTrailUpdate', () => {
    it('a full trail replaces whatever is held', () => {
        const pts = applyTrailUpdate([[9, 9]], [1, 1, 2, 2], [3, 3], 5);
        assert.deepEqual(pts, [[1, 1], [2, 2]]);
    });

    it('trims from the head, then appends', () => {
        const pts = applyTrailUpdate([[1, 1], [2, 2]], undefined, [3, 3], 1);
        assert.deepEqual(pts, [[2, 2], [3, 3]]);
    });

    it('clamps the trim to what is held (points expired before emission)', () => {
        // Held [p1, p2]; C# trimmed p1..p3 (p3 never sent) and appends p4.
        const pts = applyTrailUpdate([[1, 1], [2, 2]], undefined, [4, 4], 3);
        assert.deepEqual(pts, [[4, 4]]);
    });

    it('append only grows the list in order', () => {
        const pts = applyTrailUpdate([[1, 1]], undefined, [2, 2, 3, 3], 0);
        assert.deepEqual(pts, [[1, 1], [2, 2], [3, 3]]);
    });

    it('trim only shrinks', () => {
        assert.deepEqual(applyTrailUpdate([[1, 1], [2, 2]], undefined, undefined, 1), [[2, 2]]);
    });

    it('updates a delta in place so the polyline array stays the store', () => {
        const held = [[1, 1], [2, 2]];
        const out = applyTrailUpdate(held, undefined, [3, 3], 1);
        assert.equal(out, held);
        assert.deepEqual(held, [[2, 2], [3, 3]]);
    });

    it('drops a trailing odd element of the flat wire array', () => {
        assert.deepEqual(applyTrailUpdate([], [54.0, 11.0, 54.1], undefined, 0), [[54.0, 11.0]]);
    });

    it('builds points with the given factory', () => {
        const pts = applyTrailUpdate([], [1, 2], undefined, 0, (lat, lon) => ({ lat, lon }));
        assert.deepEqual(pts, [{ lat: 1, lon: 2 }]);
    });
});

describe('acceptsUpdate', () => {
    it('always accepts a full snapshot', () => {
        assert.equal(acceptsUpdate(-1, { baseSeq: -1 }), true);
        assert.equal(acceptsUpdate(7, { baseSeq: -1 }), true);
    });

    it('accepts a delta on the held sequence', () => {
        assert.equal(acceptsUpdate(7, { baseSeq: 7 }), true);
    });

    it('refuses a delta on any other base (state lost or skipped)', () => {
        assert.equal(acceptsUpdate(-1, { baseSeq: 7 }), false);
        assert.equal(acceptsUpdate(6, { baseSeq: 7 }), false);
    });
});

describe('toneColor', () => {
    const palette = { buddy: '#b', danger: '#d', radar: '#r' };
    it('maps theme roles to the live palette', () => {
        assert.equal(toneColor('buddy', '#ship', palette), '#b');
        assert.equal(toneColor('danger', '#ship', palette), '#d');
        assert.equal(toneColor('radar', '#ship', palette), '#r');
    });
    it('ship role uses the vessel colour', () => {
        assert.equal(toneColor('ship', '#ship', palette), '#ship');
    });
});

describe('cpaChipCompact', () => {
    it('goes compact under 70 px and back over 90 px', () => {
        assert.equal(cpaChipCompact(69, false), true);
        assert.equal(cpaChipCompact(91, true), false);
    });

    it('holds the previous placement inside the 70-90 px band', () => {
        // A target hovering around 80 px must not flap every push.
        for (const px of [70, 75, 80, 85, 90]) {
            assert.equal(cpaChipCompact(px, true), true, `${px} stays compact`);
            assert.equal(cpaChipCompact(px, false), false, `${px} stays on the line`);
        }
    });

    it('first placement inside the band splits at the midpoint', () => {
        assert.equal(cpaChipCompact(79, null), true);
        assert.equal(cpaChipCompact(81, null), false);
    });

    it('degenerate lengths', () => {
        assert.equal(cpaChipCompact(0, false), true);
        assert.equal(cpaChipCompact(1e6, true), false);
    });
});

describe('tipDotPartsByColor', () => {
    it('collects one two-point part on the tip per vessel of each dirty colour', () => {
        const parts = tipDotPartsByColor([
            { tipColor: '#a', tipEnd: [54, 11] },
            { tipColor: '#b', tipEnd: [55, 12] },
            { tipColor: '#a', tipEnd: [56, 13] },
            { tipColor: null, tipEnd: null },
        ], new Set(['#a']));
        assert.deepEqual([...parts], [['#a', [[[54, 11], [54, 11]], [[56, 13], [56, 13]]]]]);
    });

    it('gives a dirty colour no vessel uses an empty list', () => {
        assert.deepEqual([...tipDotPartsByColor([{ tipColor: '#a', tipEnd: [0, 0] }], ['#z'])], [['#z', []]]);
        assert.deepEqual([...tipDotPartsByColor([], [])], []);
    });
});

describe('isCollapsedDot', () => {
    it('flags a projected part whose points share a pixel', () => {
        // Leaflet rounds projected points, so every tip part collapses.
        assert.equal(isCollapsedDot([{ x: 150, y: 150 }, { x: 150, y: 150 }]), true);
    });

    it('leaves parts with length alone', () => {
        assert.equal(isCollapsedDot([{ x: 150, y: 150 }, { x: 150.01, y: 150 }]), false);
        assert.equal(isCollapsedDot([{ x: 0, y: 0 }, { x: 0, y: 1 }]), false);
    });

    it('only applies to two-point parts', () => {
        assert.equal(isCollapsedDot([{ x: 1, y: 1 }]), false);
        assert.equal(isCollapsedDot([{ x: 1, y: 1 }, { x: 1, y: 1 }, { x: 1, y: 1 }]), false);
        assert.equal(isCollapsedDot([]), false);
    });
});

// labelShown applies the chart's declutter to the label mode C# sent
// (AisVesselPresentation.Label): a distress beacon's 'always' label
// stays through every gate, an ordinary target's 'declutter' one
// yields to each.
describe('labelShown', () => {
    const clear = { harborMode: false, labelsVisible: true, zoom: 12 };
    const gates = {
        'harbour mode': { ...clear, harborMode: true },
        'labels off': { ...clear, labelsVisible: false },
        'zoom 11': { ...clear, zoom: 11 },
    };

    it('shows both with no gate closed', () => {
        assert.equal(labelShown('always', clear), true);
        assert.equal(labelShown('declutter', clear), true);
    });

    for (const [gate, state] of Object.entries(gates)) {
        it(`${gate} keeps a beacon's label`, () => {
            assert.equal(labelShown('always', state), true);
        });

        it(`${gate} hides an ordinary vessel's label`, () => {
            assert.equal(labelShown('declutter', state), false);
        });
    }

    it('keeps a beacon labelled with every gate closed', () => {
        // Moored in harbour mode, labels off, zoomed out to the bay:
        // the SART drifting past is still named.
        assert.equal(labelShown('always', { harborMode: true, labelsVisible: false, zoom: 9 }), true);
    });

    it('never shows a hidden label', () => {
        assert.equal(labelShown(undefined, clear), false);
    });
});


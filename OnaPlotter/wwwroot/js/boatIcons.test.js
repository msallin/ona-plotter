// Tests for boatIcons.js SVG templates.
// Run with: node --test OnaPlotter/wwwroot/js/boatIcons.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { makeBoatSvg, makeOwnNoHeadingSvg, makeRadarSvg, shipTypeGlyph } from './boatIcons.js';

describe('vessel SVGs', () => {
    it('carry no CSS filter (contrast comes from an in-SVG halo)', () => {
        for (const svg of [makeBoatSvg('#f00', 30, true), makeBoatSvg('#0f0', 28, false, 'sail'),
                           makeRadarSvg('#00f', 26), makeOwnNoHeadingSvg('#f0f', 30)]) {
            assert.ok(!svg.includes('filter'), svg);
            assert.ok(!svg.includes('style='), svg);
        }
    });

    it('draw the halo before (under) the coloured shape', () => {
        const svg = makeBoatSvg('#e76f51', 28, false);
        const halo = svg.indexOf('rgba(0,0,0,0.4)');
        const fill = svg.indexOf('fill="#e76f51"');
        assert.ok(halo > 0 && fill > halo);
    });

    it('size the viewBox around the centre so rotation pivots on the boat', () => {
        assert.ok(makeBoatSvg('#fff', 30, true).startsWith(
            '<svg width="30" height="30" viewBox="-15 -15 30 30">'));
    });

    it('add the ship-type glyph only for known categories', () => {
        assert.equal(shipTypeGlyph(undefined), '');
        assert.equal(shipTypeGlyph('unknown'), '');
        for (const c of ['sail', 'fish', 'commercial', 'service']) {
            assert.ok(makeBoatSvg('#fff', 28, false, c).includes(shipTypeGlyph(c)));
            assert.notEqual(shipTypeGlyph(c), '');
        }
    });
});

describe('own boat without a true direction', () => {
    it('is a ring with no bow, in the own colour over the halo', () => {
        const svg = makeOwnNoHeadingSvg('#ec4899', 30);
        assert.ok(svg.startsWith('<svg width="30" height="30" viewBox="-15 -15 30 30">'));
        assert.ok(!svg.includes('<polygon'), 'no chevron to read a heading from');
        const halo = svg.indexOf('rgba(0,0,0,0.4)');
        const ring = svg.indexOf('stroke="#ec4899"');
        assert.ok(halo > 0 && ring > halo);
    });

    it('defaults to the own-boat size', () => {
        assert.ok(makeOwnNoHeadingSvg('#fff').startsWith('<svg width="30" height="30"'));
    });
});

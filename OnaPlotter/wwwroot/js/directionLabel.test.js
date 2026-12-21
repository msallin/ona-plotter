// Tests for directionLabel.js, the JS end of C#'s Directions: labels for
// bearings the chart measures itself (measure tool, MOB line).
// Run with: node --test OnaPlotter/wwwroot/js/directionLabel.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { directionText, setShownReference, wholeDegrees } from './directionLabel.js';
import { segmentLabel } from './measureLayer.js';

const TRUE = { suffix: 'T', offsetDeg: 0 };
const MAG_12E = { suffix: 'M', offsetDeg: -12 };

describe('wholeDegrees', () => {
    it('wraps, then rounds half up, then % 360, like C# Directions.Text', () => {
        // The probe values pinned on the C# side (DirectionsTests).
        assert.equal(wholeDegrees(359.6), 0);
        assert.equal(wholeDegrees(359.4), 359);
        assert.equal(wholeDegrees(359.5), 0);
        assert.equal(wholeDegrees(89.5), 90);
        assert.equal(wholeDegrees(-0.4), 0);
        assert.equal(wholeDegrees(-0.5), 0);
        assert.equal(wholeDegrees(-0.6), 359);
        assert.equal(wholeDegrees(-90), 270);
        assert.equal(wholeDegrees(450), 90);
        assert.equal(wholeDegrees(-360), 0);
        assert.ok(!Object.is(wholeDegrees(-0.2), -0), 'no "-0"');
    });
});

describe('directionText', () => {
    it('labels a true bearing T', () => {
        assert.equal(directionText(95.4, TRUE), '95°T');
    });

    it('applies the magnetic offset C# resolved and says M', () => {
        // 95.4 deg true, 12 deg east variation: 83.4 deg magnetic.
        assert.equal(directionText(95.4, MAG_12E), '83°M');
        // Across north: 5 deg true is 353 deg magnetic.
        assert.equal(directionText(5, MAG_12E), '353°M');
    });

    it('dashes a missing bearing', () => {
        assert.equal(directionText(NaN, TRUE), '--°');
        assert.equal(directionText(undefined, MAG_12E), '--°');
    });
});

describe('setShownReference', () => {
    it('starts true, takes a frame reference and reports changes only', () => {
        assert.equal(directionText(95), '95°T');
        assert.equal(setShownReference(MAG_12E), true);
        assert.equal(directionText(95), '83°M');
        assert.equal(setShownReference({ ...MAG_12E }), false);
        assert.equal(setShownReference(TRUE), true);
        assert.equal(directionText(95), '95°T');
    });

    it('ignores a missing or malformed reference', () => {
        setShownReference(TRUE);
        assert.equal(setShownReference(undefined), false);
        assert.equal(setShownReference({ suffix: 'X', offsetDeg: 0 }), false);
        assert.equal(setShownReference({ suffix: 'M', offsetDeg: NaN }), false);
        assert.equal(directionText(95), '95°T');
    });
});

describe('measure segment label', () => {
    it('prints the bearing through directionText', () => {
        setShownReference(MAG_12E);
        assert.ok(segmentLabel(95.4, 1852, 3704).startsWith('83°M / '));
        setShownReference(TRUE);
        assert.ok(segmentLabel(95.4, 1852, 3704).startsWith('95°T / '));
    });
});

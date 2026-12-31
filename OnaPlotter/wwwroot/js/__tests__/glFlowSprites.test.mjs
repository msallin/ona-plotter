// Tests for gl/glFlowSprites.js: the wind barbs and current arrows, rasterised
// into the sprite atlas (glAtlas.js rasterizeSprites). The
// feathers of a barb add up to the speed, and every one stays inside its box.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glFlowSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spriteLayers } from './fakeCanvas.mjs';
import { cssRgba } from '../gl/glAtlas.js';
import { circle } from '../gl/glMarkSprites.js';
import { isFlowSprite, SHAPE_CURRENT_ARROW, SHAPE_CURRENT_SLACK, SHAPE_WIND_BARB_0, STAFF_FOOT, windBarbPaths } from '../gl/glFlowSprites.js';

const BOX = 40;
const INK = 0x112233ff;
const HALO = 0x445566ff;

// The feathers of a barb as [up the staff, how far out], and its pennants.
// "M0,-13 l11,-4.5" -> [-13, 11].
function parts(fives) {
    const { pennants, lines } = windBarbPaths(fives);
    return {
        pennants: [...pennants.matchAll(/M0,(\S+) /g)].map((m) => Number(m[1])),
        feathers: [...lines.matchAll(/M0,(\S+) l([\d.]+),/g)].map((m) => [Number(m[1]), Number(m[2])]),
    };
}

test('the feathers and pennants of each barb add up to its speed', () => {
    for (let fives = 1; fives <= 20; fives++) {
        const { pennants, feathers } = parts(fives);
        const knots = pennants.length * 50 + feathers.reduce((sum, [, out]) => sum + (out === 11 ? 10 : 5), 0);
        assert.equal(knots, fives * 5);
        assert.ok(feathers.filter(([, out]) => out !== 11).length <= 1, 'one half feather at most');
    }
});

test('a lone half feather sits below the top of the staff, a whole one on it', () => {
    const [five] = parts(1).feathers;
    const [ten] = parts(2).feathers;
    assert.ok(five[0] > ten[0]);
    assert.ok(windBarbPaths(2).lines.startsWith(`M0,${STAFF_FOOT} V${ten[0]} `));
    assert.ok(windBarbPaths(2).lines.endsWith('l11,-4.5'));
});

test('no feather leaves the box or reaches the foot', () => {
    for (let fives = 1; fives <= 20; fives++) {
        const { pennants, feathers } = parts(fives);
        for (const y of [...pennants, ...feathers.map(([at]) => at - 4.5)]) assert.ok(y >= -BOX / 2 + 2, `${fives * 5} kn`);
        for (const y of [...pennants.map((at) => at + 7), ...feathers.map(([at]) => at)]) {
            assert.ok(y < STAFF_FOOT, `${fives * 5} kn`);
        }
    }
});

const draw = (shape, options) => spriteLayers(BOX + 2, [shape, BOX, 0, INK, HALO], options);
const [ink, halo] = [INK, HALO].map(cssRgba);

test('a barb is drawn in its ink over the halo of the whole, its pennants filled, and a calm is a ring', () => {
    const ring = circle(0, 0, 5);
    assert.deepEqual(draw(SHAPE_WIND_BARB_0), [
        `stroke ${halo} 4.2px round round ${ring}`, `stroke ${ink} 1.7px round round ${ring}`,
    ]);
    // 65 kn: the feathers start clear of the pennant.
    const staff = 'M0,18 V-13 M0,-2.5 l11,-4.5 M0,2 l5.5,-2.25';
    const pennant = ' M0,-13 L11,-13 L0,-7 Z';
    assert.deepEqual(draw(SHAPE_WIND_BARB_0 + 13, { dpr: 2 }), [
        `stroke ${halo} 4.2px round round ${staff}${pennant}`, `fill ${ink} ${pennant}`, `stroke ${ink} 1.7px round round ${staff}`,
    ]);
});

test('a current is filled over its halo: an arrow with its tip up, a dot when it stands', () => {
    const arrow = 'M0,-15 L7,-3.5 L2.4,-5.5 V14.5 H-2.4 V-5.5 L-7,-3.5 Z';
    assert.deepEqual(draw(SHAPE_CURRENT_ARROW), [`stroke ${halo} 3.4px round round ${arrow}`, `fill ${ink} ${arrow}`]);
    const dot = circle(0, 0, 2.2);
    assert.deepEqual(draw(SHAPE_CURRENT_SLACK), [`stroke ${halo} 3.4px round round ${dot}`, `fill ${ink} ${dot}`]);
});

test('the flows are the shapes from calm to standing water, and nothing else is', () => {
    assert.ok(isFlowSprite(SHAPE_WIND_BARB_0) && isFlowSprite(SHAPE_CURRENT_SLACK));
    assert.ok(!isFlowSprite(SHAPE_WIND_BARB_0 - 1) && !isFlowSprite(SHAPE_CURRENT_SLACK + 1));
});

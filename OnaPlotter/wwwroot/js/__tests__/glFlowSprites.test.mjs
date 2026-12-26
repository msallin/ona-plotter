// Tests for gl/glFlowSprites.js: the wind barbs and current arrows, rasterised
// into the sprite atlas (glAtlas.js rasterizeSprites) on a fake 2D canvas. The
// feathers of a barb add up to the speed, and every one stays inside its box.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glFlowSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { rasterizeSprites } from '../gl/glAtlas.js';
import { isFlowSprite, SHAPE_CURRENT_ARROW, SHAPE_CURRENT_SLACK, SHAPE_WIND_BARB_0, SHAPE_WIND_BARB_100, STAFF_FOOT, windBarbPaths } from '../gl/glFlowSprites.js';

globalThis.Path2D = class { constructor(d) { this.d = d; } };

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

// What one sprite paints, in order: fill or stroke, its colour and its data.
function painted(shape) {
    const out = [];
    const ctx = new Proxy({}, {
        get(target, prop) {
            if (prop in target) return target[prop];
            return (path) => { if (prop === 'fill' || prop === 'stroke') out.push([prop, target[prop + 'Style'], path.d]); };
        },
    });
    rasterizeSprites((width, height) => ({ width, height, getContext: () => ctx }), 64, 64, 1,
        Float64Array.of(shape, BOX, 0, INK, HALO, 0, 0, 0, 0, 0), Float64Array.of(1, 1, BOX + 2, BOX + 2));
    return out;
}

test('the ink goes over the halo, and a pennant is filled', () => {
    const calm = painted(SHAPE_WIND_BARB_0);
    assert.deepEqual(calm.map(([op]) => op), ['stroke', 'stroke']);
    assert.notEqual(calm[0][1], calm[1][1]);

    const storm = painted(SHAPE_WIND_BARB_100);
    assert.deepEqual(storm.map(([op]) => op), ['stroke', 'fill', 'stroke']);
    assert.equal(storm[1][1], storm[2][1]);
    assert.equal(storm[1][1], calm[1][1]);
});

test('a current is filled over its halo: an arrow with its tip up, a dot when it stands', () => {
    const arrow = painted(SHAPE_CURRENT_ARROW);
    assert.deepEqual(arrow.map(([op]) => op), ['stroke', 'fill']);
    assert.notEqual(arrow[0][1], arrow[1][1]);
    assert.ok(arrow[1][2].startsWith('M0,-15 '));

    const slack = painted(SHAPE_CURRENT_SLACK);
    assert.deepEqual(slack.map(([op, colour]) => [op, colour]), arrow.map(([op, colour]) => [op, colour]));
    assert.notEqual(slack[1][2], arrow[1][2]);
});

test('the flows are the shapes from calm to standing water, and nothing else is', () => {
    assert.ok(isFlowSprite(SHAPE_WIND_BARB_0) && isFlowSprite(SHAPE_CURRENT_SLACK));
    assert.ok(!isFlowSprite(SHAPE_WIND_BARB_0 - 1) && !isFlowSprite(SHAPE_CURRENT_SLACK + 1));
});

// The box a HUD element takes, for the popups and the fallback plot.
//   node --test OnaPlotter/wwwroot/js/hudBoxes.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readHudBox } from './hudBoxes.js';

/** An element from left, top, right and bottom, with the cards in it. */
const element = ([left, top, right, bottom], children = []) => ({
    children: children.map((box) => element(box)),
    getBoundingClientRect: () => ({ left, top, right, bottom, width: right - left, height: bottom - top }),
});

const boxOf = (el) => {
    const out = [0, 0, 0, 0];
    return readHudBox(el, out) ? out : null;
};

test('an element with a width of its own takes that box', () => {
    assert.deepEqual(boxOf(element([10, 20, 110, 60], [[0, 0, 500, 500]])), [10, 20, 110, 60]);
    assert.equal(boxOf(element([10, 20, 110, 20])), null, 'without a height it shows nothing');
});

test('a stack takes the box round its cards, those that are not shown left out', () => {
    const stack = element([300, 0, 300, 400], [
        [0, 0, 0, 0], [200, 50, 280, 90], [150, 100, 290, 140], [220, 30, 260, 45], [5, 5, 500, 5], [6, 6, 6, 500],
    ]);
    assert.deepEqual(boxOf(stack), [150, 30, 290, 140]);
    assert.equal(boxOf(element([300, 0, 300, 400], [[5, 5, 5, 5]])), null);
    assert.equal(boxOf(element([300, 0, 300, 400])), null);
});

// Tests for benchTouch.js (synthetic fingers for the input probe).
// Run with: node --test OnaPlotter/wwwroot/js/benchTouch.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { touchFactoryFor, createGestureDispatcher } from './benchTouch.js';

// A window with the standard Touch / TouchEvent constructors.
function standardWindow() {
    class Touch { constructor(init) { Object.assign(this, init); } }
    class TouchEvent { constructor(type, init) { this.type = type; Object.assign(this, init); } }
    return { Touch, TouchEvent, scrollX: 0, scrollY: 0 };
}

// A recording target and a pointer-event factory that tags its records.
function target() {
    const events = [];
    return { events, dispatchEvent(e) { events.push(e); return true; } };
}
const pointer = (r) => ({ kind: 'pointer', type: r.type, id: r.pointerId, x: r.x });

const ids = (list) => list.map((t) => t.identifier);

describe('touchFactoryFor', () => {
    it('prefers the standard constructors', () => {
        const f = touchFactoryFor(standardWindow(), { body: {} });
        assert.equal(f.kind, 'standard');
        const t = f.touch('el', 3, 10, 20);
        assert.deepEqual([t.identifier, t.target, t.clientX, t.clientY], [3, 'el', 10, 20]);
        const e = f.event('touchmove', [t], [t]);
        assert.equal(e.type, 'touchmove');
        assert.equal(e.bubbles, true);
        assert.equal(e.cancelable, true);
        assert.deepEqual([ids(e.touches), ids(e.targetTouches), ids(e.changedTouches)], [[3], [3], [3]]);
    });

    it('falls back to the legacy WebKit factories when Touch cannot be constructed', () => {
        const win = { Touch() { throw new TypeError('Illegal constructor'); }, TouchEvent() {}, scrollX: 0, scrollY: 100 };
        const inits = [];
        const doc = {
            body: {},
            createTouch: (view, tgt, id, pageX, pageY, screenX, screenY) => ({
                identifier: id, target: tgt, pageX, pageY, screenX, screenY, clientX: screenX, clientY: screenY,
            }),
            createTouchList: (...touches) => touches,
            createEvent: () => ({ initTouchEvent: (...args) => inits.push(args) }),
        };
        const f = touchFactoryFor(win, doc);
        assert.equal(f.kind, 'legacy');
        const t = f.touch('el', 1, 10, 20);
        assert.equal(t.pageY, 120, 'page coordinates include the scroll');
        f.event('touchstart', [t], [t]);
        const [type, bubbles, cancelable, view, , , , clientX, clientY, , , , , touches, , changed] = inits[0];
        assert.deepEqual([type, bubbles, cancelable, view, clientX, clientY], ['touchstart', true, true, win, 10, 20]);
        assert.deepEqual([ids(touches), ids(changed)], [[1], [1]]);
    });

    it('is null without touch events', () => {
        assert.equal(touchFactoryFor({}, { body: {} }), null);
    });
});

describe('createGestureDispatcher', () => {
    it('sends each step as a pointer event, then the matching touch event', () => {
        const el = target();
        const dispatch = createGestureDispatcher(el, pointer, touchFactoryFor(standardWindow(), { body: {} }));
        dispatch({ type: 'pointerdown', pointerId: 1, x: 0, y: 0 });
        dispatch({ type: 'pointermove', pointerId: 1, x: 40, y: 0 });
        dispatch({ type: 'pointerup', pointerId: 1, x: 40, y: 0 });
        assert.deepEqual(el.events.map((e) => e.kind === 'pointer' ? e.type : e.type),
            ['pointerdown', 'touchstart', 'pointermove', 'touchmove', 'pointerup', 'touchend']);
        const end = el.events[5];
        assert.deepEqual([ids(end.touches), ids(end.changedTouches)], [[], [1]]);
        assert.equal(end.changedTouches[0].clientX, 40);
    });

    it('a pinch reads as two fingers down to a touch engine', () => {
        const el = target();
        const dispatch = createGestureDispatcher(el, pointer, touchFactoryFor(standardWindow(), { body: {} }));
        dispatch({ type: 'pointerdown', pointerId: 1, x: -60, y: 0 });
        dispatch({ type: 'pointerdown', pointerId: 2, x: 60, y: 0 });
        dispatch({ type: 'pointermove', pointerId: 1, x: -100, y: 0 });
        dispatch({ type: 'pointermove', pointerId: 2, x: 100, y: 0 });
        dispatch({ type: 'pointerup', pointerId: 1, x: -100, y: 0 });
        const touch = el.events.filter((e) => e.kind !== 'pointer');
        assert.deepEqual(touch.map((e) => [e.type, ids(e.touches), ids(e.changedTouches)]), [
            ['touchstart', [1], [1]],
            ['touchstart', [1, 2], [2]],
            ['touchmove', [1, 2], [1]],
            ['touchmove', [1, 2], [2]],
            ['touchend', [2], [1]],
        ]);
        // Each touch list carries the fingers where they are now.
        assert.deepEqual(touch[3].touches.map((t) => t.clientX), [-100, 100]);
    });

    it('without touch events sends pointer events only', () => {
        const el = target();
        const dispatch = createGestureDispatcher(el, pointer, null);
        dispatch({ type: 'pointerdown', pointerId: 1, x: 0, y: 0 });
        assert.deepEqual(el.events.map((e) => e.kind), ['pointer']);
    });

    it('refuses a record it has no touch event for', () => {
        const dispatch = createGestureDispatcher(target(), pointer, touchFactoryFor(standardWindow(), { body: {} }));
        assert.throws(() => dispatch({ type: 'pointercancel', pointerId: 1, x: 0, y: 0 }), /no touch event/);
    });
});

// Synthetic finger input for the bench's input-to-photon probe
// (bench.js measureInputToPhoton).
//
// A real finger on a touch screen produces BOTH a pointer event and a
// touch event for each step (pointerdown + touchstart, ...), and each
// map engine listens to the family it was written for: Engine A's
// glInput.js reads pointer events; Leaflet 1.9 reads touch events
// wherever the browser has them (its touchNative: 'ontouchstart' in
// window or window.TouchEvent, which covers the iPad and desktop
// Chromium) and pointer events only where it has none. A synthetic
// event is one family only, so the probe dispatches both, the way the
// browser would: each engine sees a finger, and none sees it twice.
//
// Touch events need constructed Touch objects. The standard
// constructors (Chromium, Firefox, recent WebKit) are tried first, then
// the legacy WebKit factories (document.createTouch /
// createTouchList / initTouchEvent) older iOS Safari has instead. Where
// neither works only pointer events are sent, and a touch-only engine
// reads as all timeouts (inputToPhoton p95Failed), which the bake-off
// README calls out.

// Pointer types of the gesture records (bench.js gestureEvents) and the
// touch event each one becomes.
const TOUCH_TYPE = Object.freeze({
    pointerdown: 'touchstart',
    pointermove: 'touchmove',
    pointerup: 'touchend',
});

// Touch factory for this browser: { kind, touch(target, id, x, y),
// event(type, touches, changed) }, or null without touch events.
// `kind` is 'standard' or 'legacy' (recorded so a run says how its
// fingers were made).
export function touchFactoryFor(win, doc) {
    if (typeof win.Touch === 'function' && typeof win.TouchEvent === 'function') {
        try {
            new win.Touch({ identifier: 0, target: doc.body, clientX: 0, clientY: 0 });
            return {
                kind: 'standard',
                touch: (target, id, x, y) => new win.Touch({
                    identifier: id, target, clientX: x, clientY: y,
                    pageX: x + win.scrollX, pageY: y + win.scrollY, screenX: x, screenY: y,
                    radiusX: 10, radiusY: 10, force: 0.5,
                }),
                event: (type, touches, changed) => new win.TouchEvent(type, {
                    bubbles: true, cancelable: true, composed: true,
                    touches, targetTouches: touches, changedTouches: changed,
                }),
            };
        } catch {
            // A TouchEvent without a usable Touch constructor (older
            // WebKit): fall through to the legacy factories.
        }
    }
    if (typeof doc.createTouch === 'function' && typeof doc.createTouchList === 'function') {
        return {
            kind: 'legacy',
            touch: (target, id, x, y) => doc.createTouch(win, target, id, x + win.scrollX, y + win.scrollY, x, y),
            event: (type, touches, changed) => {
                const e = doc.createEvent('TouchEvent');
                const first = changed[0];
                e.initTouchEvent(type, true, true, win, 0,
                    first.screenX, first.screenY, first.clientX, first.clientY,
                    false, false, false, false,
                    doc.createTouchList(...touches), doc.createTouchList(...touches),
                    doc.createTouchList(...changed), 1, 0);
                return e;
            },
        };
    }
    return null;
}

// Dispatcher for bench.js gesture records ({ type, pointerId, x, y })
// onto `target`: a pointer event from makePointerEvent(record), then the
// matching touch event when `touches` (a touchFactoryFor result) is
// given. The touch lists follow the browser's rules: `touches` holds
// every finger still down after the step, `changedTouches` the one that
// changed, so a two-finger pinch reads as two fingers to Leaflet's
// TouchZoom.
// Example: pointerdown #1, pointerdown #2 -> touchstart [1] then
// touchstart [1, 2]; pointerup #1 -> touchend with touches [2],
// changedTouches [1].
export function createGestureDispatcher(target, makePointerEvent, touches = null) {
    // pointerId -> [x, y] of the fingers down, in the order they landed.
    const down = new Map();

    function fingersDown() {
        const list = [];
        for (const [id, p] of down) list.push(touches.touch(target, id, p[0], p[1]));
        return list;
    }

    return function dispatch(record) {
        target.dispatchEvent(makePointerEvent(record));
        if (touches === null) return;
        const type = TOUCH_TYPE[record.type];
        if (type === undefined) throw new Error(`bench: no touch event for ${record.type}`);
        const changed = [touches.touch(target, record.pointerId, record.x, record.y)];
        if (record.type === 'pointerup') down.delete(record.pointerId);
        else down.set(record.pointerId, [record.x, record.y]);
        target.dispatchEvent(touches.event(type, fingersDown(), changed));
    };
}

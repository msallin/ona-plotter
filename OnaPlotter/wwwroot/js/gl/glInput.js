// Engine A's input capture (plan 2.3, Appendix D 2): every pointer and
// wheel event on the canvas goes to C# as one 9-field record
// [type, pointerId, x, y, dx, dy, t, buttons, pointerKind] (C#'s
// PointerBatch) the moment it happens; C# batches them and feeds the
// gestures before its tick, so the order Process-then-Tick holds whatever
// the event timing. JS recognises nothing.
//
//   - touch-action: none on the canvas, setPointerCapture on every
//     pointerdown (a capture the browser refuses, as for the bench's
//     synthetic pointers, is no reason to drop the press);
//   - pointerdown also starts the animation frame loop at once;
//   - lostpointercapture sends Cancel for its pointer; window blur, the
//     page turning hidden and a press on an alarm banner cancel every
//     pointer (CancelAll);
//   - the wheel's dy is -getWheelDelta(e) with Leaflet 1.9.4's scaling.
//
// Positions are canvas CSS px: clientX/Y minus the canvas's page box,
// which is read on a press, when the pointer enters, and after a resize
// or a scroll marked it stale, never per move (offsetX/Y would be relative
// to whichever element the event targets and may force a layout).
//
// Per event nothing is allocated: listeners are created once, the last
// positions live in a fixed table.

export const TYPE_DOWN = 0;
export const TYPE_MOVE = 1;
export const TYPE_UP = 2;
export const TYPE_CANCEL = 3;
export const TYPE_WHEEL = 4;

export const KIND_MOUSE = 0;
export const KIND_TOUCH = 1;
export const KIND_PEN = 2;

export function pointerKind(pointerType) {
    return pointerType === 'touch' ? KIND_TOUCH : pointerType === 'pen' ? KIND_PEN : KIND_MOUSE;
}

/**
 * Leaflet 1.9.4's wheelPxFactor (DomEvent.js) from navigator.platform and
 * the user agent: Chrome on Linux reports wheel pixels scaled by the
 * device ratio, macOS by three times it, everything else by twice it.
 * Example: ('MacIntel', Safari UA, 2) -> 6; ('Linux x86_64', Chrome UA, 2) -> 2.
 */
export function wheelPxFactor(platform, userAgent, dpr) {
    const p = String(platform ?? '');
    const chrome = String(userAgent ?? '').toLowerCase().includes('chrome');
    if (p.startsWith('Linux') && chrome) return dpr;
    if (p.startsWith('Mac')) return 3 * dpr;
    return dpr > 0 ? 2 * dpr : 1;
}

/**
 * Leaflet's getWheelDelta for the modern deltaMode events: pixels divided
 * by the px factor, lines x 20, pages x 60, horizontal-only events 0.
 * Positive scrolls up (zooms in).
 */
export function wheelDelta(e, pxFactor) {
    if (e.deltaY && e.deltaMode === 0) return -e.deltaY / pxFactor;
    if (e.deltaY && e.deltaMode === 1) return -e.deltaY * 20;
    if (e.deltaY && e.deltaMode === 2) return -e.deltaY * 60;
    return 0;
}

// Last position per pointer, for dx / dy.
const SLOTS = 8;

/**
 * Attaches capture to `canvas`. `sink` is
 * { pointer(type, id, x, y, dx, dy, t, buttons, kind), leave(t), cancelAll(t), startFrame() }.
 * `env` gives { window, document, now(), userAgent, platform, devicePixelRatio() }.
 * Returns { detach(), updateRatio(), invalidateRect(), lastX, lastY }.
 */
export function attachInput(canvas, sink, env) {
    const ids = new Float64Array(SLOTS).fill(NaN);
    const xs = new Float64Array(SLOTS);
    const ys = new Float64Array(SLOTS);
    const state = { lastX: 0, lastY: 0 };
    let pxFactor = wheelPxFactor(env.platform, env.userAgent, env.devicePixelRatio());
    let left = 0;
    let top = 0;
    let rectStale = true;

    function readRect() {
        const r = canvas.getBoundingClientRect();
        left = r.left;
        top = r.top;
        rectStale = false;
    }

    function slot(id) {
        let free = -1;
        for (let i = 0; i < SLOTS; i++) {
            if (ids[i] === id) return i;
            if (free < 0 && Number.isNaN(ids[i])) free = i;
        }
        if (free < 0) free = 0;
        ids[free] = id;
        xs[free] = NaN;
        return free;
    }

    function send(type, e, buttons = e.buttons) {
        if (rectStale) readRect();
        const x = e.clientX - left;
        const y = e.clientY - top;
        const i = slot(e.pointerId);
        const dx = Number.isNaN(xs[i]) ? 0 : x - xs[i];
        const dy = Number.isNaN(xs[i]) ? 0 : y - ys[i];
        xs[i] = x;
        ys[i] = y;
        if (type === TYPE_UP || type === TYPE_CANCEL) ids[i] = NaN;
        state.lastX = x;
        state.lastY = y;
        sink.pointer(type, e.pointerId, x, y, dx, dy, e.timeStamp, buttons, pointerKind(e.pointerType));
    }

    // macOS's Ctrl+click is its right-click (a trackpad without one):
    // the press goes as the secondary button, as the browser's own
    // contextmenu does. Its moves and lift then belong to no tracked
    // pointer.
    const macCtrlClick = String(env.platform ?? '').startsWith('Mac');
    const onDown = (e) => {
        try {
            canvas.setPointerCapture(e.pointerId);
        } catch {
            // NotFoundError for a pointer the browser does not know (the
            // bench's synthetic fingers): the press goes on uncaptured.
        }
        if (e.pointerType === 'mouse') canvas.classList.add('ona-gl-dragging');
        readRect();
        send(TYPE_DOWN, e, macCtrlClick && e.ctrlKey && e.pointerType === 'mouse' && e.buttons === 1 ? 2 : e.buttons);
        sink.startFrame();
    };
    const onMove = (e) => send(TYPE_MOVE, e);
    const onUp = (e) => {
        canvas.classList.remove('ona-gl-dragging');
        send(TYPE_UP, e);
    };
    const onCancel = (e) => send(TYPE_CANCEL, e);
    // Fires after an up too (capture ends with it); the gestures ignore
    // a cancel for a pointer that is already up.
    const onLostCapture = (e) => {
        canvas.classList.remove('ona-gl-dragging');
        send(TYPE_CANCEL, e);
    };
    const onEnter = () => { rectStale = true; };
    const onLeave = (e) => {
        if (e.pointerType === 'mouse') sink.leave(e.timeStamp);
    };
    const onWheel = (e) => {
        e.preventDefault();
        if (rectStale) readRect();
        sink.pointer(TYPE_WHEEL, 0, e.clientX - left, e.clientY - top, 0, -wheelDelta(e, pxFactor), e.timeStamp, 0, KIND_MOUSE);
    };
    const onTouchMove = (e) => e.preventDefault();
    const onContextMenu = (e) => e.preventDefault();
    const onBlur = () => sink.cancelAll(env.now());
    const onVisibility = () => {
        if (env.document.visibilityState === 'hidden') sink.cancelAll(env.now());
    };
    const onScroll = () => { rectStale = true; };
    // A press on an alarm banner cancels every pointer, so a long-press
    // armed on the chart before the banner appeared over the finger does
    // not open the context menu a beat after the helm dismisses the alarm
    // (leafletInterop.js cancels its long-press the same way).
    const onDocumentPointerDown = (e) => {
        if (e.target?.closest?.('.alarm-banner-stack')) sink.cancelAll(e.timeStamp);
    };

    canvas.style.touchAction = 'none';
    canvas.addEventListener('pointerdown', onDown);
    canvas.addEventListener('pointermove', onMove);
    canvas.addEventListener('pointerup', onUp);
    canvas.addEventListener('pointercancel', onCancel);
    canvas.addEventListener('lostpointercapture', onLostCapture);
    canvas.addEventListener('pointerenter', onEnter);
    canvas.addEventListener('pointerleave', onLeave);
    canvas.addEventListener('wheel', onWheel, { passive: false });
    canvas.addEventListener('touchmove', onTouchMove, { passive: false });
    canvas.addEventListener('contextmenu', onContextMenu);
    env.window.addEventListener('blur', onBlur);
    env.window.addEventListener('scroll', onScroll, { capture: true, passive: true });
    env.document.addEventListener('visibilitychange', onVisibility);
    env.document.addEventListener('pointerdown', onDocumentPointerDown, { capture: true, passive: true });

    return {
        get lastX() { return state.lastX; },
        get lastY() { return state.lastY; },
        /** The device ratio changed (the px factor follows it). */
        updateRatio() { pxFactor = wheelPxFactor(env.platform, env.userAgent, env.devicePixelRatio()); },
        /** The canvas may have moved on the page (a resize): re-read its
         *  box on the next event. */
        invalidateRect() { rectStale = true; },
        detach() {
            canvas.removeEventListener('pointerdown', onDown);
            canvas.removeEventListener('pointermove', onMove);
            canvas.removeEventListener('pointerup', onUp);
            canvas.removeEventListener('pointercancel', onCancel);
            canvas.removeEventListener('lostpointercapture', onLostCapture);
            canvas.removeEventListener('pointerenter', onEnter);
            canvas.removeEventListener('pointerleave', onLeave);
            canvas.removeEventListener('wheel', onWheel, { passive: false });
            canvas.removeEventListener('touchmove', onTouchMove, { passive: false });
            canvas.removeEventListener('contextmenu', onContextMenu);
            env.window.removeEventListener('blur', onBlur);
            env.window.removeEventListener('scroll', onScroll, { capture: true, passive: true });
            env.document.removeEventListener('visibilitychange', onVisibility);
            env.document.removeEventListener('pointerdown', onDocumentPointerDown, { capture: true, passive: true });
        },
    };
}

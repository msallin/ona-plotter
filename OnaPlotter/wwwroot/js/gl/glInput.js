// The chart's input capture (contract §3.1): every pointer and
// wheel event on the canvas goes to C# as one 8-field record
// [type, pointerId, x, y, wheelDelta, t, buttons, pointerKind] (C#'s
// PointerBatch) the moment it happens; C# batches them and feeds the
// gestures before its tick, so the order Process-then-Tick holds whatever
// the event timing. JS recognises nothing.
//
//   - touch-action: none on the canvas, setPointerCapture on every
//     pointerdown (a capture the browser refuses, as for a
//     test's synthetic pointers, is no reason to drop the press);
//   - pointerdown also starts the animation frame loop at once;
//   - lostpointercapture sends Cancel for its pointer; window blur, the
//     page turning hidden and a press on an alarm banner cancel every
//     pointer (CancelAll);
//   - the record's wheelDelta is -wheelDelta(e), the scroll in notch pixels
//     with the DOM sign; 0 for every other event.
//
// Positions are canvas CSS px: clientX/Y minus the canvas's page box,
// which is read on a press, when the pointer enters, and after a resize
// or a scroll marked it stale, never per move (offsetX/Y would be relative
// to whichever element the event targets and may force a layout).
//
// Per event nothing is allocated: the listeners are created once.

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
 * How much a browser inflates wheel pixels, from navigator.platform and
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
 * A wheel event's scroll in the units the zoom reads, whatever its deltaMode:
 * pixels divided by the px factor, lines x 20, pages x 60, horizontal-only
 * events 0. Positive scrolls up (zooms in).
 */
export function wheelDelta(e, pxFactor) {
    if (e.deltaY && e.deltaMode === 0) return -e.deltaY / pxFactor;
    if (e.deltaY && e.deltaMode === 1) return -e.deltaY * 20;
    if (e.deltaY && e.deltaMode === 2) return -e.deltaY * 60;
    return 0;
}

/**
 * Attaches capture to `canvas`. `sink` is
 * { pointer(type, id, x, y, wheelDelta, t, buttons, kind), leave(t), cancelAll(t), startFrame() }.
 * `env` gives { window, document, now(), userAgent, platform, devicePixelRatio() }.
 * Returns { detach(), updateRatio(), invalidateRect() }.
 */
export function attachInput(canvas, sink, env) {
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

    function send(type, e, buttons = e.buttons) {
        if (rectStale) readRect();
        sink.pointer(type, e.pointerId, e.clientX - left, e.clientY - top, 0, e.timeStamp, buttons, pointerKind(e.pointerType));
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
            // NotFoundError for a pointer the browser does not know (a
            // test's synthetic finger): the press goes on uncaptured.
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
        sink.pointer(TYPE_WHEEL, 0, e.clientX - left, e.clientY - top, -wheelDelta(e, pxFactor), e.timeStamp, 0, KIND_MOUSE);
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
    // not open the context menu a beat after the helm dismisses the alarm.
    const onDocumentPointerDown = (e) => {
        if (e.target?.closest?.('.alarm-banner-stack')) sink.cancelAll(e.timeStamp);
    };

    const listeners = [
        [canvas, 'pointerdown', onDown],
        [canvas, 'pointermove', onMove],
        [canvas, 'pointerup', onUp],
        [canvas, 'pointercancel', onCancel],
        [canvas, 'lostpointercapture', onLostCapture],
        [canvas, 'pointerenter', onEnter],
        [canvas, 'pointerleave', onLeave],
        [canvas, 'wheel', onWheel, { passive: false }],
        [canvas, 'touchmove', onTouchMove, { passive: false }],
        [canvas, 'contextmenu', onContextMenu],
        [env.window, 'blur', onBlur],
        [env.window, 'scroll', onScroll, { capture: true, passive: true }],
        [env.document, 'visibilitychange', onVisibility],
        [env.document, 'pointerdown', onDocumentPointerDown, { capture: true, passive: true }],
    ];
    canvas.style.touchAction = 'none';
    for (const [target, type, listener, options] of listeners) target.addEventListener(type, listener, options);

    return {
        /** The device ratio changed (the px factor follows it). */
        updateRatio() { pxFactor = wheelPxFactor(env.platform, env.userAgent, env.devicePixelRatio()); },
        /** The canvas may have moved on the page (a resize): re-read its
         *  box on the next event. */
        invalidateRect() { rectStale = true; },
        detach() {
            for (const [target, type, listener, options] of listeners) target.removeEventListener(type, listener, options);
        },
    };
}

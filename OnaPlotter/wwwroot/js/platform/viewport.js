// Small DOM helpers: the viewport probes MainLayout and the Dashboard
// read once at first render, and the alarm-log dialog's focus trap.

/**
 * True up to 600 px wide: the width half of app.css's compact-device
 * query, `@media (max-width: 600px), (max-height: 500px) and (pointer:
 * coarse)`. A phone in landscape matches only the other half, so it is
 * not "mobile" here.
 */
export function isMobile() {
    return window.matchMedia('(max-width: 600px)').matches;
}

/**
 * True below 1024 px wide (iPad portrait, iPad mini, phones). The
 * sidebar's first-run default is the collapsed rail there, so the
 * expanded 10 rem labels don't cost the chart a fifth of its width.
 */
export function prefersCollapsedRail() {
    return window.matchMedia('(max-width: 1023px)').matches;
}

/**
 * Raw screen facts for the large-touch-screen (24" helm) first-run
 * default. The decision itself is C# (DisplayClass.IsLargeTouchScreen).
 * @returns {{ width: number, height: number, coarsePrimaryPointer: boolean }}
 */
export function screenProbe() {
    return {
        width: window.screen.width,
        height: window.screen.height,
        coarsePrimaryPointer: window.matchMedia('(pointer: coarse)').matches,
    };
}

const FOCUSABLE = 'button,[href],input,select,textarea,[tabindex]:not([tabindex="-1"])';

// Which element Tab / Shift+Tab should wrap to, or null to let the
// browser move focus normally. Wraps at the ends of the list and pulls
// focus back in when it currently sits outside the list.
export function focusWrapTarget(focusables, active, back) {
    const n = focusables.length;
    if (n === 0) return null;
    const first = focusables[0];
    const last = focusables[n - 1];
    const inside = focusables.includes(active);
    if (!inside) return back ? last : first;
    if (back && active === first) return last;
    if (!back && active === last) return first;
    return null;
}

const trapped = new WeakSet();

// Keeps Tab / Shift+Tab inside `panel` (an aria-modal dialog; browsers
// don't trap focus for that attribute). Runs as a native keydown
// listener because only a synchronous handler can preventDefault the
// browser's own Tab move; a Blazor round-trip arrives after focus has
// already left. Idempotent per element; the listener goes away with the
// element when the dialog is removed from the DOM.
export function attachFocusTrap(panel, doc = globalThis.document) {
    if (!panel || trapped.has(panel)) return;
    trapped.add(panel);
    panel.addEventListener('keydown', ev => {
        if (ev.key !== 'Tab') return;
        const focusables = Array.from(panel.querySelectorAll(FOCUSABLE));
        const target = focusWrapTarget(focusables, doc.activeElement, ev.shiftKey);
        if (target === null) return;
        ev.preventDefault();
        target.focus();
    });
}

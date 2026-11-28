// HUD layout measurement for the chart page.
//
// The bottom-centre HUD stack (.hud-stack-bc: anchor watch + active
// route cards) sits above the control bar and changes height whenever
// a card appears, expands or wraps. On maps too narrow for the bottom
// corner cards to sit beside it, CSS lifts those corners above the
// stack; it needs the stack's live height to do that without overlap.
// This module only measures and publishes that height as the
// --bc-stack-h custom property on .map-container; every layout
// decision stays in app.css.

/**
 * Offset the bottom corners need above the bottom-centre stack.
 * An empty stack takes no room; a non-empty one adds its height plus
 * the HUD gap so the corner cards keep the usual spacing.
 *
 * Example: (0, 8) -> 0; (72.4, 8) -> 81 (rounded up so a fractional
 * layout height never leaves a 1 px overlap).
 *
 * @param {number} stackHeight  rendered height of .hud-stack-bc in px
 * @param {number} gap          --hud-gap in px
 * @returns {number} offset in whole px
 */
export function bottomStackOffset(stackHeight, gap) {
    if (!(stackHeight > 0)) return 0;
    const g = gap > 0 ? gap : 0;
    return Math.ceil(stackHeight + g);
}

let _observer = null;

/**
 * Start publishing --bc-stack-h for the map container that holds
 * `mapElement`. Re-attaching (page navigated away and back) replaces
 * the previous observer.
 *
 * @param {HTMLElement} mapElement  the Leaflet map div (#mapDiv)
 */
export function observeBottomStack(mapElement) {
    detachBottomStack();
    const container = mapElement?.closest?.('.map-container');
    const stack = container?.querySelector?.('.hud-stack-bc');
    if (!container || !stack || typeof ResizeObserver === 'undefined') return;

    const publish = () => {
        const gap = parseFloat(getComputedStyle(stack).rowGap) || 0;
        const offset = bottomStackOffset(stack.getBoundingClientRect().height, gap);
        container.style.setProperty('--bc-stack-h', `${offset}px`);
    };
    _observer = new ResizeObserver(publish);
    _observer.observe(stack);
    publish();
}

/** Stop observing; safe to call when nothing is attached. */
export function detachBottomStack() {
    if (_observer) {
        _observer.disconnect();
        _observer = null;
    }
}

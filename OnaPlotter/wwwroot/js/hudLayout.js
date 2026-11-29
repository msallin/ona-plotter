// HUD layout measurement for the chart page.
//
// The bottom HUD stacks change height whenever a card appears, expands
// or wraps. Two layouts need their live height:
//   - .hud-stack-bc (anchor watch + active route, above the control
//     bar): on maps too narrow for the bottom corner cards to sit
//     beside it, CSS lifts those corners above it (--bc-stack-h).
//   - .hud-stack-br (bottom-right corner cards): the Layers panel docks
//     on the right and opens above them instead of over them
//     (--br-stack-h).
// This module only measures and publishes those heights as custom
// properties on .map-container; every layout decision stays in app.css.

/**
 * Room a HUD stack takes above whatever sits on top of it.
 * An empty stack takes no room; a non-empty one adds its height plus
 * the HUD gap so the corner cards keep the usual spacing.
 *
 * Example: (0, 8) -> 0; (72.4, 8) -> 81 (rounded up so a fractional
 * layout height never leaves a 1 px overlap).
 *
 * @param {number} stackHeight  rendered height of the stack in px
 * @param {number} gap          --hud-gap in px
 * @returns {number} offset in whole px
 */
export function bottomStackOffset(stackHeight, gap) {
    if (!(stackHeight > 0)) return 0;
    const g = gap > 0 ? gap : 0;
    return Math.ceil(stackHeight + g);
}

// Published stack heights: stack selector -> custom property.
const STACKS = [
    ['.hud-stack-bc', '--bc-stack-h'],
    ['.hud-stack-br', '--br-stack-h'],
];

let _observer = null;

/**
 * Start publishing the bottom stack heights for the map container that
 * holds `mapElement`. Re-attaching (page navigated away and back)
 * replaces the previous observer.
 *
 * @param {HTMLElement} mapElement  the Leaflet map div (#mapDiv)
 */
export function observeBottomStack(mapElement) {
    detachBottomStack();
    const container = mapElement?.closest?.('.map-container');
    if (!container) return;
    const stacks = STACKS
        .map(([sel, prop]) => [container.querySelector?.(sel), prop])
        .filter(([el]) => el);
    if (stacks.length === 0) return;

    const publish = () => {
        for (const [el, prop] of stacks) {
            const gap = parseFloat(getComputedStyle(el).rowGap) || 0;
            const offset = bottomStackOffset(el.getBoundingClientRect().height, gap);
            container.style.setProperty(prop, `${offset}px`);
        }
    };
    _observer = new ResizeObserver(publish);
    for (const [el] of stacks) _observer.observe(el);
    publish();
}

/** Stop observing; safe to call when nothing is attached. */
export function detachBottomStack() {
    if (_observer) {
        _observer.disconnect();
        _observer = null;
    }
}

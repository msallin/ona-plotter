// HUD layout measurement for the chart page.
//
// The bottom HUD stacks change height whenever a card appears, expands
// or wraps. Three layouts need a live height:
//   - .hud-stack-bc (anchor watch + active route, above the control
//     bar): on maps too narrow for the bottom corner cards to sit
//     beside it, CSS lifts those corners above it (--bc-stack-h).
//   - .hud-stack-br (bottom-right corner cards): the Layers panel docks
//     on the right and opens above them instead of over them
//     (--br-stack-h).
//   - the route / polygon edit bar (.route-edit-bar, above the control
//     bar): while editing, the cards that stay on screen (anchor drag
//     alarm, engaged autopilot) are lifted above it (--edit-bar-h). The
//     bar comes and goes with edit mode, so it is picked up from the
//     container's children on every change instead of once at attach.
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
// Direct child only (the edit panels render straight into the
// container), and not the anchor panel, which reuses the bar's styling
// ("route-edit-bar anchor-edit-bar") but is not an edit mode.
const EDIT_BAR = ':scope > .route-edit-bar:not(.anchor-edit-bar)';
const EDIT_BAR_PROP = '--edit-bar-h';

let _observer = null;
let _mutations = null;

/**
 * Start publishing the bottom stack heights (and the edit bar's, while
 * there is one) for the map container that holds `mapElement`.
 * Re-attaching (page navigated away and back) replaces the previous
 * observers.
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

    let editBar = null;
    // Both observers call publish; it is a function declaration so the
    // ResizeObserver can exist before publish starts (un)observing the bar.
    const observer = new ResizeObserver(publish);
    _observer = observer;
    function publish() {
        // HUD gap, read off a stack (the edit bar has none of its own).
        const gap = parseFloat(getComputedStyle(stacks[0][0]).rowGap) || 0;
        for (const [el, prop] of stacks) {
            const offset = bottomStackOffset(el.getBoundingClientRect().height, gap);
            container.style.setProperty(prop, `${offset}px`);
        }
        const bar = container.querySelector?.(EDIT_BAR) ?? null;
        if (bar !== editBar) {
            if (editBar) observer.unobserve(editBar);
            if (bar) observer.observe(bar);
            editBar = bar;
        }
        const barOffset = bar ? bottomStackOffset(bar.getBoundingClientRect().height, gap) : 0;
        container.style.setProperty(EDIT_BAR_PROP, `${barOffset}px`);
    }
    for (const [el] of stacks) observer.observe(el);
    // Direct children only: the edit panels render straight into the
    // container, and a subtree watch would fire on every HUD repaint.
    _mutations = new MutationObserver(publish);
    _mutations.observe(container, { childList: true });
    publish();
}

/** Stop observing; safe to call when nothing is attached. */
export function detachBottomStack() {
    if (_observer) {
        _observer.disconnect();
        _observer = null;
    }
    if (_mutations) {
        _mutations.disconnect();
        _mutations = null;
    }
}

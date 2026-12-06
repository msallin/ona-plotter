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
//   - the corner stacks beside the bottom-centre one (.hud-stack-br,
//     .hud-stack-bl, .hud-stack-tl): on a short, wide map (phone
//     landscape) the bottom corners keep the bottom edge and the
//     bottom-centre stack is kept clear of their cards sideways, by
//     the widest card's width (--br-stack-w, --bl-stack-w,
//     --tl-stack-w).
//   - the route / polygon edit bar (.route-edit-bar, above the control
//     bar): while editing, the cards that stay on screen (anchor drag
//     alarm, engaged autopilot) are lifted above it (--edit-bar-h).
//   - the editing safety strip (.hud-safety-strip, depth + SOG): on a
//     compact map it sits bottom-left above the edit bar, and the open
//     waypoint list stops above it (--safety-strip-h).
//   The bar and the strip come and go with edit mode, so they are
//   picked up from the container's children on every change instead of
//   once at attach.
// This module only measures and publishes those sizes as custom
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

/**
 * Room the widest card of a corner stack takes in from the map edge.
 * The corner stacks are zero-width size containers whose cards overflow
 * them, so the cards are measured, not the stack. No visible card takes
 * no room; otherwise the widest card plus the HUD gap.
 *
 * Example: ([], 8) -> 0; ([0, 0], 8) -> 0; ([112, 265.6], 8) -> 274.
 *
 * @param {number[]} cardWidths  rendered widths of the stack's cards in px
 * @param {number} gap           --hud-gap in px
 * @returns {number} offset in whole px
 */
export function sideStackOffset(cardWidths, gap) {
    const widest = Math.max(0, ...cardWidths.filter(w => w > 0));
    return bottomStackOffset(widest, gap);
}

// Published stack heights: stack selector -> custom property.
const STACKS = [
    ['.hud-stack-bc', '--bc-stack-h'],
    ['.hud-stack-br', '--br-stack-h'],
];
// Direct child only (the edit panels render straight into the
// container), and not the anchor panel, which reuses the bar's styling
// ("route-edit-bar anchor-edit-bar") but is not an edit mode.
// Edit-mode children measured while present: selector -> property
// (0px while absent).
const EDIT_CHILDREN = [
    [':scope > .route-edit-bar:not(.anchor-edit-bar)', '--edit-bar-h'],
    [':scope > .hud-safety-strip', '--safety-strip-h'],
];
// Published widths of a corner's widest card: stack selector -> property.
const SIDE_STACKS = [
    ['.hud-stack-br', '--br-stack-w'],
    ['.hud-stack-bl', '--bl-stack-w'],
    ['.hud-stack-tl', '--tl-stack-w'],
];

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

    // Element currently observed per EDIT_CHILDREN entry.
    const editChildren = EDIT_CHILDREN.map(([sel, prop]) => ({ sel, prop, el: null }));
    // The corner cards, each observed so a card that only changes width
    // (the stack's own box stays zero wide) republishes too.
    const sides = SIDE_STACKS
        .map(([sel, prop]) => ({ stack: container.querySelector?.(sel) ?? null, prop, cards: [] }))
        .filter(side => side.stack);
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
        for (const child of editChildren) {
            const el = container.querySelector?.(child.sel) ?? null;
            if (el !== child.el) {
                if (child.el) observer.unobserve(child.el);
                if (el) observer.observe(el);
                child.el = el;
            }
            const offset = el ? bottomStackOffset(el.getBoundingClientRect().height, gap) : 0;
            container.style.setProperty(child.prop, `${offset}px`);
        }

        for (const side of sides) {
            const cards = [...side.stack.children];
            for (const card of side.cards) if (!cards.includes(card)) observer.unobserve(card);
            for (const card of cards) if (!side.cards.includes(card)) observer.observe(card);
            side.cards = cards;
            const widths = cards.map(card => card.getBoundingClientRect().width);
            container.style.setProperty(side.prop, `${sideStackOffset(widths, gap)}px`);
        }
    }
    for (const [el] of stacks) observer.observe(el);
    // Direct children only: the edit panels render straight into the
    // container, and a subtree watch would fire on every HUD repaint.
    _mutations = new MutationObserver(publish);
    _mutations.observe(container, { childList: true });
    // A corner card swapped for one of the same size resizes nothing, so
    // the corners' own children are watched as well.
    for (const side of sides) _mutations.observe(side.stack, { childList: true });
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

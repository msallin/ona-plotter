// HUD layout measurement for the chart page.
//
// The bottom HUD stacks change height whenever a card appears, expands
// or wraps. Several layouts need a live size:
//   - .hud-stack-bc (anchor watch + active route, above the control
//     bar): on maps too narrow for the bottom corner cards to sit
//     beside it, CSS lifts those corners above it (--bc-stack-h); the
//     Layers panel opens above it while the map has the room.
//   - .hud-stack-br (bottom-right corner cards): the edit-mode
//     waypoint list keeps clear of them, and the Layers panel opens
//     above them where its span reaches theirs and the map has the
//     room (--br-stack-h).
//   - the corner stacks beside the bottom-centre one (.hud-stack-br,
//     .hud-stack-bl, .hud-stack-tl): on a short, wide map (phone
//     landscape) the bottom corners keep the bottom edge and the
//     bottom-centre stack is kept clear of their cards sideways, by
//     the widest card's width (--br-stack-w, --bl-stack-w,
//     --tl-stack-w). --br-stack-w also tells the Layers panel whether
//     its span reaches the bottom-right cards, and how far to slide
//     left to clear them when it cannot open above them.
//   - the route / polygon edit bar (.route-edit-bar, above the control
//     bar): while editing, the cards that stay on screen (anchor drag
//     alarm, engaged autopilot) are lifted above it (--edit-bar-h).
//   - the editing safety strip (.hud-safety-strip, depth + SOG): on a
//     compact map it sits bottom-left above the edit bar, and the open
//     waypoint list stops above it (--safety-strip-h).
//   The bar and the strip come and go with edit mode, so they are
//   picked up from the container's children on every change instead of
//   once at attach.
//   - the control bar's Layers button: the Layers panel opens from it,
//     so the button's right edge is published as its distance in from
//     the map's right edge (--layers-btn-right). The bar is centred and
//     sized by its content, so the button moves whenever the bar's
//     width changes (labels, keyboard hints, the Stop and Race buttons,
//     the compact tier, Big screen mode, a font swap) and whenever the
//     map's width changes; both are observed.
// This module only measures and publishes those sizes as custom
// properties on .map-container; every layout decision stays in app.css.
// It also tells C# where the HUD lies over the chart: when asked, for a camera
// fit (measureOverlays), and each time it changes, for a chart that follows the
// boat (observeOverlays). C# FreeArea decides what is free.
//
// A resize publishes on the next animation frame, once per frame. The
// published sizes resize observed elements (on a short, wide map the
// centre stack narrows to the room the corner cards leave), and doing
// that inside the ResizeObserver delivery resizes a shallower element
// in the same frame, which the browser reports as "ResizeObserver loop
// completed with undelivered notifications" (relayed as a client
// error). A child added or removed still publishes at once.
//
// Invariant: a published size must not change the size of what is
// measured in a way that changes it back. A rule that, say, widened a
// corner card from the centre stack's published height while that
// height depended on the corner card would flip the measurement every
// frame, and since publishing waits for the next frame the browser no
// longer reports it: it just oscillates. Wrapping is safe: a wrapping
// row's max-content is its one-line width, so a wrap (the compact route
// footer) changes a card's height, never its width, and the widths
// published here are the corner cards' own, which no height changes.
// Nor may a published property move the control bar: a move without a
// resize is not observed, and the Layers button's offset would go stale.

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

/**
 * Distance from the map's right edge in to the Layers button's right
 * edge, in whole px and never negative (a button poking past the map
 * edge lines the panel up with the edge).
 *
 * Example: (1280, 890) -> 390; (1280.4, 889.8) -> 391; (800, 810) -> 0.
 *
 * @param {number} containerRight  the map container's right edge in px
 * @param {number} buttonRight     the Layers button's right edge in px
 * @returns {number} offset in whole px
 */
export function anchorRightOffset(containerRight, buttonRight) {
    if (!Number.isFinite(containerRight) || !Number.isFinite(buttonRight)) return 0;
    return Math.max(0, Math.round(containerRight - buttonRight));
}

// Everything looked up in the container is a direct child of it (`:scope >`,
// so nothing the map draws can match); the corner cards are read off their
// stack and the Layers button off the bar.

// The control bar and the Layers button in it, and the property the
// button's offset is published as (absent while there is no button;
// app.css then falls back to the map edge).
const CONTROL_BAR = ':scope > .map-controls';
const LAYERS_BUTTON = '.ctrl-btn-layers';
const LAYERS_PROP = '--layers-btn-right';

// Published stack heights: stack selector -> custom property.
const STACKS = Object.freeze([
    [':scope > .hud-stack-bc', '--bc-stack-h'],
    [':scope > .hud-stack-br', '--br-stack-h'],
]);
// Edit-mode children measured while present: selector -> property
// (0px while absent). Not the anchor panel, which reuses the bar's styling
// ("route-edit-bar anchor-edit-bar") but is not an edit mode.
const EDIT_CHILDREN = Object.freeze([
    [':scope > .route-edit-bar:not(.anchor-edit-bar)', '--edit-bar-h'],
    [':scope > .hud-safety-strip', '--safety-strip-h'],
]);
// Published widths of a corner's widest card: stack selector -> property.
const SIDE_STACKS = Object.freeze([
    [':scope > .hud-stack-br', '--br-stack-w'],
    [':scope > .hud-stack-bl', '--bl-stack-w'],
    [':scope > .hud-stack-tl', '--tl-stack-w'],
]);

// What lies over the chart and stays there: the stacks' cards (a stack's own
// box may be zero wide), the control bar, the chart chips and the edit mode's
// parts. Not the Layers panel, the dialogs and the menus: they close over the
// chart, the panel before what was picked in it is fitted. Nor the touch hint,
// which goes by itself.
const OVERLAYS = ['.hud-stack > *', '.map-controls', '.chart-quick-bar', '.hud-safety-strip',
    '.route-edit-bar', '.route-edit-hint', '.route-edit-list'].map(sel => `:scope > ${sel}`).join(', ');
// A followed boat keeps clear of the Layers panel too, which stays open for as
// long as the helm looks through it.
const LAYERS_PANEL = ':scope > .chart-panel';
// The alarm banners belong to the app's frame, and stay as long as the alarm.
const ALARM_BANNERS = '.alarm-banner-stack';

function overlayElements(container, doc, selectors = OVERLAYS) {
    return [...container.querySelectorAll(selectors), ...doc.querySelectorAll(ALARM_BANNERS)];
}

/**
 * Where the HUD lies over the chart that holds the element `mapElementId`,
 * as it stands now: the chart's width and height, then left, top, right and
 * bottom of each box shown, from the chart's top-left corner, all in px and
 * in one flat array (C# FreeArea.Find). Empty without a chart.
 *
 * Example: a 1280 x 800 chart with only its control bar ->
 *          [1280, 800, 440, 730, 840, 790].
 *
 * @param {string} mapElementId  the page's map element, e.g. 'mapDiv'
 * @param {Document} [doc]  the page
 * @returns {number[]}
 */
export function measureOverlays(mapElementId, doc = globalThis.document) {
    const container = doc.getElementById(mapElementId)?.closest('.map-container');
    return container ? boxesOver(container, overlayElements(container, doc)) : [];
}

// measureOverlays for these elements.
function boxesOver(container, elements) {
    const chart = container.getBoundingClientRect();
    const out = [chart.width, chart.height];
    for (const el of elements) {
        const r = el.getBoundingClientRect();
        if (r.width > 0 && r.height > 0)
            out.push(r.left - chart.left, r.top - chart.top, r.right - chart.left, r.bottom - chart.top);
    }
    return out;
}

// The one attachment there is, the chart page's (C# HudLayout, which
// imports this module on its own; no interop bundle inlines it). `frame`
// is the pending animation frame of a resize-triggered publish (0: none);
// `generation` names the latest attachment; `endOverlays` ends its
// observeOverlays.
const hud = { observer: null, mutations: null, frame: 0, generation: 0, endOverlays: null };

/**
 * Start publishing the HUD sizes for the map container that holds the
 * element `mapElementId`.
 * Re-attaching (page navigated away and back) replaces the previous
 * observers. Returns the attachment's generation, for a
 * detachBottomStack that must not end a later one; 0 when nothing was
 * attached (no map container, or no stacks in it).
 *
 * @param {string} mapElementId  the page's map element, e.g. 'mapDiv'
 * @param {Document} [doc]  the page
 * @returns {number} the attachment's generation, or 0
 */
export function observeBottomStack(mapElementId, doc = globalThis.document) {
    detachAll();
    const container = doc.getElementById(mapElementId)?.closest('.map-container');
    if (!container) return 0;
    const stacks = STACKS
        .map(([sel, prop]) => [container.querySelector(sel), prop])
        .filter(([el]) => el);
    if (stacks.length === 0) return 0;

    // Element currently observed per EDIT_CHILDREN entry.
    const editChildren = EDIT_CHILDREN.map(([sel, prop]) => ({ sel, prop, el: null }));
    // The corner cards, each observed so a card that only changes width
    // (the stack's own box stays zero wide) republishes too. The left
    // stacks come and go with the page's settings (the default HUD cards),
    // so the stacks are picked up on every publish as well.
    const sides = SIDE_STACKS.map(([sel, prop]) => ({ sel, prop, stack: null, cards: [] }));
    // Both observers publish; publish is a function declaration so the
    // ResizeObserver can exist before publish starts (un)observing the bar.
    const observer = new ResizeObserver(schedulePublish);
    hud.observer = observer;
    const mutations = new MutationObserver(publish);
    hud.mutations = mutations;
    // Control bar currently observed (Blazor may replace the element).
    let controlBar = null;
    function schedulePublish() {
        if (hud.frame) return;
        hud.frame = requestAnimationFrame(() => {
            hud.frame = 0;
            publish();
        });
    }
    // Values as published, so an unchanged one is not written again (a write
    // wakes whoever watches the container's style, and restyles the HUD).
    const published = new Map();
    // Measures everything, then writes: a write between two measurements
    // would lay the page out again for the second one.
    function publish() {
        for (const [prop, value] of measure()) {
            if (published.get(prop) === value) continue;
            published.set(prop, value);
            if (value === null) container.style.removeProperty(prop);
            else container.style.setProperty(prop, `${value}px`);
        }
    }
    // The sizes now, as [property, px or null for none]. Also moves the
    // size watches to the elements there now.
    function measure() {
        const sizes = [];
        // HUD gap, read off a stack (the edit bar has none of its own).
        const gap = parseFloat(getComputedStyle(stacks[0][0]).rowGap) || 0;
        for (const [el, prop] of stacks) {
            sizes.push([prop, bottomStackOffset(el.getBoundingClientRect().height, gap)]);
        }
        for (const child of editChildren) {
            child.el = observeInstead(child.el, container.querySelector(child.sel));
            sizes.push([child.prop, child.el ? bottomStackOffset(child.el.getBoundingClientRect().height, gap) : 0]);
        }
        for (const side of sides) {
            const stack = container.querySelector(side.sel);
            if (stack !== side.stack) {
                // A corner card swapped for one of the same size resizes
                // nothing, so the corner's own children are watched as well.
                // The watch on a stack that left goes with its element.
                if (stack) mutations.observe(stack, { childList: true });
                side.stack = stack;
            }
            const cards = stack ? [...stack.children] : [];
            for (const card of side.cards) if (!cards.includes(card)) observer.unobserve(card);
            for (const card of cards) if (!side.cards.includes(card)) observer.observe(card);
            side.cards = cards;
            const widths = cards.map(card => card.getBoundingClientRect().width);
            sizes.push([side.prop, stack ? sideStackOffset(widths, gap) : null]);
        }
        controlBar = observeInstead(controlBar, container.querySelector(CONTROL_BAR));
        const button = controlBar?.querySelector(LAYERS_BUTTON);
        sizes.push([LAYERS_PROP, button
            ? anchorRightOffset(container.getBoundingClientRect().right, button.getBoundingClientRect().right)
            : null]);
        return sizes;
    }
    // Moves the size watch from the element seen last to the one there now
    // (either may be null); answers the latter.
    function observeInstead(known, now) {
        if (now !== known) {
            if (known) observer.unobserve(known);
            if (now) observer.observe(now);
        }
        return now;
    }
    for (const [el] of stacks) observer.observe(el);
    // The map's own width moves the centred bar. The container is sized
    // by the page, not by its content, so the properties published on it
    // cannot resize it and loop this observer.
    observer.observe(container);
    // Direct children only: the edit panels render straight into the
    // container, and a subtree watch would fire on every HUD repaint.
    mutations.observe(container, { childList: true });
    // A first publish that throws leaves nothing attached: its caller gets
    // no generation to end it by.
    try {
        publish();
    } catch (e) {
        detachAll();
        throw e;
    }
    return ++hud.generation;
}

/**
 * Stops attachment `generation` (observeBottomStack's answer), only while
 * it is the latest, so a chart torn down after the next one attached
 * leaves the new one's observers alone. Safe to call when nothing is
 * attached.
 *
 * @param {number} generation  the attachment to end
 */
export function detachBottomStack(generation) {
    if (generation === hud.generation) detachAll();
}

/** How long a report of the HUD that failed waits for its first repeat. */
export const RETRY_MS = 1000;

/** The longest wait between two repeats. */
export const RETRY_MAX_MS = 30_000;

/**
 * Tells `listener` where the HUD and the Layers panel lie over the chart of the
 * attachment there is (as measureOverlays, in whole px), at once and each time it changed:
 * `listener.invokeMethodAsync('OnOverlays', boxes)`. Ends with the attachment.
 *
 * What can move a box: its own size or the chart's, one that comes or goes,
 * the sizes published on the container's style and its classes (the edit mode,
 * the big type). All of them wait for the next animation frame, so a burst is
 * measured once, after the layout it led to.
 *
 * A report counts once C# has taken it. One that failed is sent again, as the
 * HUD lies then, after RETRY_MS and twice as long each time up to
 * RETRY_MAX_MS: the HUD may not change again for hours, and a boat would lie
 * under a card all the while.
 *
 * @param {string} mapElementId  the page's map element, e.g. 'mapDiv'
 * @param {{ invokeMethodAsync: Function }} listener  C# HudLayout
 * @param {Document} [doc]  the page
 */
export function observeOverlays(mapElementId, listener, doc = globalThis.document) {
    const container = doc.getElementById(mapElementId)?.closest('.map-container');
    if (!container || !hud.observer) return;
    hud.endOverlays?.();
    let frame = 0;
    // The boxes C# has, or that are on their way to it; null when it lacks them.
    let reported = null;
    let retry = 0;
    let retryMs = RETRY_MS;
    let ended = false;
    let observed = new Set();
    const stacks = new Set();
    const schedule = () => { frame ||= requestAnimationFrame(report); };
    const sizes = new ResizeObserver(schedule);
    const changes = new MutationObserver(schedule);

    function report() {
        frame = 0;
        const elements = overlayElements(container, doc, `${OVERLAYS}, ${LAYERS_PANEL}`);
        watch(elements);
        const boxes = boxesOver(container, elements).map(Math.round);
        if (reported && boxes.length === reported.length && boxes.every((v, i) => v === reported[i])) return;
        reported = boxes;
        listener.invokeMethodAsync('OnOverlays', boxes).then(
            () => { retryMs = RETRY_MS; },
            () => {
                // A later report, or the end, makes this one moot.
                if (reported !== boxes || ended) return;
                reported = null;
                clearTimeout(retry);
                retry = setTimeout(schedule, retryMs);
                retryMs = Math.min(2 * retryMs, RETRY_MAX_MS);
            });
    }
    // Moves the watches to the elements there now. A watch on a stack that
    // left goes with its element.
    function watch(elements) {
        const now = new Set(elements);
        for (const el of observed) if (!now.has(el)) sizes.unobserve(el);
        for (const el of now) if (!observed.has(el)) sizes.observe(el);
        observed = now;
        for (const stack of container.querySelectorAll(':scope > .hud-stack')) {
            if (stacks.has(stack)) continue;
            stacks.add(stack);
            changes.observe(stack, { childList: true });
        }
    }

    sizes.observe(container);
    changes.observe(container, { childList: true, attributes: true, attributeFilter: ['style', 'class'] });
    hud.endOverlays = () => {
        ended = true;
        clearTimeout(retry);
        if (frame) cancelAnimationFrame(frame);
        sizes.disconnect();
        changes.disconnect();
        hud.endOverlays = null;
    };
    report();
}

// Ends whatever attachment there is.
function detachAll() {
    hud.endOverlays?.();
    if (hud.frame) {
        cancelAnimationFrame(hud.frame);
        hud.frame = 0;
    }
    if (hud.observer) {
        hud.observer.disconnect();
        hud.observer = null;
    }
    if (hud.mutations) {
        hud.mutations.disconnect();
        hud.mutations = null;
    }
}

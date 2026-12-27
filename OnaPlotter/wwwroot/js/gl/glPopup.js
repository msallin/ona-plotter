// The chart's popup frame (C# GlPopupFrame, MapPopupLayer): the popup and
// tooltip boxes MapPopupHost.razor renders into the chart's upright viewport,
// moved by C# on the frames their anchor moves. C# decides where a box goes
// (PopupPlacement); this module only measures and writes:
//   - each box ([data-ona-anchor="<id>"] in [data-ona-popup-host]) is
//     measured when it appears and whenever it resizes, and its size goes to
//     C# (onSize). A box stays hidden until its first place;
//   - the bands the HUD covers at the chart's top and bottom edges, one per
//     element (the corner card stacks, the control bar), are measured
//     whenever one of them, a card or the chart resizes, and whenever the
//     container's children or style change: app.css moves the stacks below
//     the quick-chip bar and above each other, by the sizes hudLayout.js
//     publishes on that style. Which elements those are is looked up again
//     only when the children of the container or of a stack change. C# is
//     told when a band changed (onHud) and reads them (readHud);
//   - place() moves a box with one transform write (glTranslate.js: no
//     string where the browser can), its tip with one more,
//     and says its side in one attribute, each only when it changed:
//     following the camera re-renders nothing in Blazor. What it writes
//     (style, PLACED, SIDE) Blazor never renders, so a new class or content
//     of the box leaves it be.
//
// Imported by C# on its own (not part of the glInterop bundle). One watch
// per page, the chart's: each watch answers a new id, and every call names
// it, so a chart torn down after the next one started leaves the new one be.

import { createMover } from './glTranslate.js';

/** The box attribute: its id, the one C# places it by. */
export const ANCHOR = 'data-ona-anchor';

/** Set on a box once placed: until then it is hidden (app.css). */
export const PLACED = 'data-ona-placed';

/** How a popup sits, space separated: `below` its anchor, its `tip-hidden`;
 *  empty when above it (app.css). */
export const SIDE = 'data-ona-side';

/** The popup host MapPopupHost renders, in the map's upright viewport. */
const HOST = '[data-ona-popup-host]';

/** The HUD over the chart's top edge: a popup keeps below it. The order here
 *  and in BOTTOM_HUD is C#'s (HudBands). */
export const TOP_HUD = ['.hud-stack-tl', '.hud-stack-tr'];

/** The HUD over the chart's bottom edge: a popup keeps above it. */
export const BOTTOM_HUD = ['.hud-stack-bl', '.hud-stack-br', '.hud-stack-bc', '.map-controls'];

// The HUD elements' classes, in band order.
const HUD_CLASSES = Object.freeze([...TOP_HUD, ...BOTTOM_HUD].map((selector) => selector.slice(1)));

// PopupSide (C#), the bits the page draws. A tooltip has no tip: its left
// side is its place alone.
const BELOW = 1;
const TIP_HIDDEN = 2;

// Numbers per HUD element (HudBands.Stride): left, right, depth.
const STRIDE = 3;

const isChildList = (record) => record.type === 'childList';

let watching = null;
let lastId = 0;

/**
 * Watches the popup host of the map in element `elementId`, the one in its
 * upright viewport (.map-viewport): reports every box's size to
 * `onSize(id, width, height)`, says with `onHud()` when a HUD band changed
 * since the watch started (readHud answers them), and answers the watch's id
 * (0, watching nothing, without that element or its host). A second watch
 * replaces the first.
 */
export function watch(elementId, onSize, onHud, doc = globalThis.document, env = globalThis) {
    if (watching) unwatch(watching.id);
    const viewport = doc.getElementById(elementId)?.closest('.map-viewport');
    const host = viewport?.querySelector(HOST);
    if (!host) return 0;
    const container = host.closest('.map-container') ?? host.parentElement ?? host;
    const w = {
        id: ++lastId, viewport, host, container, onSize, onHud,
        boxes: new Map(),
        // The element per HUD class, null for one not shown; the elements
        // observed, each with the findHud pass that last saw it.
        hudElements: new Array(HUD_CLASSES.length).fill(null), hudObserved: new Map(), hudPass: 0,
        // readHudBox's answer: left, top, right, bottom.
        hudBox: new Float64Array(4),
        bands: new Float64Array(HUD_CLASSES.length * STRIDE),
        sizes: null, hud: null, mutations: null, hudMutations: null,
        move: createMover(env),
    };
    w.sizes = new env.ResizeObserver((entries) => {
        for (const entry of entries) report(w, entry.target, entry);
    });
    const updateHud = () => {
        if (measureHud(w)) w.onHud();
    };
    w.hud = new env.ResizeObserver(updateHud);
    w.mutations = new env.MutationObserver(() => scan(w));
    w.mutations.observe(host, { childList: true });
    w.hud.observe(container);
    // MapHud renders the stacks as the container's own children, and takes
    // them away (its setting, another page mode). Another child, or a size
    // published on the style, may move a stack without resizing it.
    w.hudMutations = new env.MutationObserver((records) => {
        if (records.some(isChildList)) findHud(w);
        updateHud();
    });
    w.hudMutations.observe(container, { childList: true, attributes: true, attributeFilter: ['style'] });
    watching = w;
    scan(w);
    findHud(w);
    measureHud(w);
    return w.id;
}

/**
 * Moves box `id` of watch `watchId`: its top-left to (x, y) in the chart's
 * CSS px, its tip `tipX` from its left edge, its side from `side`
 * (PopupSide), and shows it. A box the page does not show is ignored.
 */
export function place(watchId, id, x, y, tipX, side) {
    const w = watching && watching.id === watchId ? watching : null;
    const box = w?.boxes.get(id);
    if (!box) return;
    const el = box.el;
    if (box.x !== x || box.y !== y) {
        w.move(el, x, y);
        box.x = x;
        box.y = y;
    }
    if (box.tipX !== tipX) {
        el.style.setProperty('--ona-popup-tip-x', `${tipX}px`);
        box.tipX = tipX;
    }
    if (box.side !== side) {
        const tokens = [];
        if (side & BELOW) tokens.push('below');
        if (side & TIP_HIDDEN) tokens.push('tip-hidden');
        el.setAttribute(SIDE, tokens.join(' '));
        box.side = side;
    }
    if (!box.placed) {
        el.setAttribute(PLACED, '');
        box.placed = true;
    }
}

/** Writes watch `id`'s HUD bands into `view` (a C# span): left, right and
 *  depth per element, TOP_HUD then BOTTOM_HUD. */
export function readHud(id, view) {
    if (watching?.id === id) view.set(watching.bands);
}

/** Stops watch `id`; a no-op for any other id. */
export function unwatch(id) {
    const w = watching && watching.id === id ? watching : null;
    if (!w) return;
    w.sizes.disconnect();
    w.hud.disconnect();
    w.mutations.disconnect();
    w.hudMutations.disconnect();
    w.boxes.clear();
    watching = null;
}

// The host's boxes now: a new one is measured, a gone one forgotten. Blazor
// renders a box anew for each id (@key), so an element is one id for life.
function scan(w) {
    const seen = new Set();
    for (const el of w.host.querySelectorAll(`[${ANCHOR}]`)) {
        const id = Number(el.getAttribute(ANCHOR));
        if (!Number.isInteger(id)) continue;
        seen.add(id);
        const known = w.boxes.get(id);
        if (known?.el === el) continue;
        if (known) w.sizes.unobserve(known.el);
        w.boxes.set(id, { el, x: null, y: null, tipX: null, side: -1, placed: false, w: -1, h: -1 });
        w.sizes.observe(el);
    }
    for (const [id, box] of w.boxes) {
        if (seen.has(id)) continue;
        w.sizes.unobserve(box.el);
        w.boxes.delete(id);
    }
}

// A box's size to C#, when it changed. The border box: the transform and
// the tip (positioned outside the box) do not count.
function report(w, el, entry) {
    const id = Number(el.getAttribute(ANCHOR));
    const box = w.boxes.get(id);
    if (!box || box.el !== el) return;
    const border = entry?.borderBoxSize?.[0];
    const width = border ? border.inlineSize : el.offsetWidth;
    const height = border ? border.blockSize : el.offsetHeight;
    if (width === box.w && height === box.h) return;
    box.w = width;
    box.h = height;
    w.onSize(id, width, height);
}

// Finds the HUD elements the page shows now, among the container's own
// children (hudMutations hears of no other), and observes them and what is
// in them. Each class takes the first child that has it, in document order,
// as querySelector(':scope > .class') would; one child may take two.
function findHud(w) {
    const elements = w.hudElements.fill(null);
    w.hudPass++;
    const children = w.container.children;
    for (let c = 0; c < children.length; c++) {
        const child = children[c];
        let isHud = false;
        for (let slot = 0; slot < HUD_CLASSES.length; slot++) {
            if (elements[slot] !== null || !child.classList.contains(HUD_CLASSES[slot])) continue;
            elements[slot] = child;
            isHud = true;
        }
        if (!isHud) continue;
        see(w, child, true);
        const cards = child.children;
        for (let i = 0; i < cards.length; i++) see(w, cards[i], false);
    }
    w.hudObserved.forEach((pass, el) => {
        if (pass === w.hudPass) return;
        w.hud.unobserve(el);
        w.hudObserved.delete(el);
    });
}

// Observes `el`, a HUD element or a card in one, if it is not yet.
function see(w, el, isHudElement) {
    if (!w.hudObserved.has(el)) {
        w.hud.observe(el);
        // A card swapped for one as high does not resize its stack.
        if (isHudElement) w.hudMutations.observe(el, { childList: true });
    }
    w.hudObserved.set(el, w.hudPass);
}

// Writes an element's left, top, right and bottom on the page into `out`;
// false for one not shown or empty. A corner stack is a size container, so
// its own box is zero wide: its cards' boxes together count.
function readHudBox(el, out) {
    const own = el.getBoundingClientRect();
    if (own.width > 0) {
        if (!(own.height > 0)) return false;
        out[0] = own.left;
        out[1] = own.top;
        out[2] = own.right;
        out[3] = own.bottom;
        return true;
    }
    let found = false;
    const cards = el.children;
    for (let i = 0; i < cards.length; i++) {
        const r = cards[i].getBoundingClientRect();
        if (!(r.width > 0) || !(r.height > 0)) continue;
        out[0] = found ? Math.min(out[0], r.left) : r.left;
        out[1] = found ? Math.min(out[1], r.top) : r.top;
        out[2] = found ? Math.max(out[2], r.right) : r.right;
        out[3] = found ? Math.max(out[3], r.bottom) : r.bottom;
        found = true;
    }
    return found;
}

// The HUD bands in CSS px of the chart, outward to whole px: an element's
// left and right, and how far it reaches in from its edge; all 0 for one not
// shown or empty. True when one changed.
function measureHud(w) {
    // Not the host: it has no box while it is empty (app.css).
    const chart = w.viewport.getBoundingClientRect();
    const box = w.hudBox;
    let changed = false;
    for (let slot = 0; slot < w.hudElements.length; slot++) {
        const el = w.hudElements[slot];
        let left = 0;
        let right = 0;
        let depth = 0;
        if (el !== null && readHudBox(el, box)) {
            const reach = slot < TOP_HUD.length ? box[3] - chart.top : chart.bottom - box[1];
            depth = Math.max(0, Math.ceil(reach));
            if (depth > 0) {
                left = Math.floor(box[0] - chart.left);
                right = Math.ceil(box[2] - chart.left);
            }
        }
        // Every slot is written, also after one has changed.
        if (setBand(w, slot, left, right, depth)) changed = true;
    }
    return changed;
}

// Writes one element's band; true when it differs from the last.
function setBand(w, slot, left, right, depth) {
    const at = slot * STRIDE;
    const bands = w.bands;
    if (bands[at] === left && bands[at + 1] === right && bands[at + 2] === depth) return false;
    bands[at] = left;
    bands[at + 1] = right;
    bands[at + 2] = depth;
    return true;
}

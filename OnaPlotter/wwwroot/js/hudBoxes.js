/**
 * The room a HUD element takes on the page. Keeps no state: the module is
 * inlined in the chart's bundle and also loaded on its own.
 */

// Writes an element's left, top, right and bottom on the page into `out`;
// false for one not shown or empty. A corner stack is a size container, so
// its own box is zero wide: its cards' boxes together count.
export function readHudBox(el, out) {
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

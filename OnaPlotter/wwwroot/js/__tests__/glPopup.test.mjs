// Tests for gl/glPopup.js: the watch finds the popup host by the map's
// element, measures each box it renders (once per size), reports the HUD
// bands per element (also of one that comes or goes, or that moves without a
// resize), places a box with one transform (only on change) and shows it from
// its first place, forgets a box Blazor removed, and a stale watch id does
// nothing.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glPopup.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { watch, place, readHud, unwatch, ANCHOR, PLACED, SIDE } from '../gl/glPopup.js';

class El {
    constructor(rect = { top: 0, bottom: 0, left: 0, right: 0, height: 0 }) {
        this.rect = rect;
        this.attrs = new Map();
        this.children = [];
        this.cls = new Set();
        this.classList = { contains: (c) => this.cls.has(c) };
        this.parent = null;
        this.styleProps = new Map();
        this.transformWrites = 0;
        const self = this;
        this.style = {
            _t: '',
            get transform() { return this._t; },
            set transform(v) { this._t = v; self.transformWrites++; },
            setProperty: (k, v) => self.styleProps.set(k, v),
        };
    }
    getAttribute(k) { return this.attrs.has(k) ? this.attrs.get(k) : null; }
    setAttribute(k, v) { this.attrs.set(k, v); }
    getBoundingClientRect() { return { ...this.rect, width: this.rect.right - this.rect.left }; }
    closest(sel) { return sel === '.map-container' ? this.parent : null; }
    get parentElement() { return this.parent; }
    querySelectorAll() { return this.children.filter((c) => c.attrs.has(ANCHOR)); }
}

// `mutate(target)` tells the observers of target's child list, as a browser
// does after a change of its children (one record), and answers how many heard;
// `mutate(target, 'style')` those of that attribute.
function env() {
    const resize = [];
    const mutation = [];
    class ResizeObserver {
        constructor(cb) { this.cb = cb; this.observed = new Set(); resize.push(this); }
        observe(el) { this.observed.add(el); }
        unobserve(el) { this.observed.delete(el); }
        disconnect() { this.observed.clear(); this.disconnected = true; }
    }
    class MutationObserver {
        constructor(cb) { this.cb = cb; this.observed = new Map(); mutation.push(this); }
        observe(target, options) { this.observed.set(target, options); }
        disconnect() { this.disconnected = true; }
    }
    const mutate = (target, attribute = null) => {
        const heard = mutation.filter((m) => {
            const options = m.disconnected ? null : m.observed.get(target);
            return attribute ? options?.attributeFilter?.includes(attribute) : options?.childList;
        });
        for (const m of heard) m.cb([{ type: attribute ? 'attributes' : 'childList', target }]);
        return heard.length;
    };
    return { ResizeObserver, MutationObserver, resize, mutation, mutate };
}

function page() {
    const container = new El({ top: 0, bottom: 800, left: 0, right: 1000, height: 800 });
    // Empty at the start of a watch, so not displayed: it has no box.
    const host = new El();
    host.parent = container;
    const tl = new El({ top: 8, bottom: 120, left: 8, right: 200, height: 112 });
    const bc = new El({ top: 700, bottom: 760, left: 300, right: 700, height: 60 });
    const empty = new El();
    tl.cls.add('hud-stack-tl');
    bc.cls.add('hud-stack-bc');
    empty.cls.add('hud-stack-tr');
    container.children.push(host, tl, bc, empty);
    // The map's element and the host are siblings in the upright viewport.
    const viewport = {
        querySelector: (s) => (s === '[data-ona-popup-host]' ? host : null),
        getBoundingClientRect: () => container.getBoundingClientRect(),
    };
    const map = { closest: (s) => (s === '.map-viewport' ? viewport : null) };
    const doc = { getElementById: (id) => (id === 'mapDiv' ? map : null) };
    return { container, host, tl, bc, doc };
}

// The six bands: tl, tr, bl, br, bc, map-controls.
function hud(id) {
    const out = [];
    readHud(id, { set: (from) => out.push(...from) });
    return [0, 1, 2, 3, 4, 5].map((i) => out.slice(i * 3, i * 3 + 3));
}
const NONE = [0, 0, 0];

function box(id) {
    const el = new El();
    el.setAttribute(ANCHOR, String(id));
    return el;
}

test('no map element, or none of its own host, no watch', () => {
    const e = env();
    const { doc } = page();
    assert.equal(watch('otherDiv', () => {}, () => {}, doc, e), 0);
    const viewport = { querySelector: () => null };
    const bare = { getElementById: () => ({ closest: () => viewport }) };
    assert.equal(watch('mapDiv', () => {}, () => {}, bare, e), 0);
});

test('the watch reports each box once per size', () => {
    const e = env();
    const { host, doc } = page();
    const sizes = [];
    const id = watch('mapDiv', (...a) => sizes.push(a), () => {}, doc, e);
    assert.ok(id > 0);
    const [sizeObserver] = e.resize;

    const b = box(7);
    host.children.push(b);
    assert.equal(e.mutate(host), 1);
    assert.ok(sizeObserver.observed.has(b));
    sizeObserver.cb([{ target: b, borderBoxSize: [{ inlineSize: 240, blockSize: 120 }] }]);
    sizeObserver.cb([{ target: b, borderBoxSize: [{ inlineSize: 240, blockSize: 120 }] }]);
    assert.deepEqual(sizes, [[7, 240, 120]]);
    unwatch(id);
});

test('a second box comes beside the first, which is not measured anew', () => {
    const e = env();
    const { host, doc } = page();
    host.children.push(box(1));
    const id = watch('mapDiv', () => {}, () => {}, doc, e);
    const [sizeObserver] = e.resize;
    const observed = [];
    sizeObserver.observe = (el) => observed.push(el);

    const tooltip = box(2);
    host.children.push(tooltip);
    e.mutate(host);

    assert.deepEqual(observed, [tooltip]);
    unwatch(id);
});

test('a watch stopped while it tells a size tells no other', () => {
    const e = env();
    const { host, doc } = page();
    const boxes = [box(1), box(2)];
    host.children.push(...boxes);
    const sizes = [];
    const id = watch('mapDiv', (...a) => { sizes.push(a); unwatch(id); }, () => {}, doc, e);

    e.resize[0].cb(boxes.map((target) => ({ target, borderBoxSize: [{ inlineSize: 10, blockSize: 20 }] })));

    assert.deepEqual(sizes, [[1, 10, 20]]);
});

test('the HUD bands are per element, and only a change is told', () => {
    const e = env();
    const { doc, tl } = page();
    let told = 0;
    const id = watch('mapDiv', () => {}, () => told++, doc, e);
    // The top-left stack reaches 120 px down, the bottom-centre one 100 px
    // up; the first read is the caller's.
    assert.deepEqual(hud(id), [[8, 200, 120], NONE, NONE, NONE, [300, 700, 100], NONE]);
    assert.equal(told, 0);
    const [, hudObserver] = e.resize;
    assert.ok(hudObserver.observed.has(tl));

    hudObserver.cb();
    assert.equal(told, 0);
    tl.rect = { ...tl.rect, bottom: 180.2, right: 210.5, height: 172 };
    hudObserver.cb();
    assert.equal(told, 1);
    assert.deepEqual(hud(id)[0], [8, 211, 181]);

    // Another watch's id reads nothing.
    let read = false;
    readHud(id + 1, { set: () => { read = true; } });
    assert.ok(!read);
    unwatch(id);
});

test('a HUD element that comes or goes changes its band', () => {
    const e = env();
    const { container, doc, tl } = page();
    let told = 0;
    const id = watch('mapDiv', () => {}, () => told++, doc, e);
    const [, hudObserver] = e.resize;

    container.children.splice(container.children.indexOf(tl), 1);
    e.mutate(container);
    assert.equal(told, 1);
    assert.deepEqual(hud(id)[0], NONE);
    assert.ok(!hudObserver.observed.has(tl));

    const br = new El({ top: 500, bottom: 790, left: 800, right: 990, height: 290 });
    br.cls.add('hud-stack-br');
    container.children.push(br);
    e.mutate(container);
    assert.equal(told, 2);
    assert.deepEqual(hud(id)[3], [800, 990, 300]);
    assert.ok(hudObserver.observed.has(br));

    unwatch(id);
    assert.equal(e.mutate(container), 0);
});

test('two bands that change at once are both updated, and told once', () => {
    const e = env();
    const { doc, tl, bc } = page();
    let told = 0;
    const id = watch('mapDiv', () => {}, () => told++, doc, e);
    tl.rect = { ...tl.rect, bottom: 150 };
    bc.rect = { ...bc.rect, top: 650 };
    e.resize[1].cb();
    assert.equal(told, 1);
    assert.deepEqual(hud(id)[0], [8, 200, 150]);
    assert.deepEqual(hud(id)[4], [300, 700, 150]);
    unwatch(id);
});

test('a stack that goes away and comes back is observed again, and its cards are heard', () => {
    const e = env();
    const { container, doc, tl } = page();
    const card = new El({ top: 20, bottom: 60, left: 8, right: 150, height: 40 });
    tl.rect = { ...tl.rect, right: tl.rect.left };
    tl.children.push(card);
    let told = 0;
    const id = watch('mapDiv', () => {}, () => told++, doc, e);
    const [, hudObserver] = e.resize;

    const at = container.children.indexOf(tl);
    container.children.splice(at, 1);
    e.mutate(container);
    assert.ok(!hudObserver.observed.has(tl) && !hudObserver.observed.has(card));
    assert.deepEqual(hud(id)[0], NONE);

    container.children.splice(at, 0, tl);
    e.mutate(container);
    assert.ok(hudObserver.observed.has(tl) && hudObserver.observed.has(card));
    assert.deepEqual(hud(id)[0], [8, 150, 60]);

    const swapped = new El({ top: 20, bottom: 60, left: 8, right: 250, height: 40 });
    tl.children.splice(0, 1, swapped);
    e.mutate(tl);
    assert.equal(told, 3);
    assert.deepEqual(hud(id)[0], [8, 250, 60]);
    assert.ok(hudObserver.observed.has(swapped) && !hudObserver.observed.has(card));
    unwatch(id);
});

test('a corner stack, itself zero wide, covers what its cards do', () => {
    const e = env();
    const { doc, tl } = page();
    tl.rect = { ...tl.rect, right: tl.rect.left };
    tl.children.push(
        new El({ top: 20, bottom: 60, left: 8, right: 150, height: 40 }),
        // A hidden card.
        new El(),
        new El({ top: 68, bottom: 118, left: 8, right: 230, height: 50 }));
    let told = 0;
    const id = watch('mapDiv', () => {}, () => told++, doc, e);
    assert.deepEqual(hud(id)[0], [8, 230, 118]);

    // A card that only grows wider, and one that is new.
    const [, hudObserver] = e.resize;
    assert.ok(hudObserver.observed.has(tl.children[0]));
    tl.children[0].rect.right = 260;
    const added = new El({ top: 126, bottom: 160, left: 8, right: 100, height: 34 });
    tl.children.push(added);
    e.mutate(tl);
    assert.equal(told, 1);
    assert.deepEqual(hud(id)[0], [8, 260, 160]);
    assert.ok(hudObserver.observed.has(added));

    // One swapped for another as high.
    const swapped = new El({ top: 126, bottom: 160, left: 8, right: 300, height: 34 });
    tl.children.splice(tl.children.indexOf(added), 1, swapped);
    e.mutate(tl);
    assert.equal(told, 2);
    assert.deepEqual(hud(id)[0], [8, 300, 160]);
    unwatch(id);
});

test('a HUD element moved without a resize changes its band', () => {
    const e = env();
    const { container, doc, tl, bc } = page();
    let told = 0;
    const id = watch('mapDiv', () => {}, () => told++, doc, e);

    // Nothing moved: nothing is told.
    assert.equal(e.mutate(container, 'style'), 1);
    assert.equal(e.mutate(container), 1);
    assert.equal(told, 0);

    // The quick-chip bar comes: the top stacks sit below it.
    tl.rect = { ...tl.rect, top: 60, bottom: 172 };
    e.mutate(container);
    assert.equal(told, 1);
    assert.deepEqual(hud(id)[0], [8, 200, 172]);

    // A published stack size.
    bc.rect = { ...bc.rect, top: 660, bottom: 720 };
    e.mutate(container, 'style');
    assert.equal(told, 2);
    assert.deepEqual(hud(id)[4], [300, 700, 140]);
    unwatch(id);
});

test('a place writes the transform, tip and side once each and shows the box', () => {
    const e = env();
    const { host, doc } = page();
    const b = box(3);
    host.children.push(b);
    const id = watch('mapDiv', () => {}, () => {}, doc, e);

    assert.equal(b.getAttribute(PLACED), null);
    place(id, 3, 100, 50, 30, 1 | 2);
    assert.equal(b.style.transform, 'translate3d(100px, 50px, 0)');
    assert.equal(b.styleProps.get('--ona-popup-tip-x'), '30px');
    assert.equal(b.getAttribute(SIDE), 'below tip-hidden');
    assert.equal(b.getAttribute(PLACED), '');

    place(id, 3, 100, 50, 30, 3);
    assert.equal(b.transformWrites, 1);
    place(id, 3, 101, 50, 30, 1);
    assert.equal(b.transformWrites, 2);
    assert.equal(b.getAttribute(SIDE), 'below');
    place(id, 3, 101, 50, 30, 2);
    assert.equal(b.getAttribute(SIDE), 'tip-hidden');
    // Above, and a tooltip's left (4), draw nothing of their own.
    for (const side of [0, 4]) {
        place(id, 3, 101, 50, 30, side);
        assert.equal(b.getAttribute(SIDE), '');
    }
    assert.equal(b.transformWrites, 2);

    // Another id, or a stale watch, is ignored.
    place(id, 4, 0, 0, 0, 0);
    place(id + 1, 3, 0, 0, 0, 0);
    assert.equal(b.style.transform, 'translate3d(101px, 50px, 0)');
    unwatch(id);
});

test('with Typed OM a box moves by one reused translate, and no transform string is written', () => {
    const e = env();
    Object.assign(e, {
        CSS: { px: (v) => ({ value: v, unit: 'px' }) },
        CSSTranslate: class { constructor(x, y, z) { this.x = x; this.y = y; this.z = z; } },
        CSSTransformValue: class { constructor(parts) { this.parts = parts; } },
    });
    const { host, doc } = page();
    // Where each set left a box: read at the call, as the object is reused.
    const sets = [];
    const typed = (id) => {
        const el = box(id);
        el.attributeStyleMap = {
            set: (prop, value) => sets.push([id, prop, value.parts[0].x.value, value.parts[0].y.value]),
        };
        host.children.push(el);
        return el;
    };
    const first = typed(1);
    const second = typed(2);
    const id = watch('mapDiv', () => {}, () => {}, doc, e);

    place(id, 1, 100, 50, 0, 0);
    place(id, 2, 7, 9, 0, 0);
    place(id, 2, 7, 9, 0, 0);

    assert.deepEqual(sets, [[1, 'transform', 100, 50], [2, 'transform', 7, 9]]);
    assert.equal(first.transformWrites, 0);
    assert.equal(second.transformWrites, 0);
    unwatch(id);
});

test('a box Blazor removed is forgotten and a new watch replaces the old', () => {
    const e = env();
    const { host, doc } = page();
    const b = box(5);
    host.children.push(b);
    const first = watch('mapDiv', () => {}, () => {}, doc, e);
    host.children.length = 0;
    e.mutate(host);
    assert.ok(!e.resize[0].observed.has(b));
    place(first, 5, 1, 1, 1, 0);
    assert.equal(b.transformWrites, 0);

    const second = watch('mapDiv', () => {}, () => {}, doc, e);
    assert.ok(e.resize[0].disconnected);
    assert.ok(e.mutation[0].disconnected);
    unwatch(first);
    assert.ok(!e.resize[2].disconnected);
    unwatch(second);
    assert.ok(e.resize[2].disconnected);
});

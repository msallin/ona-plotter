// Tests for gl/glRangeScale.js: the chip mounts in the chart's upright
// viewport with its three spans, writes only what changed,
// shows, fades after its linger, hides on the page's flag, and unmounts.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glRangeScale.test.mjs

import { test, mock } from 'node:test';
import assert from 'node:assert/strict';
import { mount, update, show, linger, setHidden, unmount } from '../gl/glRangeScale.js';

class El {
    constructor(className = '', parent = null) {
        this.className = className;
        this.parentEl = parent;
        this.children = [];
        this.writes = 0;
        this.style = this.counted({});
        this._title = '';
        this._text = '';
        const classes = new Set();
        this.classList = {
            add: (c) => classes.add(c),
            remove: (c) => classes.delete(c),
            toggle: (c, on) => (on ? classes.add(c) : classes.delete(c)),
            contains: (c) => classes.has(c),
        };
    }
    /** `target`, each write to it counted as one to this element. */
    counted(target) {
        return new Proxy(target, { set: (t, k, v) => { t[k] = v; this.writes++; return true; } });
    }
    get textContent() { return this._text; }
    set textContent(v) { this._text = v; this.writes++; }
    get title() { return this._title; }
    set title(v) { this._title = v; this.writes++; }
    append(...els) {
        for (const e of els) {
            e.parentEl = this;
            this.children.push(e);
        }
    }
    remove() {
        if (!this.parentEl) return;
        this.parentEl.children = this.parentEl.children.filter((c) => c !== this);
        this.parentEl = null;
    }
    closest(selector) {
        const cls = selector.replace(/^\./, '');
        for (let e = this; e; e = e.parentEl) if (e.className.split(' ').includes(cls)) return e;
        return null;
    }
}

function page({ viewport = true } = {}) {
    const root = new El('map-viewport');
    const map = new El('', viewport ? root : null);
    const doc = {
        createElement: (tag) => {
            assert.match(tag, /^(div|span)$/);
            return new El();
        },
        getElementById: (id) => (id === 'mapDiv' ? map : null),
    };
    return { root, map, doc };
}

test('the chip mounts in the upright viewport with its three spans', () => {
    const { root, doc } = page();
    const id = mount('mapDiv', doc);
    assert.ok(id > 0);
    const chip = root.children.at(-1);
    assert.equal(chip.className, 'ona-range-scale');
    assert.deepEqual(chip.children.map((c) => c.className),
        ['ona-range-scale-label', 'ona-range-scale-bar', 'ona-range-scale-zoom']);
    unmount(id);
    assert.equal(root.children.includes(chip), false);
});

test('without a viewport it joins the map; without its element it mounts nothing', () => {
    const { map, doc } = page({ viewport: false });
    const id = mount('mapDiv', doc);
    assert.ok(id > 0);
    assert.equal(map.children.at(-1).className, 'ona-range-scale');
    unmount(id);
    assert.equal(mount('otherDiv', doc), 0);
});

test('update writes the reading once, and only what changed', () => {
    const { root, doc } = page();
    const id = mount('mapDiv', doc);
    const chip = root.children.at(-1);
    const [label, bar, zoom] = chip.children;

    update(id, '0.5 nm', 118, 14.5);
    assert.equal(label.textContent, '0.5 nm');
    assert.equal(bar.style.width, '118px');
    assert.equal(zoom.textContent, 'z15');
    assert.equal(chip.title, 'Range: 0.5 nm - Zoom 14.5');

    update(id, '0.5 nm', 118, 14.5);
    const writes = () => [label, bar, zoom, chip].map((e) => e.writes);
    assert.deepEqual(writes(), [1, 1, 1, 1]);
    update(id, '0.5 nm', 120, 14.5);
    assert.equal(bar.style.width, '120px');
    assert.deepEqual(writes(), [1, 2, 1, 1]);
    // The title follows either of its two values.
    update(id, '1 nm', 120, 14.5);
    assert.equal(chip.title, 'Range: 1 nm - Zoom 14.5');
    update(id, '1 nm', 120, 13);
    assert.equal(chip.title, 'Range: 1 nm - Zoom 13');
    assert.deepEqual(writes(), [2, 2, 2, 3]);
    unmount(id);
});

test('show cancels a fade; linger fades after its time; the page flag hides it', () => {
    mock.timers.enable({ apis: ['setTimeout'] });
    try {
        const { root, doc } = page();
        const id = mount('mapDiv', doc);
        const chip = root.children.at(-1);

        show(id);
        assert.equal(chip.classList.contains('visible'), true);
        linger(id, 700);
        mock.timers.tick(600);
        show(id);
        mock.timers.tick(200);
        assert.equal(chip.classList.contains('visible'), true);
        // The last of two lingers counts.
        linger(id, 700);
        mock.timers.tick(600);
        linger(id, 700);
        mock.timers.tick(600);
        assert.equal(chip.classList.contains('visible'), true);
        mock.timers.tick(100);
        assert.equal(chip.classList.contains('visible'), false);

        setHidden(id, true);
        assert.equal(chip.classList.contains('ona-range-scale-hidden'), true);
        setHidden(id, false);
        assert.equal(chip.classList.contains('ona-range-scale-hidden'), false);
        unmount(id);
    } finally {
        mock.timers.reset();
    }
});

test('an old chart torn down after the next one mounted leaves the new chip alone', () => {
    const { root, doc } = page();
    const old = mount('mapDiv', doc);
    const next = mount('mapDiv', doc);
    assert.notEqual(old, next);
    const chip = root.children.at(-1);
    assert.equal(root.children.filter((c) => c.className === 'ona-range-scale').length, 1);

    update(old, '9 nm', 50, 3);
    show(old);
    unmount(old);
    assert.equal(root.children.includes(chip), true);
    assert.equal(chip.children[0].textContent, '');
    assert.equal(chip.classList.contains('visible'), false);
    unmount(next);
    assert.equal(root.children.includes(chip), false);
});

test('calls for no mounted chip do nothing', () => {
    update(12345, '1 nm', 100, 12);
    show(12345);
    linger(12345, 700);
    setHidden(12345, true);
    unmount(12345);
});

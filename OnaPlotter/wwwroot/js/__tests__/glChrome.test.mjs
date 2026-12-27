// Tests for gl/glChrome.js: the zoom buttons, the tooltip placed centred
// above the point, through one reused CSS Typed OM translate where the
// browser has Typed OM (no string per move) and the transform string
// where it has not; and gl/glInterop.js: every export is a no-op with its
// neutral answer when no renderer is live.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glChrome.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createChrome } from '../gl/glChrome.js';
import { createTranslate } from '../gl/glTranslate.js';
import { ATTR } from '../domHookKinds.js';
import * as interop from '../gl/glInterop.js';

class El {
    constructor(tag) {
        this.tagName = tag;
        this.children = [];
        this.style = {};
        this.listeners = new Map();
        this.attributes = {};
        this.offsetWidth = 120;
        this.offsetHeight = 40;
    }
    append(...e) { this.children.push(...e); }
    remove() {}
    setAttribute(k, v) { this.attributes[k] = v; }
    addEventListener(t, f) { this.listeners.set(t, f); }
    removeEventListener(t) { this.listeners.delete(t); }
}

// A Typed OM stand-in: CSS.px gives a unit value whose .value is mutable;
// attributeStyleMap.set records what it was handed.
function typedOm() {
    const sets = [];
    const css = {
        CSS: { px: (v) => ({ value: v, unit: 'px' }) },
        CSSTranslate: class { constructor(x, y, z) { this.x = x; this.y = y; this.z = z; } },
        CSSTransformValue: class { constructor(parts) { this.parts = parts; } },
    };
    const doc = {
        createElement: (tag) => {
            const el = new El(tag);
            el.attributeStyleMap = { set: (prop, value) => sets.push([prop, value, value.parts[0].x.value, value.parts[0].y.value]) };
            return el;
        },
    };
    return { css, doc, sets };
}

function tooltipOf(container) {
    return container.children[0];
}

test('with Typed OM the tooltip moves by rewriting one translate in place', () => {
    const { css, doc, sets } = typedOm();
    const container = new El('div');
    const chrome = createChrome(container, doc, () => {}, css);
    chrome.setTooltip('<b>x</b>');

    chrome.placeTooltip(100, 50);
    chrome.placeTooltip(130, 70);
    chrome.placeTooltip(130, 70);

    assert.equal(sets.length, 2, 'an unchanged point writes nothing');
    assert.equal(sets[0][1], sets[1][1], 'the same transform object every time');
    // Centred above: x - width / 2, y - height.
    assert.deepEqual(sets.map((s) => [s[0], s[2], s[3]]), [['transform', 40, 10], ['transform', 70, 30]]);
    assert.equal(tooltipOf(container).style.transform, undefined);
});

test('without Typed OM the transform string is written', () => {
    const container = new El('div');
    const doc = { createElement: (tag) => new El(tag) };
    const chrome = createChrome(container, doc, () => {}, {});
    chrome.setTooltip('x');

    chrome.placeTooltip(100.4, 50);

    assert.equal(tooltipOf(container).style.transform, 'translate3d(40px, 10px, 0)');
    assert.equal(createTranslate({}), null);
});

function hooked(container, hook) {
    const all = [];
    const walk = (el) => { all.push(el); el.children.forEach(walk); };
    walk(container);
    return all.filter((el) => hook in el.attributes);
}

test('the attribution carries its data-ona-* hook with the map', () => {
    const container = new El('div');
    createChrome(container, { createElement: (tag) => new El(tag) }, () => {}, {});

    assert.equal(ATTR.attribution, 'data-ona-attribution');
    assert.equal(hooked(container, ATTR.attribution).length, 1);
});

test('the zoom buttons and their hooks come with their first state, once', () => {
    // The chart page never sets them (its zoom buttons are the topbar's);
    // the History map does at mount.
    const container = new El('div');
    const zooms = [];
    const chrome = createChrome(container, { createElement: (tag) => new El(tag) }, (d) => zooms.push(d), {});
    assert.equal(hooked(container, ATTR.zoomIn).length, 0);
    assert.equal(hooked(container, ATTR.zoomOut).length, 0);

    chrome.setZoomButtons(true, false);
    const [zoomIn] = hooked(container, ATTR.zoomIn);
    const [zoomOut] = hooked(container, ATTR.zoomOut);
    const click = { preventDefault() {}, stopPropagation() {} };
    assert.equal(zoomOut.attributes['aria-disabled'], 'true');
    zoomOut.listeners.get('click')(click);
    assert.deepEqual(zooms, [], 'a button at its limit does nothing');

    chrome.setZoomButtons(true, true);

    assert.equal(hooked(container, ATTR.zoomIn).length, 1);
    assert.equal(hooked(container, ATTR.zoomOut).length, 1);
    assert.equal(zoomOut.attributes['aria-disabled'], 'false');
    zoomIn.listeners.get('click')(click);
    zoomOut.listeners.get('click')(click);
    assert.deepEqual(zooms, [1, -1]);
    chrome.destroy();
    assert.equal(zoomIn.listeners.size, 0);
});

test('a chrome without zoom buttons is torn down cleanly', () => {
    const chrome = createChrome(new El('div'), { createElement: (tag) => new El(tag) }, () => {}, {});
    assert.doesNotThrow(() => chrome.destroy());
});

test('a hidden tooltip is not placed', () => {
    const { css, doc, sets } = typedOm();
    const chrome = createChrome(new El('div'), doc, () => {}, css);

    chrome.placeTooltip(1, 2);
    chrome.setTooltip('x');
    chrome.setTooltip(null);
    chrome.placeTooltip(3, 4);

    assert.equal(sets.length, 0);
});

test('glInterop: a call for a handle that is not live does nothing and answers its neutral value', () => {
    const view = { length: 0, byteLength: 0, copyTo() {}, set() {}, slice: () => new Float64Array(0) };
    const calls = {
        mount: [99, 'map'], unmount: [99], measureViewport: [99, view], setCamera: [99, 0, 0, 1, 0, 1, 1, 1],
        uploadBatch: [99, 1, 0, 0, 0, 0, 0, view], moveBatch: [99, 1, 0, 0], removeBatch: [99, 1],
        updateTextureRows: [99, 1, 0, 0, view], freeTexture: [99, 1], setSlotColorMatrix: [99, 0, view, 1, 1], setDrawOrder: [99, view], draw: [99],
        requestFrame: [99], armWake: [99, 10], clearWake: [99], addSource: [99, 1, 't', 0], removeSource: [99, 1],
        requestTiles: [99, view], cancelTiles: [99, view], freeTiles: [99, view],
        buildSprites: [99, 1, true, view, view], measureLabels: [99, 1, 'f', view, [], view, 0, view],
        drawLabels: [99, 1, 'f', view, [], view, 0, 0, 0, true], setTooltip: [99, null], placeTooltip: [99, 0, 0],
        setInteractive: [99, true], setAttribution: [99, ''], setZoomButtons: [99, true, true],
    };
    for (const [name, args] of Object.entries(calls)) {
        assert.doesNotThrow(() => interop[name](...args), name);
    }
    assert.equal(interop.resolveColor(99, '#fff'), 0);
    assert.equal(interop.maxAtlasSize(99), 0);
    assert.equal(interop.maxTextureSize(99), 0);
    assert.equal(interop.createTexture(99, 1, 4, 4, 0), false);
    assert.equal(interop.takeTileBytes(99, 1, view), false);
    assert.equal(interop.pageTheme(99), 0);
    assert.doesNotThrow(() => interop.setChartTheme(99, 'dark'));
    assert.equal(interop.restoreContext(99), false);
    assert.equal(interop.reinit(99), false);
});

test('glInterop: a map torn down after the next one started reaches nothing of the new renderer', () => {
    const log = [];
    const fake = (name) => new Proxy({}, {
        get: (_, method) => () => { log.push(`${name}.${String(method)}`); return method === 'resolveColor' ? 7 : true; },
    });
    let n = 0;
    interop.testSeam.use(() => fake(++n === 1 ? 'old' : 'new'), {});
    const older = interop.createRenderer(false);
    const newer = interop.createRenderer(false);
    log.length = 0;

    // The old map's late calls, as its host disposes and its page goes.
    interop.clearWake(older);
    interop.armWake(older, 10);
    interop.draw(older);
    interop.unmount(older);
    assert.deepEqual(log, []);

    interop.armWake(newer, 10);
    assert.equal(interop.resolveColor(newer, '#fff'), 7);
    assert.deepEqual(log, ['new.armWake', 'new.resolveColor']);
    interop.unmount(newer);
    assert.equal(interop.reinit(newer), false);
});

test('glInterop: createRenderer before connect throws', async () => {
    const fresh = await import(`../gl/glInterop.js?fresh=${Date.now()}`);
    assert.throws(() => fresh.createRenderer(false), /connect\(\) first/);
});

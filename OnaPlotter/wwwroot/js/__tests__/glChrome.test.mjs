// Tests for gl/glChrome.js: the zoom buttons, the tooltip placed centred
// above the point, through one reused CSS Typed OM translate where the
// browser has Typed OM (no string per move) and the transform string
// where it has not.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glChrome.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createChrome } from '../gl/glChrome.js';
import { ATTR } from '../domHookKinds.js';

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

test('the attribution shows what C# gives it, and a press on the controls is no pan of the chart', () => {
    const container = new El('div');
    const chrome = createChrome(container, { createElement: (tag) => new El(tag) }, () => {}, {});

    chrome.setAttribution('<a>OSM</a>');
    assert.equal(hooked(container, ATTR.attribution)[0].innerHTML, '<a>OSM</a>');

    const controls = container.children[1];
    let stopped = 0;
    controls.listeners.get('pointerdown')({ stopPropagation: () => { stopped++; } });
    assert.equal(stopped, 1);
    chrome.destroy();
    assert.equal(controls.listeners.size, 0);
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

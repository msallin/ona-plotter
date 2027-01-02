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
        assert.match(tag, /^(div|a|span)$/);
        this.tagName = tag;
        this.children = [];
        this.style = {};
        this.listeners = new Map();
        this.attributes = {};
        this.offsetWidth = 120;
        this.offsetHeight = 40;
    }
    append(...e) { for (const el of e) { el.parent = this; this.children.push(el); } }
    remove() { this.parent.children = this.parent.children.filter((c) => c !== this); }
    setAttribute(k, v) { this.attributes[k] = v; }
    addEventListener(t, f) { this.listeners.set(t, f); }
    removeEventListener(t, f) { if (this.listeners.get(t) === f) this.listeners.delete(t); }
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
    chrome.placeTooltip(130, 80);
    chrome.placeTooltip(140, 80);

    assert.equal(sets.length, 4, 'an unchanged point writes nothing');
    assert.equal(sets[0][1], sets[1][1], 'the same transform object every time');
    // Centred above: x - width / 2, y - height.
    assert.deepEqual(sets.map((s) => [s[0], s[2], s[3]]), [
        ['transform', 40, 10], ['transform', 70, 30], ['transform', 70, 40], ['transform', 80, 40],
    ]);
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

test('a browser with only a part of Typed OM moves the tooltip by its style', () => {
    const { css, doc } = typedOm();
    const plain = { createElement: (tag) => new El(tag) };
    for (const [globals, page] of [
        [css, plain], [{ ...css, CSS: undefined }, doc], [{ ...css, CSS: {} }, doc],
        [{ ...css, CSSTranslate: undefined }, doc], [{ ...css, CSSTransformValue: undefined }, doc],
    ]) {
        const container = new El('div');
        const chrome = createChrome(container, page, () => {}, globals);
        chrome.setTooltip('x');
        chrome.placeTooltip(100, 50);
        assert.equal(tooltipOf(container).style.transform, 'translate3d(40px, 10px, 0)');
    }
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
    // A press on one neither follows its link nor reaches the chart.
    let kept = 0;
    const click = { preventDefault() { kept++; }, stopPropagation() { kept++; } };
    assert.equal(zoomIn.attributes['aria-disabled'], 'false');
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
    assert.equal(kept, 6);
    chrome.setZoomButtons(false, true);
    zoomIn.listeners.get('click')(click);
    assert.deepEqual(zooms, [1, -1]);
    chrome.destroy();
    assert.equal(zoomIn.listeners.size, 0);
    assert.equal(zoomOut.listeners.size, 0);
});

test('a zoom button is a named button the keyboard reaches, its sign not read out', () => {
    const container = new El('div');
    createChrome(container, { createElement: (tag) => new El(tag) }, () => {}, {}).setZoomButtons(true, true);

    for (const [hook, name, sign] of [[ATTR.zoomIn, 'Zoom in', '+'], [ATTR.zoomOut, 'Zoom out', '\u2212']]) {
        const [zoom] = hooked(container, hook);
        assert.equal(zoom.tagName, 'a');
        // Without a target a link takes no focus.
        assert.equal(zoom.href, '#');
        assert.equal(zoom.title, name);
        assert.deepEqual([zoom.attributes.role, zoom.attributes['aria-label']], ['button', name]);
        const [text] = zoom.children;
        assert.deepEqual([text.textContent, text.attributes['aria-hidden']], [sign, 'true']);
    }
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
    const container = new El('div');
    const chrome = createChrome(container, { createElement: (tag) => new El(tag) }, () => {}, {});
    chrome.destroy();
    assert.equal(container.children.length, 0);
});

test('the parts carry the classes the stylesheet styles', () => {
    const container = new El('div');
    createChrome(container, { createElement: (tag) => new El(tag) }, () => {}, {}).setZoomButtons(true, true);
    const [tooltip, controls] = container.children;
    assert.equal(tooltip.className, 'ona-map-tooltip');
    assert.equal(tooltip.attributes.role, 'tooltip');
    assert.equal(controls.className, 'ona-map-controls');
    assert.deepEqual(controls.children.map((c) => c.className), ['ona-map-attribution', 'ona-map-zoom']);
});

test('the tooltip shows while it has a text', () => {
    const container = new El('div');
    const chrome = createChrome(container, { createElement: (tag) => new El(tag) }, () => {}, {});
    const display = () => tooltipOf(container).style.display;
    assert.equal(display(), 'none');
    chrome.setTooltip('x');
    assert.equal(display(), '');
    chrome.setTooltip(null);
    assert.equal(display(), 'none');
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

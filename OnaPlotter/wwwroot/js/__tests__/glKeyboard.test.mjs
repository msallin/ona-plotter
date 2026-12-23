// Tests for gl/glKeyboard.js: what a keydown hands C# (arrows with Shift and
// repeats, bound keys lower-cased without repeats, nothing while typing or
// with Ctrl / Cmd / Alt, nor Escape inside a popup), preventDefault only on a handed-over key, the
// document marker, one listener at a time, and detach.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glKeyboard.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { attach, detach, keyAction } from '../gl/glKeyboard.js';

class Doc {
    constructor() {
        this.listeners = new Set();
        const attrs = new Map();
        this.documentElement = {
            attrs,
            setAttribute: (k, v) => attrs.set(k, v),
            removeAttribute: (k) => attrs.delete(k),
        };
    }
    addEventListener(type, fn) { if (type === 'keydown') this.listeners.add(fn); }
    removeEventListener(type, fn) { if (type === 'keydown') this.listeners.delete(fn); }
    key(e) {
        let prevented = false;
        for (const fn of this.listeners) fn({ preventDefault() { prevented = true; }, target: { tagName: 'BODY' }, ...e });
        return prevented;
    }
}

test('an arrow goes with its Shift state, repeats included', () => {
    assert.deepEqual(keyAction({ key: 'ArrowUp' }, []), { key: 'ArrowUp', shift: false });
    assert.deepEqual(keyAction({ key: 'ArrowLeft', shiftKey: true, repeat: true }, []), { key: 'ArrowLeft', shift: true });
});

test('a bound key goes lower-cased, never as a repeat; an unbound one stays', () => {
    assert.deepEqual(keyAction({ key: 'F' }, ['f']), { key: 'f', shift: false });
    assert.equal(keyAction({ key: 'a', repeat: true }, ['a']), null);
    assert.equal(keyAction({ key: 'q' }, ['f']), null);
    assert.equal(keyAction({ key: '' }, ['f']), null);
});

test('nothing while typing or with Ctrl, Cmd or Alt', () => {
    for (const tagName of ['INPUT', 'TEXTAREA', 'SELECT']) {
        assert.equal(keyAction({ key: 'ArrowUp', target: { tagName } }, []), null, tagName);
    }
    assert.equal(keyAction({ key: 'f', target: { tagName: 'DIV', isContentEditable: true } }, ['f']), null);
    assert.equal(keyAction({ key: 'r', ctrlKey: true }, ['r']), null);
    assert.equal(keyAction({ key: 'ArrowUp', metaKey: true }, []), null);
    assert.equal(keyAction({ key: 'ArrowUp', altKey: true }, []), null);
});

test('Escape inside a popup is the popup\'s; elsewhere, and any other key there, the page\'s', () => {
    const inside = { tagName: 'BUTTON', closest: (s) => (s === '[data-ona-popup]' ? {} : null) };
    const outside = { tagName: 'BUTTON', closest: () => null };
    assert.equal(keyAction({ key: 'Escape', target: inside }, ['escape']), null);
    assert.deepEqual(keyAction({ key: 'Escape', target: outside }, ['escape']), { key: 'escape', shift: false });
    assert.deepEqual(keyAction({ key: 'Escape', target: {} }, ['escape']), { key: 'escape', shift: false });
    assert.deepEqual(keyAction({ key: 'f', target: inside }, ['f']), { key: 'f', shift: false });
});

test('attach listens once, prevents only what it hands over, and marks the document', () => {
    const doc = new Doc();
    const got = [];
    attach(['f'], (k, s) => got.push([k, s]), doc);
    attach(['f', 'n'], (k, s) => got.push([k, s]), doc);

    assert.equal(doc.listeners.size, 1);
    assert.equal(doc.documentElement.attrs.get('data-ona-key-shortcuts'), 'on');
    assert.equal(doc.key({ key: 'N' }), true);
    assert.equal(doc.key({ key: 'ArrowDown', shiftKey: true }), true);
    assert.equal(doc.key({ key: 'x' }), false);
    assert.deepEqual(got, [['n', false], ['ArrowDown', true]]);

    detach();
    assert.equal(doc.listeners.size, 0);
    assert.equal(doc.documentElement.attrs.has('data-ona-key-shortcuts'), false);
    detach();
});

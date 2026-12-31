// Tests for gl/glKeyboard.js: what a keydown hands C# (arrows with Shift and
// repeats, bound keys lower-cased without repeats, nothing while typing or
// with Ctrl / Cmd / Alt, nor Escape inside a popup or a question), preventDefault only on a handed-over key, the
// document marker, and a chart's detach that leaves another chart's listener.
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
    // Autofill sends a keydown without a key.
    assert.equal(keyAction({ key: '' }, ['f']), null);
    assert.equal(keyAction({}, ['f']), null);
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

test('a key bound with Ctrl or Cmd goes by either, not with Shift or Alt, nor from a field', () => {
    const undo = { key: 'mod+z', shift: false };
    assert.deepEqual(keyAction({ key: 'z', ctrlKey: true }, ['mod+z']), undo);
    assert.deepEqual(keyAction({ key: 'z', metaKey: true }, ['mod+z']), undo);
    assert.equal(keyAction({ key: 'z' }, ['mod+z']), null);
    assert.equal(keyAction({ key: 'Z', ctrlKey: true, shiftKey: true }, ['mod+z']), null);
    assert.equal(keyAction({ key: 'z', ctrlKey: true, altKey: true }, ['mod+z']), null);
    assert.equal(keyAction({ key: 'z', ctrlKey: true, repeat: true }, ['mod+z']), null);
    assert.equal(keyAction({ key: 'z', ctrlKey: true, target: { tagName: 'INPUT' } }, ['mod+z']), null);
});

test('Escape inside a popup or a question is its own; elsewhere, and any other key there, the page\'s', () => {
    const within = (marker) => ({ tagName: 'BUTTON', closest: (s) => (s.split(', ').includes(marker) ? {} : null) });
    const inside = within('[data-ona-popup]');
    assert.equal(keyAction({ key: 'Escape', target: within('[role="alertdialog"]') }, ['escape']), null);
    const outside = { tagName: 'BUTTON', closest: () => null };
    assert.equal(keyAction({ key: 'Escape', target: inside }, ['escape']), null);
    assert.deepEqual(keyAction({ key: 'Escape', target: outside }, ['escape']), { key: 'escape', shift: false });
    for (const target of [{}, null]) {
        assert.deepEqual(keyAction({ key: 'Escape', target }, ['escape']), { key: 'escape', shift: false });
    }
    assert.deepEqual(keyAction({ key: 'f', target: inside }, ['f']), { key: 'f', shift: false });
});

test('attach prevents only what it hands over and marks the document until its detach', () => {
    const doc = new Doc();
    const got = [];
    const id = attach(['n'], (k, s) => got.push([k, s]), doc);

    assert.equal(doc.documentElement.attrs.get('data-ona-key-shortcuts'), 'on');
    assert.equal(doc.key({ key: 'N' }), true);
    assert.equal(doc.key({ key: 'ArrowDown', shiftKey: true }), true);
    assert.equal(doc.key({ key: 'x' }), false);
    assert.deepEqual(got, [['n', false], ['ArrowDown', true]]);

    detach(id);
    assert.equal(doc.listeners.size, 0);
    assert.equal(doc.documentElement.attrs.has('data-ona-key-shortcuts'), false);
    detach(id);
});

test('a chart torn down late leaves the next chart its keys', () => {
    const doc = new Doc();
    const got = [];
    const old = attach(['f'], () => got.push('old'), doc);
    const next = attach(['f'], () => got.push('next'), doc);

    detach(old);

    assert.equal(doc.documentElement.attrs.get('data-ona-key-shortcuts'), 'on');
    doc.key({ key: 'f' });
    assert.deepEqual(got, ['next']);
    detach(next);
    assert.equal(doc.documentElement.attrs.has('data-ona-key-shortcuts'), false);
});

// Tests for gl/glVisibility.js: every watcher hears the state at once and
// on each change, and the one listener goes with the last watcher.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glVisibility.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { watch, unwatch } from '../gl/glVisibility.js';

function fakeDocument() {
    const listeners = new Set();
    return {
        hidden: false,
        listeners,
        addEventListener: (type, fn) => { if (type === 'visibilitychange') listeners.add(fn); },
        removeEventListener: (type, fn) => { if (type === 'visibilitychange') listeners.delete(fn); },
        flip(hidden) { this.hidden = hidden; for (const fn of listeners) fn(); },
    };
}

test('a watcher hears the state at once and every change, one listener for all, gone with the last', () => {
    const doc = fakeDocument();
    doc.hidden = true;
    const a = [];
    const b = [];
    const ida = watch((h) => a.push(h), doc);
    const idb = watch((h) => b.push(h), doc);
    assert.equal(doc.listeners.size, 1);
    doc.flip(false);
    unwatch(ida);
    doc.flip(true);
    assert.deepEqual(a, [true, false]);
    assert.deepEqual(b, [true, false, true]);
    unwatch(idb);
    assert.equal(doc.listeners.size, 0);
    unwatch(idb);
});

test('a watcher that throws is logged and stops neither its watch nor the others', (t) => {
    const logged = t.mock.method(console, 'error', () => {});
    const doc = fakeDocument();
    const seen = [];
    const bad = watch(() => { throw new Error('boom'); }, doc);
    const good = watch((h) => seen.push(h), doc);
    doc.flip(true);
    assert.deepEqual(seen, [false, true]);
    assert.equal(logged.mock.callCount(), 2);
    unwatch(bad);
    unwatch(good);
    assert.equal(doc.listeners.size, 0);
});

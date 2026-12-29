// Tests for deadman.js: what counts as "the helm is here" and how often C#
// hears of it.
// Run with: node --test OnaPlotter/wwwroot/js/deadman.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { attachDeadman, detachDeadman } from './deadman.js';

const WINDOW_MS = 5000;

function page(t) {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const document = new EventTarget();
    globalThis.document = document;
    t.after(() => {
        detachDeadman();
        delete globalThis.document;
    });
    const calls = [];
    const ref = {
        calls,
        invokeMethodAsync(method) {
            calls.push(method);
            return Promise.resolve();
        },
    };
    const input = (type) => document.dispatchEvent(new Event(type));
    return { ref, calls, input };
}

test('attaching stamps once, also when asked twice', (t) => {
    const p = page(t);
    attachDeadman(p.ref, 'OnDeadmanTouch');
    attachDeadman(p.ref, 'OnDeadmanTouch');

    assert.deepEqual(p.calls, ['OnDeadmanTouch']);
    p.input('pointerdown');
    t.mock.timers.tick(WINDOW_MS);
    assert.equal(p.calls.length, 2);
});

test('input within one window is told once, at its end', (t) => {
    const p = page(t);
    attachDeadman(p.ref, 'OnDeadmanTouch');

    p.input('pointerdown');
    t.mock.timers.tick(WINDOW_MS - 1);
    p.input('keydown');
    assert.equal(p.calls.length, 1);
    t.mock.timers.tick(1);
    assert.equal(p.calls.length, 2);

    p.input('keydown');   // a key alone counts, in a window of its own
    t.mock.timers.tick(WINDOW_MS);
    assert.equal(p.calls.length, 3);
    t.mock.timers.tick(WINDOW_MS);
    assert.equal(p.calls.length, 3, 'nothing without input');
});

test('after a detach neither a listener nor a pending call is left', (t) => {
    const p = page(t);
    attachDeadman(p.ref, 'OnDeadmanTouch');
    p.input('pointerdown');

    detachDeadman();
    detachDeadman();
    p.input('pointerdown');
    p.input('keydown');
    t.mock.timers.tick(WINDOW_MS);

    assert.equal(p.calls.length, 1);
});

test('a call C# can no longer take is swallowed', async (t) => {
    const p = page(t);
    attachDeadman({ invokeMethodAsync: () => Promise.reject(new Error('disposed')) }, 'OnDeadmanTouch');
    p.input('pointerdown');
    t.mock.timers.tick(WINDOW_MS);

    // An unhandled rejection fails the run.
    await new Promise((resolve) => setImmediate(resolve));
});

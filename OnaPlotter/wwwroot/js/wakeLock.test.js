// Tests for platform/wakeLock.js: what becomes of the screen lock when the
// switch, the browser and the page's visibility cross each other.
// Run with: node --test OnaPlotter/wwwroot/js/wakeLock.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { freshModule } from './__tests__/freshModule.mjs';

const settle = () => new Promise((resolve) => setImmediate(resolve));

function sentinel() {
    return Object.assign(new EventTarget(), {
        released: false,
        release() {
            this.released = true;
            return Promise.resolve();
        },
    });
}

const MODULE = new URL('./platform/wakeLock.js', import.meta.url);

/** A fresh module on a page whose lock requests the test answers. */
function page({ supported = true } = {}) {
    const requests = [];
    const wakeLock = {
        request: (type) => new Promise((resolve, reject) => {
            if (type !== 'screen') throw new TypeError(`no lock of the type "${type}"`);
            requests.push({ resolve, reject });
        }),
    };
    const document = Object.assign(new EventTarget(), { visibilityState: 'visible' });
    const { setWakeLock } = freshModule(MODULE, { navigator: supported ? { wakeLock } : {}, document });
    const show = async () => {
        document.dispatchEvent(new Event('visibilitychange'));
        await settle();
    };
    /** Answers the newest request with a new lock. */
    const grant = async () => {
        const lock = sentinel();
        requests.at(-1).resolve(lock);
        await settle();
        return lock;
    };
    return { setWakeLock, requests, document, show, grant };
}

test('a lock granted after the switch went off is released at once', async () => {
    const p = page();
    const on = p.setWakeLock(true);
    await p.setWakeLock(false);
    const lock = await p.grant();
    await on;

    assert.equal(lock.released, true);
});

test('the setting and a shown page asking at once make one request', async () => {
    const p = page();
    p.setWakeLock(true);
    await p.show();
    p.setWakeLock(true);
    assert.equal(p.requests.length, 1);

    const lock = await p.grant();
    await p.show();
    assert.equal(p.requests.length, 1, 'held: nothing to ask for');

    await p.setWakeLock(false);
    assert.equal(lock.released, true);
});

test('off and on again while the browser answers keeps the lock', async () => {
    const p = page();
    p.setWakeLock(true);
    p.setWakeLock(false);
    p.setWakeLock(true);
    const lock = await p.grant();

    assert.equal(p.requests.length, 1);
    assert.equal(lock.released, false);
});

test('a late release event of an old lock leaves the new one held', async () => {
    const p = page();
    p.setWakeLock(true);
    const old = await p.grant();
    await p.setWakeLock(false);
    p.setWakeLock(true);
    const lock = await p.grant();

    old.dispatchEvent(new Event('release'));
    await p.show();
    assert.equal(p.requests.length, 2);
    await p.setWakeLock(false);
    assert.equal(lock.released, true);
});

test('a lock the browser dropped is taken again when the page is shown', async () => {
    const p = page();
    p.setWakeLock(true);
    const lock = await p.grant();
    lock.dispatchEvent(new Event('release'));

    p.document.visibilityState = 'hidden';
    await p.show();
    assert.equal(p.requests.length, 1);
    p.document.visibilityState = 'visible';
    await p.show();
    assert.equal(p.requests.length, 2);

    (await p.grant()).dispatchEvent(new Event('release'));
    await p.setWakeLock(false);
    await p.show();
    assert.equal(p.requests.length, 2, 'not once switched off');
});

test('a refused request is tried again when the page is shown', async () => {
    const p = page();
    const on = p.setWakeLock(true);
    p.requests[0].reject(new Error('NotAllowedError'));
    await on;

    await p.show();
    assert.equal(p.requests.length, 2);
});

test('a browser without wake lock does nothing', async () => {
    const p = page({ supported: false });
    await p.setWakeLock(true);
    await p.show();
    await p.setWakeLock(false);

    assert.equal(p.requests.length, 0);
});

test('switching off a lock the browser has already let go of is no error', async () => {
    const p = page();
    p.setWakeLock(true);
    const lock = await p.grant();
    lock.release = () => Promise.reject(new TypeError('already released'));
    await p.setWakeLock(false);
    await settle();   // an unhandled rejection would fail the test
});

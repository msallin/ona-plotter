// Tests for platform/fullscreen.js: the topbar button on a browser with the
// Fullscreen API, on iOS without it, and in an installed app.
// Run with: node --test OnaPlotter/wwwroot/js/fullscreen.test.js

import { test, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { getState, isSupported, subscribe, unsubscribe, attachTrigger } from './platform/fullscreen.js';

const settle = () => new Promise((resolve) => setImmediate(resolve));
afterEach(unsubscribe);

/** An element that keeps one listener per type, as the module adds. */
function element() {
    const listeners = new Map();
    return {
        listeners,
        addEventListener: (type, fn) => listeners.set(type, fn),
        removeEventListener: (type, fn) => { if (listeners.get(type) === fn) listeners.delete(type); },
        click() {
            const event = { prevented: false, preventDefault() { this.prevented = true; } };
            listeners.get('click')?.(event);
            return event;
        },
    };
}

/** A page on the given device; `ref` records what C# is told. */
function page({ userAgent = 'Firefox', platform = 'Linux', maxTouchPoints = 0, displayMode = 'browser',
    standalone, fullscreenEnabled = true } = {}) {
    const classes = new Set();
    const asked = [];
    const document = Object.assign(element(), {
        fullscreenElement: null,
        fullscreenEnabled,
        // Both reject, as a browser may: nothing may be left unhandled.
        exitFullscreen: () => { asked.push('exit'); return Promise.reject(new Error('not fullscreen')); },
        documentElement: {
            classList: {
                contains: (c) => classes.has(c),
                toggle: (c) => (classes.has(c) ? classes.delete(c) : classes.add(c)),
            },
            requestFullscreen: () => { asked.push('request'); return Promise.reject(new Error('no gesture')); },
        },
    });
    // node:test runs each file in a process of its own: nothing to restore.
    globalThis.document = document;
    globalThis.window = {
        navigator: { standalone },
        matchMedia: (query) => ({ matches: query.split(', ').includes(`(display-mode: ${displayMode})`) }),
    };
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { userAgent, platform, maxTouchPoints } });
    const told = [];
    const ref = { invokeMethodAsync: (method, state) => { told.push([method, state]); return Promise.resolve(); } };
    return { document, classes, asked, ref, told };
}

test('the button asks to enter and to leave, and C# hears what the browser did', async () => {
    const p = page();
    const button = element();
    subscribe(p.ref);
    attachTrigger(button);

    assert.equal(button.click().prevented, true);
    p.document.fullscreenElement = p.document.documentElement;
    p.document.listeners.get('fullscreenchange')();
    button.click();
    await settle();

    assert.deepEqual(p.asked, ['request', 'exit']);
    assert.deepEqual(p.told, [['OnFullscreenChanged', true]]);
    assert.equal(getState(), true);
});

test('a re-rendered button takes over, and unsubscribe removes both listeners', () => {
    const p = page();
    const [first, second] = [element(), element()];
    subscribe(p.ref);
    attachTrigger(null);
    attachTrigger(first);
    attachTrigger(first);
    attachTrigger(second);
    assert.equal(first.listeners.size, 0);
    assert.equal(second.listeners.size, 1);

    unsubscribe();
    assert.equal(second.listeners.size, 0);
    assert.equal(p.document.listeners.size, 0);
});

test('on iOS the button toggles the full-bleed class and tells C# itself', () => {
    for (const device of [{ userAgent: 'iPhone' }, { userAgent: 'Safari', platform: 'MacIntel', maxTouchPoints: 5 }]) {
        const p = page(device);
        const button = element();
        subscribe(p.ref);
        attachTrigger(button);

        button.click();
        assert.ok(p.classes.has('ios-fullbleed'));
        assert.equal(getState(), true);
        button.click();
        assert.equal(getState(), false);

        assert.deepEqual(p.told.map(([, state]) => state), [true, false]);
        assert.deepEqual(p.asked, []);
        unsubscribe();
    }
});

test('a Mac without a multi-touch screen and a touch laptop have the real full screen', () => {
    for (const device of [{ platform: 'MacIntel', maxTouchPoints: 1 }, { platform: 'Win32', maxTouchPoints: 10 }]) {
        const p = page(device);
        const button = element();
        attachTrigger(button);
        button.click();
        assert.deepEqual(p.asked, ['request']);
        unsubscribe();
    }
});

test('an app started from the home screen fills the screen and needs no button', () => {
    for (const installed of [{ displayMode: 'fullscreen' }, { displayMode: 'standalone' }, { standalone: true }]) {
        page({ userAgent: 'iPad', ...installed });
        assert.equal(isSupported(), false);
        assert.equal(getState(), true);
    }
});

test('the button shows where a tap changes something', () => {
    page({ userAgent: 'iPad', fullscreenEnabled: false });
    assert.equal(isSupported(), true);
    page();
    assert.equal(isSupported(), true);
    page({ fullscreenEnabled: false });
    assert.equal(isSupported(), false);
});

test('the button works on iOS also while C# does not listen', () => {
    const p = page({ userAgent: 'iPhone' });
    const button = element();
    attachTrigger(button);
    button.click();
    assert.ok(p.classes.has('ios-fullbleed'));
});

test('a C# side that is gone leaves no unhandled rejection', async () => {
    const p = page({ userAgent: 'iPhone' });
    const button = element();
    subscribe({ invokeMethodAsync: () => Promise.reject(new Error('disposed')) });
    attachTrigger(button);

    button.click();
    // An unhandled rejection fails the run.
    await settle();
    assert.ok(p.classes.has('ios-fullbleed'));
});

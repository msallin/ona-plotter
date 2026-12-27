// Tests for alarmBannerLayout.js: the alarm banner height the phone
// toast stack is offset by while the banner sits under the topbar.
// Run with: node --test OnaPlotter/wwwroot/js/alarmBannerLayout.test.js

import { describe, it, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { bannerHeight, observeAlarmBanner, detachAlarmBanner } from './alarmBannerLayout.js';

describe('bannerHeight', () => {
    it('is zero for an empty stack', () => {
        assert.equal(bannerHeight(0), 0);
    });

    it('is zero for negative or missing heights', () => {
        assert.equal(bannerHeight(-1), 0);
        assert.equal(bannerHeight(NaN), 0);
        assert.equal(bannerHeight(undefined), 0);
    });

    it('rounds fractional layout heights up', () => {
        assert.equal(bannerHeight(0.2), 1);
        assert.equal(bannerHeight(167.4), 168);
    });

    it('keeps whole heights', () => {
        // Portrait phone: SHALLOW banner (119 px) plus "+1 more" (48 px).
        assert.equal(bannerHeight(167), 167);
    });
});

/** Fake banner stack whose height the test can change. */
function fakeStack(height) {
    const stack = { height, getBoundingClientRect: () => ({ height: stack.height }) };
    return stack;
}

function installDomStub() {
    const props = {};
    const writes = [];
    globalThis.document = {
        documentElement: {
            style: {
                setProperty: (k, v) => { props[k] = v; writes.push(v); },
                removeProperty: (k) => { delete props[k]; },
            },
        },
    };
    const observers = [];
    globalThis.ResizeObserver = class {
        constructor(cb) { this.cb = cb; this.disconnected = false; observers.push(this); }
        observe(el) { this.target = el; }
        disconnect() { this.disconnected = true; }
    };
    return { props, observers, writes };
}

describe('observeAlarmBanner', () => {
    afterEach(() => {
        detachAlarmBanner();
        delete globalThis.document;
        delete globalThis.ResizeObserver;
    });

    it('is a no-op without a stack', () => {
        const { props, observers } = installDomStub();
        observeAlarmBanner(null);
        assert.equal(observers.length, 0);
        assert.deepEqual(props, {});
    });

    it('publishes zero for the empty stack at once', () => {
        const { props, observers } = installDomStub();
        const stack = fakeStack(0);
        observeAlarmBanner(stack);
        assert.equal(observers[0].target, stack);
        assert.equal(props['--alarm-banner-h'], '0px');
    });

    it('republishes when an alarm arrives, grows and clears', () => {
        const { props, observers } = installDomStub();
        const stack = fakeStack(0);
        observeAlarmBanner(stack);
        stack.height = 119;
        observers[0].cb();
        assert.equal(props['--alarm-banner-h'], '119px');
        stack.height = 167.5;
        observers[0].cb();
        assert.equal(props['--alarm-banner-h'], '168px');
        stack.height = 0;
        observers[0].cb();
        assert.equal(props['--alarm-banner-h'], '0px');
    });

    it('writes a height once, also when a resize rounds to the same px', () => {
        const { observers, writes } = installDomStub();
        const stack = fakeStack(167.2);
        observeAlarmBanner(stack);
        observers[0].cb();
        stack.height = 167.8;
        observers[0].cb();
        assert.deepEqual(writes, ['168px']);
    });

    it('publishes the same height again after a detach', () => {
        const { props, writes } = installDomStub();
        observeAlarmBanner(fakeStack(64));
        detachAlarmBanner();
        observeAlarmBanner(fakeStack(64));
        assert.equal(props['--alarm-banner-h'], '64px');
        assert.deepEqual(writes, ['64px', '64px']);
    });

    it('re-attaching disconnects the previous observer', () => {
        const { observers } = installDomStub();
        observeAlarmBanner(fakeStack(10));
        observeAlarmBanner(fakeStack(20));
        assert.equal(observers.length, 2);
        assert.equal(observers[0].disconnected, true);
        assert.equal(observers[1].disconnected, false);
    });

    it('detaching disconnects and drops the property', () => {
        const { props, observers } = installDomStub();
        observeAlarmBanner(fakeStack(64));
        assert.equal(props['--alarm-banner-h'], '64px');
        detachAlarmBanner();
        assert.equal(observers[0].disconnected, true);
        assert.equal('--alarm-banner-h' in props, false);
    });

    it('detaching twice is harmless', () => {
        installDomStub();
        observeAlarmBanner(fakeStack(64));
        detachAlarmBanner();
        assert.doesNotThrow(() => detachAlarmBanner());
    });
});

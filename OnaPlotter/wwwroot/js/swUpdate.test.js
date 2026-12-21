// Tests for platform/swUpdate.js, the page side of the service worker's
// update flow. Run with: node --test OnaPlotter/wwwroot/js/swUpdate.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { watchForUpdate, poll, applyUpdate, requestPersistentStorage, stopWatching } from './platform/swUpdate.js';

/** A worker: state, statechange events and the messages it was sent. */
class FakeWorker extends EventTarget {
    constructor(state) {
        super();
        this.state = state;
        this.messages = [];
    }
    postMessage(m) { this.messages.push(m); }
    become(state) {
        this.state = state;
        this.dispatchEvent(new Event('statechange'));
    }
}

class FakeRegistration extends EventTarget {
    constructor({ waiting = null, installing = null } = {}) {
        super();
        this.waiting = waiting;
        this.installing = installing;
        this.updates = 0;
        this.onUpdate = null;
    }
    async update() {
        this.updates++;
        this.onUpdate?.();
    }
    /** A new worker starts installing (updatefound). */
    startInstall() {
        this.installing = new FakeWorker('installing');
        this.dispatchEvent(new Event('updatefound'));
        return this.installing;
    }
    /** The installing worker finishes and waits. */
    finishInstall() {
        const worker = this.installing;
        this.installing = null;
        this.waiting = worker;
        worker.become('installed');
    }
    install() {
        this.startInstall();
        this.finishInstall();
    }
}

class FakeContainer extends EventTarget {
    constructor(registration, { controlled = true } = {}) {
        super();
        this.registration = registration;
        this.controller = controlled ? new FakeWorker('activated') : null;
    }
    async getRegistration() { return this.registration; }
}

/** A DotNetObjectReference stand-in recording the calls C# would get. */
function dotNet() {
    const calls = [];
    return { calls, invokeMethodAsync: (method, ...args) => { calls.push([method, ...args]); return Promise.resolve(); } };
}

const watch = (ref, container) => watchForUpdate(ref, 'OnUpdateReady', 'OnInstallFailed', container);

describe('watchForUpdate', () => {
    it('reports no service worker when the page has none', async () => {
        assert.equal(await watch(dotNet(), undefined), false);
        assert.equal(await watch(dotNet(), new FakeContainer(undefined)), false);
    });

    it('announces a build that is already waiting', async () => {
        const ref = dotNet();
        const reg = new FakeRegistration({ waiting: new FakeWorker('installed') });
        assert.equal(await watch(ref, new FakeContainer(reg)), true);
        assert.deepEqual(ref.calls, [['OnUpdateReady']]);
    });

    it('announces a build once it finishes installing, and only once', async () => {
        const ref = dotNet();
        const reg = new FakeRegistration();
        await watch(ref, new FakeContainer(reg));
        assert.deepEqual(ref.calls, []);
        reg.install();
        reg.install();
        assert.deepEqual(ref.calls, [['OnUpdateReady']]);
    });

    it('announces an install that was already under way when the page started', async () => {
        // updatefound fired before the page watched; the installing
        // worker's own statechange still reaches the chip.
        const ref = dotNet();
        const reg = new FakeRegistration();
        reg.startInstall();
        await watch(ref, new FakeContainer(reg));
        reg.finishInstall();
        assert.deepEqual(ref.calls, [['OnUpdateReady']]);
    });

    it('stays quiet on a first install, when no worker controls the page', async () => {
        // The first worker activates at once; there is nothing to update.
        const ref = dotNet();
        const reg = new FakeRegistration();
        await watch(ref, new FakeContainer(reg, { controlled: false }));
        reg.install();
        assert.deepEqual(ref.calls, []);
    });

    it('relays a failed install with its reason', async () => {
        const ref = dotNet();
        const container = new FakeContainer(new FakeRegistration());
        await watch(ref, container);
        container.dispatchEvent(new MessageEvent('message', { data: { type: 'INSTALL_FAILED', reason: 'QuotaExceededError' } }));
        container.dispatchEvent(new MessageEvent('message', { data: { type: 'something-else' } }));
        assert.deepEqual(ref.calls, [['OnInstallFailed', 'QuotaExceededError']]);
    });
});

describe('poll', () => {
    it('reports a build that started waiting without an event the page saw', async () => {
        // Each UpdateChecker tick re-checks reg.waiting.
        const ref = dotNet();
        const reg = new FakeRegistration();
        await watch(ref, new FakeContainer(reg));
        reg.waiting = new FakeWorker('installed');
        await poll(false);
        assert.deepEqual(ref.calls, [['OnUpdateReady']]);
        assert.equal(reg.updates, 0, 'no fetch without a new build on the host');
    });

    it('asks for the new worker while the host has a new build and none waits', async () => {
        // A failed or interrupted install is retried on every tick.
        const ref = dotNet();
        const reg = new FakeRegistration();
        await watch(ref, new FakeContainer(reg));
        await poll(true);
        await poll(true);
        assert.equal(reg.updates, 2);
        reg.onUpdate = () => { reg.waiting = new FakeWorker('installed'); };
        await poll(true);
        assert.deepEqual(ref.calls, [['OnUpdateReady']]);
        await poll(true);
        assert.equal(reg.updates, 3, 'not once a build waits');
    });

    it('does not retry an install that failed for lack of storage until the next launch', async () => {
        // Each try would download the whole build again only to fail.
        const container = new FakeContainer(new FakeRegistration());
        await watch(dotNet(), container);
        container.dispatchEvent(new MessageEvent('message', { data: { type: 'INSTALL_FAILED', reason: 'QuotaExceededError' } }));
        await poll(true);
        assert.equal(container.registration.updates, 0);

        // A dropped link is retried on the next tick.
        const retried = new FakeContainer(new FakeRegistration());
        await watch(dotNet(), retried);
        retried.dispatchEvent(new MessageEvent('message', { data: { type: 'INSTALL_FAILED', reason: 'TypeError' } }));
        await poll(true);
        assert.equal(retried.registration.updates, 1);
    });

    it('leaves an install under way alone', async () => {
        const reg = new FakeRegistration();
        await watch(dotNet(), new FakeContainer(reg));
        reg.startInstall();
        await poll(true);
        assert.equal(reg.updates, 0);
    });

    it('swallows an offline failure', async () => {
        const reg = new FakeRegistration();
        reg.update = () => Promise.reject(new TypeError('offline'));
        await watch(dotNet(), new FakeContainer(reg));
        await poll(true);
    });
});

describe('stopWatching', () => {
    it('stops every callback into C#', async () => {
        // Its DotNetObjectReference is being disposed.
        const ref = dotNet();
        const reg = new FakeRegistration();
        const container = new FakeContainer(reg);
        await watch(ref, container);
        const installing = reg.startInstall();
        stopWatching();
        reg.finishInstall();
        reg.install();
        container.dispatchEvent(new MessageEvent('message', { data: { type: 'INSTALL_FAILED', reason: 'TypeError' } }));
        await poll(true);
        assert.deepEqual(ref.calls, []);
        assert.equal(installing.state, 'installed');
    });

    it('drops a callback C# rejects instead of leaving it unhandled', async () => {
        const reg = new FakeRegistration({ waiting: new FakeWorker('installed') });
        const rejecting = { invokeMethodAsync: () => Promise.reject(new Error('disposed')) };
        let unhandled = 0;
        const onUnhandled = () => { unhandled++; };
        process.on('unhandledRejection', onUnhandled);
        await watch(rejecting, new FakeContainer(reg));
        await new Promise((resolve) => setImmediate(resolve));
        process.off('unhandledRejection', onUnhandled);
        assert.equal(unhandled, 0);
    });
});

describe('applyUpdate', () => {
    it('tells the waiting worker to take over and reloads once it has', async () => {
        const waiting = new FakeWorker('installed');
        const container = new FakeContainer(new FakeRegistration({ waiting }));
        await watch(dotNet(), container);
        let reloads = 0;
        assert.equal(applyUpdate(container, () => { reloads++; }), true);
        assert.deepEqual(waiting.messages, [{ type: 'SKIP_WAITING' }]);
        assert.equal(reloads, 0, 'not before the new worker controls the page');
        container.dispatchEvent(new Event('controllerchange'));
        container.dispatchEvent(new Event('controllerchange'));
        assert.equal(reloads, 1);
    });

    it('does nothing when no build is waiting', async () => {
        const container = new FakeContainer(new FakeRegistration());
        await watch(dotNet(), container);
        let reloads = 0;
        assert.equal(applyUpdate(container, () => { reloads++; }), false);
        container.dispatchEvent(new Event('controllerchange'));
        assert.equal(reloads, 0, 'another window taking over never reloads this one');
    });
});

describe('requestPersistentStorage', () => {
    it('reports storage the browser already keeps without asking again', async () => {
        let asked = 0;
        const storage = { persisted: async () => true, persist: async () => { asked++; return true; } };
        assert.equal(await requestPersistentStorage(storage), 'persistent');
        assert.equal(asked, 0);
    });

    it('asks once and reports the answer', async () => {
        assert.equal(await requestPersistentStorage({ persisted: async () => false, persist: async () => true }),
            'persistent');
        assert.equal(await requestPersistentStorage({ persisted: async () => false, persist: async () => false }),
            'best-effort');
    });

    it('reports a browser without the API or one that throws as unsupported', async () => {
        assert.equal(await requestPersistentStorage(undefined), 'unsupported');
        assert.equal(await requestPersistentStorage({}), 'unsupported');
        assert.equal(await requestPersistentStorage({ persist: async () => { throw new Error('nope'); } }),
            'unsupported');
    });
});

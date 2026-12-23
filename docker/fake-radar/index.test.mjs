// Tests for the plugin shim's lifecycle against a fake signalk-server app:
// only the latest start registers the provider and pumps, however
// start and stop interleave with the async provider import.
//   node --test docker/fake-radar/index.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const fakeRadarPlugin = require('./index.js');

function fakeApp() {
    const calls = { register: 0, unRegister: 0, cleanup: 0, errors: [], status: [] };
    const app = {
        getSelfPath: () => undefined,
        handleMessage: () => {},
        setPluginStatus: (m) => calls.status.push(m),
        setPluginError: (m) => calls.errors.push(m),
        radarApi: {
            register: () => { calls.register++; },
            unRegister: () => { calls.unRegister++; },
        },
        binaryStreamManager: {
            emitData: () => {},
            cleanupStream: () => { calls.cleanup++; },
        },
    };
    return { app, calls };
}

// Lets the provider's dynamic import resolve and every start continue.
const settle = () => new Promise((resolve) => setTimeout(resolve, 50));

// FAKE_RADAR=1 (plus `extra`) for the test, the environment restored after it.
function withEnv(fn, extra = {}) {
    const env = { FAKE_RADAR: '1', FAKE_RADAR_POWER: undefined, ...extra };
    const saved = {};
    for (const [k, v] of Object.entries(env)) {
        saved[k] = process.env[k];
        if (v === undefined) delete process.env[k];
        else process.env[k] = v;
    }
    return fn().finally(() => {
        for (const [k, v] of Object.entries(saved)) {
            if (v === undefined) delete process.env[k];
            else process.env[k] = v;
        }
    });
}

test('start, stop, start: only the latest start registers and pumps', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    try {
        plugin.start();
        plugin.stop();
        plugin.start();
        await settle();
        assert.equal(calls.register, 1);
        assert.deepEqual(calls.errors, []);
    } finally {
        plugin.stop();
    }
    assert.equal(calls.unRegister, 1, 'the one registered radar is torn down');
}));

test('a stop before the import resolves leaves nothing registered', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    plugin.start();
    plugin.stop();
    await settle();
    assert.equal(calls.register, 0);
}));

test('a second start without a stop replaces the running radar', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    try {
        plugin.start();
        await settle();
        plugin.start();
        await settle();
        assert.equal(calls.register, 2);
        assert.equal(calls.unRegister, 1, 'the first radar was torn down first');
    } finally {
        plugin.stop();
    }
    assert.equal(calls.unRegister, 2);
}));

test('the status names a radar that starts in standby', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    try {
        plugin.start();
        await settle();
        assert.match(calls.status.at(-1), /, started in standby$/);
    } finally {
        plugin.stop();
    }
}, { FAKE_RADAR_POWER: 'standby' }));

test('a transmitting radar\'s status says nothing about power', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    try {
        plugin.start();
        await settle();
        assert.doesNotMatch(calls.status.at(-1), /started in/);
    } finally {
        plugin.stop();
    }
}));

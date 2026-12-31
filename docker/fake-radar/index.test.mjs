// Tests for the plugin shim's lifecycle against a fake signalk-server app:
// only the latest start registers the provider and pumps, however
// start and stop interleave with the async provider import.
//   node --test docker/fake-radar/index.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { encodeCaptureHeader, encodeCaptureRecord } from './captureFile.mjs';
import { decodeRadarMessage } from './spokeDecoder.mjs';
import { encodeRadarMessage } from './spokeEncoder.mjs';

const require = createRequire(import.meta.url);
const fakeRadarPlugin = require('./index.js');

function fakeApp() {
    const calls = { register: 0, unRegister: 0, cleaned: [], errors: [], status: [] };
    const app = {
        getSelfPath: () => undefined,
        handleMessage: () => {},
        setPluginStatus: (m) => calls.status.push(m),
        setPluginError: (m) => calls.errors.push(m),
        radarApi: {
            register: (id, { methods }) => { calls.register++; calls.methods = methods; },
            unRegister: () => { calls.unRegister++; },
        },
        binaryStreamManager: {
            emitData: () => {},
            cleanupStream: (stream) => calls.cleaned.push(stream),
        },
    };
    return { app, calls };
}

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
        const superseded = plugin.started;
        plugin.stop();
        plugin.start();
        await Promise.all([superseded, plugin.started]);
        assert.equal(calls.register, 1);
        assert.deepEqual(await calls.methods.getRadars(), ['fake0']);
        assert.deepEqual(calls.errors, []);
    } finally {
        plugin.stop();
    }
    assert.equal(calls.unRegister, 1, 'the one registered radar is torn down');
    assert.deepEqual(calls.cleaned, ['radars/fake0']);
}));

test('a stop before the import resolves leaves nothing registered', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    plugin.start();
    plugin.stop();
    await plugin.started;
    assert.equal(calls.register, 0);
}));

test('a second start without a stop replaces the running radar', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    try {
        plugin.start();
        await plugin.started;
        plugin.start();
        await plugin.started;
        assert.equal(calls.register, 2);
        assert.equal(calls.unRegister, 1, 'the first radar was torn down first');
    } finally {
        plugin.stop();
    }
    assert.equal(calls.unRegister, 2);
}));

test('a start that fails is reported, not thrown', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    app.radarApi.register = () => { throw new Error('no radar API'); };
    const plugin = fakeRadarPlugin(app);
    try {
        plugin.start();
        await plugin.started;
        assert.deepEqual(calls.errors, ['Fake radar failed to start: no radar API']);
    } finally {
        plugin.stop();
    }
}));

test('the status names a radar that starts in standby', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    try {
        plugin.start();
        await plugin.started;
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
        await plugin.started;
        assert.doesNotMatch(calls.status.at(-1), /started in/);
    } finally {
        plugin.stop();
    }
}));

test('without FAKE_RADAR=1 the server keeps no radar', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    plugin.start();
    await plugin.started;
    plugin.stop();
    assert.equal(calls.register, 0);
    assert.match(calls.status.at(-1), /^Idle: set FAKE_RADAR=1/);
}, { FAKE_RADAR: undefined }));

test('a radar that is off says so', () => withEnv(async () => {
    const { app, calls } = fakeApp();
    const plugin = fakeRadarPlugin(app);
    try {
        plugin.start();
        await plugin.started;
        assert.match(calls.status.at(-1), /^Radar fake0: synthetic scene, started in off$/);
    } finally {
        plugin.stop();
    }
}, { FAKE_RADAR_POWER: 'off' }));

test('a running radar reads the own vessel and feeds the server\'s spoke stream and deltas', (t) => withEnv(async () => {
    t.mock.timers.enable({ apis: ['setInterval', 'Date'], now: 1_766_000_000_000 });
    let now = 0;
    t.mock.method(performance, 'now', () => now);
    const emitted = [];
    const deltas = [];
    const { app } = fakeApp();
    app.getSelfPath = (path) => (path === 'navigation.position' ? { value: { latitude: 43.25, longitude: -7.5 } } : undefined);
    app.binaryStreamManager.emitData = (stream, data) => emitted.push({ stream, data });
    app.handleMessage = (id, delta) => deltas.push({ id, delta });
    const plugin = fakeRadarPlugin(app);
    plugin.start();
    await plugin.started;
    now = 40;
    t.mock.timers.tick(40);
    plugin.stop();
    now = 80;
    t.mock.timers.tick(40);

    assert.equal(emitted.length, 1, 'stopped: nothing more is sent');
    assert.equal(emitted[0].stream, 'radars/fake0');
    const [spoke] = decodeRadarMessage(emitted[0].data).spokes;
    assert.deepEqual([spoke.lat, spoke.lon], [43.25, -7.5]);
    assert.equal(deltas[0].id, 'ona-fake-radar');
    assert.equal(deltas[0].delta.updates[0].values[0].path, 'radars.fake0.controls.power');
}));

test('a replay names its capture, its frames and a cut tail', async (t) => {
    const dir = mkdtempSync(join(tmpdir(), 'ona-capture-'));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const capture = join(dir, 'c.spokes');
    const frame = encodeRadarMessage({ spokes: [{ angle: 1, range: 1852, data: [3] }] });
    const whole = Buffer.concat([
        encodeCaptureHeader({ format: 1, radarId: 'r', capabilities: { spokesPerRevolution: 2048, maxSpokeLength: 512 } }),
        encodeCaptureRecord(0, frame),
    ]);
    // The log line about the recorded position.
    t.mock.method(console, 'log', () => {});
    for (const [bytes, note] of [[whole, ''], [Buffer.concat([whole, Buffer.alloc(3)]), ', truncated tail dropped']]) {
        writeFileSync(capture, bytes);
        await withEnv(async () => {
            const { app, calls } = fakeApp();
            const plugin = fakeRadarPlugin(app);
            try {
                plugin.start();
                await plugin.started;
                assert.equal(calls.status.at(-1), `Radar fake0: replaying ${capture} (1 frames${note})`);
            } finally {
                plugin.stop();
            }
        }, { FAKE_RADAR_CAPTURE: capture });
    }
    assert.match(console.log.mock.calls[0].arguments[0], /^\[ona-fake-radar\] replay: /);
});

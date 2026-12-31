// The pump's TCP feed (index.js), run as the container runs it.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import net from 'node:net';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

import { ATONS, buildAisTargets, CIRCLE_PERIOD_SEC, parseConfig, targetStateAt } from './scene.js';

const PUMP = fileURLToPath(new URL('./index.js', import.meta.url));
const TIMEOUT_MS = 10_000;

// Reads a client's deltas until `done(delta)` is true.
async function readUntil(port, done) {
    const socket = net.connect(port, '127.0.0.1');
    const signal = AbortSignal.timeout(TIMEOUT_MS);
    signal.addEventListener('abort', () => socket.destroy(new Error('pump sent too little')));
    try {
        for await (const line of createInterface({ input: socket, crlfDelay: Infinity })) {
            if (done(JSON.parse(line))) return;
        }
        assert.fail('pump closed the connection');
    } finally {
        socket.destroy();
    }
}

// Starts the pump on a port of its own and stops it, as `docker stop` does,
// after the test.
async function startPump(t, env) {
    const pump = spawn(process.execPath, [PUMP], {
        env: { ...process.env, FAKE_LISTEN_PORT: '0', FAKE_TICK_MS: '100', FAKE_AIS_RATE_HZ: '', ...env },
        stdio: ['ignore', 'pipe', 'inherit'],
    });
    t.after(async () => {
        const exited = once(pump, 'exit');
        pump.kill('SIGTERM');
        assert.deepEqual(await exited, [0, null], 'SIGTERM ends the pump by itself');
    });
    for await (const line of createInterface({ input: pump.stdout })) {
        const port = Number(/listening on .*:(\d+)$/.exec(line)?.[1]);
        if (!port) continue;
        pump.stdout.resume();
        return { pump, port };
    }
    assert.fail('the pump did not listen');
}

test('a client that connects after the first static send has every ship type by the next positions', async (t) => {
    const { port } = await startPump(t, { FAKE_AIS_COUNT: '7' });

    // The first client sees the first AIS send go by. It is told by a
    // position: what a client gets on connecting names the targets too.
    await readUntil(port, ({ context, updates }) => context.startsWith('vessels.urn:')
        && updates[0].values.some(({ path }) => path === 'navigation.position'));

    const typed = new Set();
    const positioned = new Set();
    await readUntil(port, ({ context, updates }) => {
        if (!context.startsWith('vessels.urn:')) return false;
        for (const { path } of updates[0].values) {
            if (path === 'design.aisShipType') typed.add(context);
            if (path === 'navigation.position') positioned.add(context);
        }
        return positioned.size === 7;
    });
    assert.deepEqual([...typed].sort(), [...positioned].sort());
});

/** The position in a delta, if it has one. */
const positionIn = ({ updates }) => updates[0].values.find(({ path }) => path === 'navigation.position')?.value;

test('every tick moves the own vessel and the targets on by its time and repeats the sea marks', async (t) => {
    const env = { FAKE_TICK_MS: '70', FAKE_AIS_COUNT: '1' };
    const { port } = await startPump(t, env);
    const cfg = parseConfig(env);
    const [target] = buildAisTargets(cfg);
    const tickAt = ({ latitude }) => {
        for (let tick = 1; tick <= 150; tick++) if (targetStateAt(cfg, target, tick * 0.07).latitude === latitude) return tick;
        return null;
    };
    const own = [], ais = [], marks = new Set();
    await readUntil(port, (delta) => {
        const at = positionIn(delta);
        if (delta.context.startsWith('atons.')) marks.add(delta.context);
        else if (at) (delta.context === 'vessels.self' ? own : ais).push(at);
        return own.length >= 3 && ais.length >= 3 && marks.size === ATONS.length;
    });
    const ticks = ais.map(tickAt);
    assert.deepEqual(ticks.slice(0, 3), [0, 1, 2].map(n => ticks[0] + n));
    // The own vessel's angle round the centre, 70 ms of a lap a tick.
    const angles = own.map(({ latitude, longitude }) => Math.atan2(latitude - cfg.centreLat, longitude - cfg.centreLon));
    assert.ok(Math.abs(angles[1] - angles[0] - 2 * Math.PI * 0.07 / CIRCLE_PERIOD_SEC) < 1e-6, `${angles}`);
});

test('AIS on a rate of its own, past a client that resets its connection', async (t) => {
    const { port } = await startPump(t, { FAKE_AIS_RATE_HZ: '20', FAKE_TICK_MS: '70', FAKE_TRACK_LOOPS: '1' });
    const rude = net.connect(port, '127.0.0.1');
    await once(rude, 'data');
    rude.resetAndDestroy();

    // Positions come 50 ms apart, and none with the own vessel's ticks between them.
    const cfg = parseConfig({});
    const [target] = buildAisTargets(cfg);
    const seen = [];
    await readUntil(port, (delta) => {
        if (delta.context.endsWith(target.mmsi) && positionIn(delta)) seen.push(positionIn(delta).latitude);
        return seen.length === 10;
    });
    const sends = Array.from({ length: 200 }, (_, i) => targetStateAt(cfg, target, (i + 1) / 20).latitude);
    const first = sends.indexOf(seen[0]);
    assert.ok(first >= 0, `${seen[0]}`);
    assert.deepEqual(seen, sends.slice(first, first + 10));
});

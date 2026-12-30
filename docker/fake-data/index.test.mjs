// The pump's TCP feed (index.js), run as the container runs it.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import net from 'node:net';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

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

test('AIS on a rate of its own, past a client that resets its connection', async (t) => {
    const { port } = await startPump(t, { FAKE_AIS_RATE_HZ: '20', FAKE_TICK_MS: '60000', FAKE_TRACK_LOOPS: '1' });
    const rude = net.connect(port, '127.0.0.1');
    await once(rude, 'data');
    rude.resetAndDestroy();

    // Positions come although the own vessel's tick is a minute off.
    let positions = 0;
    await readUntil(port, ({ context, updates }) => context.startsWith('vessels.urn:')
        && updates[0].values.some(({ path }) => path === 'navigation.position') && ++positions > 10);
});

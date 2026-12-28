// The pump's TCP feed (index.js), run as the container runs it.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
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

test('a client that connects after the first static send has every ship type by the next positions', async (t) => {
    const pump = spawn(process.execPath, [PUMP], {
        env: { ...process.env, FAKE_LISTEN_PORT: '0', FAKE_TICK_MS: '100', FAKE_AIS_COUNT: '7', FAKE_AIS_RATE_HZ: '' },
        stdio: ['ignore', 'pipe', 'inherit'],
    });
    t.after(() => pump.kill());
    let port;
    for await (const line of createInterface({ input: pump.stdout })) {
        port = Number(/listening on .*:(\d+)$/.exec(line)?.[1]);
        if (port) break;
    }
    pump.stdout.resume();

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

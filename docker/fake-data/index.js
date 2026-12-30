// Canned SignalK delta pump for OnaPlotter dev.
//
// Posts a vessel track (lat/lon circling a fixed centre), wind, depth,
// course-over-ground, a configurable set of AIS targets and a fixed set
// of AIS aids to navigation on a fixed loop. The scene itself (and its FAKE_* knobs) lives in scene.js;
// this file only runs the timers and the TCP fan-out. Deterministic
// from FAKE_SEED so the MOB / CPA / shallow scenarios are reproducible
// across runs and CI.
//
// Injection path: raw TCP on port 10111, newline-delimited SignalK
// delta JSON. signalk-server exposes this via a pipedProvider (see
// settings.json "fake-data-tcp") which wraps providers/tcp + liner
// + from_json. No auth - this is the standard input pattern for
// NMEA multiplexers / hardware feeds; HTTP writes require auth.

import net from 'node:net';
import {
    aisDeltas, atonDeltas, buildAisTargets, mulberry32, ownVesselDelta, parseConfig, staticDeltas,
} from './scene.js';

const cfg = parseConfig(process.env);
const rng = mulberry32(cfg.seed);
const targets = buildAisTargets(cfg);

// --- TCP server ---
// signalk-server's providers/tcp is a CLIENT - it connects to a
// remote host:port and reads newline-delimited SignalK JSON. We are
// that remote. Listen on FAKE_LISTEN_PORT; every connected
// client gets each tick's deltas written as a single newline per delta.
// In practice the only client is the signalk-server container, but
// the multi-client design lets a dev attach `nc` or `websocat` for
// debugging.
const clients = new Set();

const server = net.createServer((socket) => {
    clients.add(socket);
    socket.on('close', () => clients.delete(socket));
    socket.on('error', () => clients.delete(socket));
    console.log(`[fake-data] client connected (${clients.size} total)`);
    // signalk-server may connect after the first static send.
    for (const d of staticDeltas(targets, new Date().toISOString())) socket.write(toLine(d));
});
server.listen(cfg.listenPort, '0.0.0.0', () => {
    console.log(`[fake-data] listening on 0.0.0.0:${server.address().port}`);
});

function toLine(delta) {
    return JSON.stringify(delta) + '\n';
}

function sendDelta(delta) {
    const line = toLine(delta);
    for (const socket of clients) socket.write(line);
}

// Counts AIS sends from 0, whichever cadence drives them, so static data
// goes out on the first send and then every STATIC_EVERY_SENDS sends.
let aisSends = 0;

function sendAis(tSec) {
    for (const d of aisDeltas(cfg, targets, tSec, new Date().toISOString(), aisSends)) sendDelta(d);
    aisSends++;
}

// --- Main loop ---
const aisCadence = cfg.aisRateHz === null ? 'per tick' : `${cfg.aisRateHz} Hz`;
console.log(`[fake-data] starting (tick=${cfg.tickMs}ms, seed=${cfg.seed}, `
    + `ais=${targets.length} @ ${aisCadence}, trackLoops=${cfg.trackLoops || 'forever'})`);

let tick = 0;
setInterval(() => {
    tick++;
    const timestamp = new Date().toISOString();
    sendDelta(ownVesselDelta(cfg, tick, rng, timestamp));
    // The AtoNs on every tick: the server answers a new subscriber with
    // what it holds, so the chart has them as soon as it subscribes.
    for (const d of atonDeltas(cfg, timestamp)) sendDelta(d);
    if (cfg.aisRateHz === null) sendAis((tick * cfg.tickMs) / 1000);
}, cfg.tickMs);

if (cfg.aisRateHz !== null) {
    let aisTick = 0;
    setInterval(() => {
        aisTick++;
        sendAis(aisTick / cfg.aisRateHz);
    }, 1000 / cfg.aisRateHz);
}

// As the container's first process node gets no default for SIGTERM, and
// `docker stop` would wait its ten seconds out before killing the pump.
process.on('SIGTERM', () => process.exit(0));

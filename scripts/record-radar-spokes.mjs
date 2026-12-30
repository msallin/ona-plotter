#!/usr/bin/env node
// Records a radar's spoke stream from a Signal K server (mayara on the
// boat, or the fake radar) into a `.spokes` capture that the fake radar
// replays (docker/fake-radar/captureFile.mjs has the format).
//
// Usage:
//   SIGNALK_PASSWORD=secret node scripts/record-radar-spokes.mjs \
//        --server http://openplotter.local:3000 \
//        [--radar nav1034A] [--seconds 60] [--out FILE] [--user admin | --token JWT]
//
// The password comes from SIGNALK_PASSWORD, never the command line (where
// shell history and `ps` would keep it). --out defaults to
// docker/fake-radar/capture.spokes, which the fake radar replays and git
// ignores (*.spokes: a capture holds the boat's position). The capture is
// written to FILE.partial and renamed to FILE only when the recording
// succeeds, so a failed one never leaves a header-only file that would
// stop the fake radar from starting.
//
// It reads the radar list, the radar's info, /capabilities and /state
// (Radar API 3.4) plus the own position into the capture header, then
// opens /signalk/v2/api/vessels/self/radars/{id}/spokes and appends every
// binary frame verbatim with its arrival time. Each frame is also
// decoded (docker/fake-radar/spokeDecoder.mjs), so a damaged feed fails
// here rather than in a replay. Ctrl-C stops early and keeps what was
// recorded, if anything. Needs Node 22+ (built-in WebSocket).

import fs from 'node:fs';
import { fileURLToPath } from 'node:url';
import { encodeCaptureHeader, encodeCaptureRecord, CAPTURE_VERSION } from '../docker/fake-radar/captureFile.mjs';
import { decodeRadarMessage } from '../docker/fake-radar/spokeDecoder.mjs';
import { isEntryPoint } from './cliEntry.mjs';

const RADARS_PATH = '/signalk/v2/api/vessels/self/radars';
const USAGE = 'usage: [SIGNALK_PASSWORD=P] record-radar-spokes.mjs --server URL [--radar ID] [--seconds N] [--out FILE] [--user U | --token T]';

/** Where the fake radar looks for a capture, whatever the working directory. */
export const DEFAULT_OUT = fileURLToPath(new URL('../docker/fake-radar/capture.spokes', import.meta.url));

/**
 * Example: (['--server', 'http://boat:3000', '--user', 'admin'], { SIGNALK_PASSWORD: 's' })
 *       -> { server: 'http://boat:3000', seconds: 60, out: DEFAULT_OUT, user: 'admin', password: 's', ... }
 */
export function parseArgs(argv, env) {
    const opts = { server: null, radar: null, seconds: 60, out: DEFAULT_OUT, token: null, user: null, password: null };
    for (let i = 0; i < argv.length; i++) {
        const flag = argv[i];
        const value = argv[i + 1];
        const need = () => {
            if (value === undefined || value.startsWith('--')) throw new Error(`${flag} needs a value\n${USAGE}`);
            i++;
            return value;
        };
        switch (flag) {
            case '--server': opts.server = need().replace(/\/+$/, ''); break;
            case '--radar': opts.radar = need(); break;
            case '--seconds': {
                const raw = need();
                const n = Number(raw);
                if (!Number.isFinite(n) || n <= 0) throw new Error(`--seconds must be a positive number, got ${raw}`);
                opts.seconds = n;
                break;
            }
            case '--out': opts.out = need(); break;
            case '--token': opts.token = need(); break;
            case '--user': opts.user = need(); break;
            case '--password':
                throw new Error('--password is not accepted (shell history and ps keep it): set SIGNALK_PASSWORD instead');
            default: throw new Error(`unknown argument ${flag}\n${USAGE}`);
        }
    }
    if (!opts.server) throw new Error(`--server is required\n${USAGE}`);
    if (!/^https?:\/\//.test(opts.server)) throw new Error(`--server must be an http(s) URL, got ${opts.server}`);
    if (opts.user !== null) {
        const password = env.SIGNALK_PASSWORD ?? '';
        if (password === '') throw new Error('--user needs the password in SIGNALK_PASSWORD');
        opts.password = password;
    }
    return opts;
}

/**
 * Example: ('https://boat.local:3443', 'nav 1', 'abc')
 *       -> 'wss://boat.local:3443/signalk/v2/api/vessels/self/radars/nav%201/spokes?token=abc'
 */
export function spokeSocketUrl(server, radarId, token) {
    const u = new URL(`${RADARS_PATH}/${encodeURIComponent(radarId)}/spokes`, server);
    u.protocol = u.protocol === 'https:' ? 'wss:' : 'ws:';
    if (token) u.searchParams.set('token', token);
    return u.toString();
}

/**
 * Radar ids in a GET /radars body, in any of the shapes servers send:
 *   { version, radars: { id: {...} } }   (Radar API 3.4)
 *   { id: {...} }                        (dict)
 *   [ { id, ... } ]                      (array)
 */
export function radarIds(body) {
    let radars = body;
    if (body && typeof body === 'object' && !Array.isArray(body) && body.radars && typeof body.radars === 'object') {
        radars = body.radars;
    }
    if (Array.isArray(radars)) return radars.map(r => r?.id).filter(id => typeof id === 'string' && id !== '');
    if (radars && typeof radars === 'object') {
        return Object.entries(radars).filter(([, v]) => v && typeof v === 'object').map(([k]) => k);
    }
    return [];
}

/** The radar to record: the requested one (must exist), else the only / first. */
export function pickRadar(ids, requested) {
    if (ids.length === 0) throw new Error('the server lists no radars');
    if (requested === null) return ids[0];
    if (!ids.includes(requested)) throw new Error(`radar ${requested} is not listed (have: ${ids.join(', ')})`);
    return requested;
}

/**
 * Appends frames to a capture through `write`. Times are relative to
 * the first frame, so a replay starts sending at once.
 */
export class CaptureRecorder {
    constructor(write, now) {
        this.write = write;
        this.now = now;
        this.firstAt = null;
        this.frames = 0;
        this.spokes = 0;
        this.bytes = 0;
    }

    writeHeader(header) {
        this.write(encodeCaptureHeader({ format: CAPTURE_VERSION, ...header }));
    }

    /** Records one frame; throws when Ona's decoder cannot read it. */
    frame(bytes) {
        const at = this.now();
        if (this.firstAt === null) this.firstAt = at;
        const spokes = decodeRadarMessage(bytes).spokes.length;
        this.write(encodeCaptureRecord(Math.round(at - this.firstAt), bytes));
        this.frames++;
        this.spokes += spokes;
        this.bytes += bytes.length;
    }
}

/**
 * Runs `produce(write)` against `<out>.partial` and renames it to `out`
 * only when produce resolves; when it throws, the partial file is removed
 * and `out` (an earlier good capture, say) is left as it was.
 *
 * @param {string} out
 * @param {(write: (bytes: Uint8Array) => void) => Promise<void>} produce
 */
export async function writeCaptureAtomically(out, produce) {
    const partial = `${out}.partial`;
    const fd = fs.openSync(partial, 'w');
    let closed = false;
    try {
        await produce((bytes) => fs.writeSync(fd, bytes));
        fs.closeSync(fd);
        closed = true;
        fs.renameSync(partial, out);
    } catch (e) {
        if (!closed) fs.closeSync(fd);
        fs.rmSync(partial, { force: true });
        throw e;
    }
}

async function getJson(url, token, optional) {
    const res = await fetch(url, { headers: token ? { Authorization: `Bearer ${token}` } : {} });
    if (!res.ok) {
        if (optional) return undefined;
        throw new Error(`GET ${url}: HTTP ${res.status}`);
    }
    return res.json();
}

async function login(server, user, password) {
    const res = await fetch(`${server}/signalk/v1/auth/login`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ username: user, password }),
    });
    if (!res.ok) throw new Error(`login as ${user}: HTTP ${res.status}`);
    const body = await res.json();
    if (typeof body.token !== 'string') throw new Error(`login as ${user}: no token in the answer`);
    return body.token;
}

/** The command line: records what `argv` asks for, the spokes from a
 *  socket of the `Socket` class. */
export async function record(argv, env, Socket) {
    const opts = parseArgs(argv, env);
    const token = opts.user !== null ? await login(opts.server, opts.user, opts.password) : opts.token;
    const radarId = pickRadar(radarIds(await getJson(`${opts.server}${RADARS_PATH}`, token)), opts.radar);
    const base = `${opts.server}${RADARS_PATH}/${encodeURIComponent(radarId)}`;
    const info = await getJson(base, token, true);
    const capabilities = await getJson(`${base}/capabilities`, token);
    const state = await getJson(`${base}/state`, token, true);
    const position = await getJson(`${opts.server}/signalk/v1/api/vessels/self/navigation/position/value`, token, true);
    if (state?.status && state.status !== 'transmit') {
        console.warn(`radar ${radarId} is ${state.status}; frames arrive only while it transmits`);
    }

    let recorder = null;
    await writeCaptureAtomically(opts.out, async (write) => {
        recorder = new CaptureRecorder(write, () => performance.now());
        recorder.writeHeader({ radarId, recordedAt: new Date().toISOString(), source: opts.server, info, capabilities, state, position });
        await recordSocket(new Socket(spokeSocketUrl(opts.server, radarId, token)), opts.seconds, recorder);
    });
    console.log(`${opts.out}: ${recorder.frames} frames, ${recorder.spokes} spokes, ${recorder.bytes} bytes from radar ${radarId}`);
}

// Until the time is up, Ctrl+C or the server closes the socket.
async function recordSocket(ws, seconds, recorder) {
    ws.binaryType = 'arraybuffer';
    let failure = null;
    let interrupted;
    const done = new Promise((resolve) => {
        const stop = () => { ws.close(); resolve(); };
        const timer = setTimeout(stop, seconds * 1000);
        interrupted = () => { clearTimeout(timer); stop(); };
        process.once('SIGINT', interrupted);
        ws.addEventListener('message', (ev) => {
            if (typeof ev.data === 'string') return;
            try {
                recorder.frame(new Uint8Array(ev.data));
            } catch (e) {
                failure = new Error(`frame ${recorder.frames + 1} does not decode: ${e.message}`);
                clearTimeout(timer);
                stop();
            }
        });
        ws.addEventListener('close', (ev) => {
            clearTimeout(timer);
            if (ev.code !== 1000 && ev.code !== 1005) failure ??= new Error(`spoke socket closed: ${ev.code} ${ev.reason}`);
            resolve();
        });
        ws.addEventListener('error', () => { failure ??= new Error('spoke socket error'); });
    });
    await done;
    process.off('SIGINT', interrupted);
    if (failure) throw failure;
    if (recorder.frames === 0) throw new Error('no frames received; the replayer needs at least one');
}

if (isEntryPoint(import.meta.url)) {
    record(process.argv.slice(2), process.env, WebSocket).catch((e) => {
        console.error(e.message);
        process.exit(1);
    });
}

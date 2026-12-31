// Tests for scripts/record-radar-spokes.mjs: argument parsing, URL and
// radar-list handling, and that what it records is a capture the fake
// radar's replayer accepts and replays verbatim.
//   node --test scripts/__tests__/recordRadarSpokes.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import {
    CaptureRecorder, DEFAULT_OUT, parseArgs, pickRadar, radarIds, record, spokeSocketUrl, writeCaptureAtomically,
} from '../record-radar-spokes.mjs';
import { ReplayCursor, parseCapture } from '../../docker/fake-radar/captureFile.mjs';
import { encodeRadarMessage } from '../../docker/fake-radar/spokeEncoder.mjs';

test('parseArgs: defaults, every flag, and refusals', () => {
    assert.deepEqual(parseArgs(['--server', 'http://boat:3000//'], {}), {
        server: 'http://boat:3000', radar: null, seconds: 60, out: DEFAULT_OUT, token: null, user: null, password: null,
    });
    const env = { SIGNALK_PASSWORD: 'p' };
    const all = parseArgs(['--server', 'https://b', '--radar', 'nav1', '--seconds', '2.5', '--out', 'x.spokes', '--user', 'u'], env);
    assert.deepEqual([all.radar, all.seconds, all.out, all.user, all.password], ['nav1', 2.5, 'x.spokes', 'u', 'p']);
    assert.equal(parseArgs(['--server', 'http://b', '--token', 'T'], {}).token, 'T');
    // An ambient SIGNALK_PASSWORD without --user logs nobody in.
    assert.equal(parseArgs(['--server', 'http://b'], env).password, null);
    const refused = [
        [[], /--server is required/],
        [['--server'], /needs a value/],
        [['--server', '--radar'], /needs a value/],
        [['--server', 'boat:3000'], /http\(s\) URL/],
        [['--server', 'ftp://b?http://b'], /http\(s\) URL/],
        [['--server', 'http://b', '--seconds', '0'], /positive/],
        [['--server', 'http://b', '--seconds', 'x'], /positive/],
        [['--server', 'http://b', '--user', 'u'], /SIGNALK_PASSWORD/],
        [['--server', 'http://b', '--user', 'u', '--password', 'p'], /not accepted.*SIGNALK_PASSWORD/],
        [['--server', 'http://b', '--bogus', '1'], /unknown argument/],
    ];
    for (const [argv, reason] of refused) assert.throws(() => parseArgs(argv, {}), reason, argv.join(' '));
});

test('the default capture lands where the fake radar replays it, which git ignores', () => {
    assert.ok(DEFAULT_OUT.endsWith(path.join('docker', 'fake-radar', 'capture.spokes')), DEFAULT_OUT);
    assert.ok(path.isAbsolute(DEFAULT_OUT), 'independent of the working directory');
    const ignore = fs.readFileSync(new URL('../../.gitignore', import.meta.url), 'utf8').split('\n');
    assert.ok(ignore.includes('*.spokes'), 'captures are ignored repo-wide');
    assert.ok(ignore.includes('*.spokes.partial'));
});

function tempDir(t) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'ona-spokes-'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    return dir;
}

test('writeCaptureAtomically: a successful recording is renamed into place', async (t) => {
    const out = path.join(tempDir(t), 'capture.spokes');
    await writeCaptureAtomically(out, async (write) => {
        write(Uint8Array.of(1, 2));
        write(Uint8Array.of(3));
    });
    assert.deepEqual([...fs.readFileSync(out)], [1, 2, 3]);
    assert.equal(fs.existsSync(`${out}.partial`), false);
});

test('writeCaptureAtomically: a failed recording leaves no file and keeps the previous capture', async (t) => {
    const out = path.join(tempDir(t), 'capture.spokes');
    fs.writeFileSync(out, 'previous good capture');
    await assert.rejects(writeCaptureAtomically(out, async (write) => {
        write(Uint8Array.of(9, 9, 9)); // the header, then the socket fails
        throw new Error('no frames received');
    }), /no frames received/);
    assert.equal(fs.readFileSync(out, 'utf8'), 'previous good capture');
    assert.equal(fs.existsSync(`${out}.partial`), false);

    const fresh = path.join(path.dirname(out), 'fresh.spokes');
    await assert.rejects(writeCaptureAtomically(fresh, async () => { throw new Error('login failed'); }));
    assert.equal(fs.existsSync(fresh), false, 'no header-only capture for the fake radar to choke on');
});

test('spokeSocketUrl: ws over http, wss over https, id escaped, token as query', () => {
    assert.equal(spokeSocketUrl('http://localhost:3000', 'fake0', null),
        'ws://localhost:3000/signalk/v2/api/vessels/self/radars/fake0/spokes');
    assert.equal(spokeSocketUrl('https://boat.local:3443', 'nav 1', 'abc'),
        'wss://boat.local:3443/signalk/v2/api/vessels/self/radars/nav%201/spokes?token=abc');
});

test('radarIds reads every list shape; pickRadar picks or refuses', () => {
    assert.deepEqual(radarIds({ version: '3.4.0', radars: { a: { name: 'A' }, b: { name: 'B' } } }), ['a', 'b']);
    assert.deepEqual(radarIds({ a: {}, version: '1' }), ['a']);
    assert.deepEqual(radarIds([{ id: 'x' }, { name: 'no id' }, { id: '' }, null]), ['x']);
    assert.deepEqual(radarIds({ radars: 1, a: {} }), ['a']);
    assert.deepEqual(radarIds('no list'), []);
    assert.deepEqual(radarIds(null), []);
    assert.equal(pickRadar(['a', 'b'], null), 'a');
    assert.equal(pickRadar(['a', 'b'], 'b'), 'b');
    assert.throws(() => pickRadar([], null), /no radars/);
    assert.throws(() => pickRadar(['a'], 'c'), /not listed/);
});

// Real use: record a short feed, then hand the file to the replayer.
test('a recording parses as a capture and replays the same frames at the same cadence', () => {
    const chunks = [];
    let now = 5000;
    const rec = new CaptureRecorder((b) => chunks.push(Uint8Array.from(b)), () => now);
    rec.writeHeader({ radarId: 'nav1', recordedAt: '2026-12-20T00:00:00Z', capabilities: { spokesPerRevolution: 2048, maxSpokeLength: 512 } });
    const frames = [0, 1, 2].map(a => encodeRadarMessage({ spokes: [{ angle: a, range: 1852, data: [a, 9] }, { angle: a + 1, range: 1852, data: [1] }] }));
    rec.frame(frames[0]);
    now += 41.6;
    rec.frame(frames[1]);
    now += 40;
    rec.frame(frames[2]);
    assert.deepEqual([rec.frames, rec.spokes], [3, 6]);
    assert.equal(rec.bytes, frames.reduce((n, f) => n + f.length, 0));

    const capture = parseCapture(Uint8Array.from(Buffer.concat(chunks)));
    assert.equal(capture.header.format, 1);
    assert.deepEqual(capture.records.map(r => r.tMs), [0, 42, 82]);
    const cursor = new ReplayCursor(capture.records);
    assert.deepEqual(cursor.take(82).map(f => [...f]), frames.map(f => [...f]));
});

test('a frame Ona cannot decode stops the recording', () => {
    const rec = new CaptureRecorder(() => {}, () => 0);
    assert.throws(() => rec.frame(Uint8Array.of(0x12, 0x05, 0x08)), /ran off end/);
    assert.equal(rec.frames, 0);
});

// --- the whole command, against a server and a socket of the test's -------

const RADARS = 'http://boat/signalk/v2/api/vessels/self/radars';
const frameOf = angle => encodeRadarMessage({ spokes: [{ angle, range: 1852, data: [1] }] });

/** A Signal K server's answers by URL; a URL it lacks is a 404. */
function server(t, answers) {
    const asked = [];
    t.mock.method(globalThis, 'fetch', async (url, init) => {
        asked.push({ url, init });
        return url in answers ? Response.json(answers[url]) : new Response('', { status: 404 });
    });
    return asked;
}

const BOAT = {
    'http://boat/signalk/v1/auth/login': { token: 'jwt' },
    [RADARS]: { radars: { r1: {} } },
    [`${RADARS}/r1/capabilities`]: { spokesPerRevolution: 2048, maxSpokeLength: 512 },
};

/** A socket class; `play` is handed the socket once it is being read. */
function socketOf(play) {
    return class extends EventTarget {
        constructor(url) {
            super();
            this.url = url;
            this.closes = 0;
            setImmediate(() => play(this));
        }
        send(type, fields) {
            this.dispatchEvent(Object.assign(new Event(type), fields));
        }
        frame(bytes) {
            assert.equal(this.binaryType, 'arraybuffer', 'a Blob would have to be read first');
            this.send('message', { data: Uint8Array.from(bytes).buffer });
        }
        close() { this.closes++; }
    };
}

/** Records into a temp file with a fake clock for --seconds. */
function run(t, play, { argv = [], env = {} } = {}) {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    t.mock.method(console, 'log', () => {});
    t.mock.method(console, 'warn', () => {});
    const out = path.join(tempDir(t), 'c.spokes');
    let socket;
    const Socket = socketOf(ws => { socket = ws; play(ws, t); });
    const done = record(['--server', 'http://boat', '--out', out, ...argv], env, Socket);
    return { out, done, socket: () => socket };
}

test('record: logs in, puts what the server says into the header and keeps the binary frames until the time is up', async (t) => {
    const asked = server(t, {
        ...BOAT,
        [`${RADARS}/r1`]: { name: 'HALO' },
        [`${RADARS}/r1/state`]: { status: 'standby' },
        'http://boat/signalk/v1/api/vessels/self/navigation/position/value': { latitude: 52, longitude: 4 },
    });
    const { out, done, socket } = run(t, (ws) => {
        ws.send('message', { data: 'text is no spoke frame' });
        ws.frame(frameOf(1));
        ws.frame(frameOf(2));
        t.mock.timers.tick(4999);
        assert.equal(ws.closes, 0);
        ws.frame(frameOf(3));
        t.mock.timers.tick(1);
    }, { argv: ['--user', 'admin', '--seconds', '5'], env: { SIGNALK_PASSWORD: 'pw' } });
    await done;

    const { header, records } = parseCapture(Uint8Array.from(fs.readFileSync(out)));
    assert.deepEqual([header.radarId, header.source, header.info.name, header.state.status, header.position.latitude],
        ['r1', 'http://boat', 'HALO', 'standby', 52]);
    assert.equal(records.length, 3);
    assert.equal(socket().closes, 1);
    assert.deepEqual(asked[0].init, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"username":"admin","password":"pw"}',
    });
    assert.equal(asked[1].init.headers.Authorization, 'Bearer jwt');
    assert.equal(socket().url, 'ws://boat/signalk/v2/api/vessels/self/radars/r1/spokes?token=jwt');
    assert.match(console.warn.mock.calls[0].arguments[0], /r1 is standby/);
    assert.match(console.log.mock.calls[0].arguments[0], /: 3 frames, 3 spokes, \d+ bytes from radar r1$/);
});

test('record: what the server does not have is left out of the header, and Ctrl+C keeps what came', async (t) => {
    const asked = server(t, BOAT);
    const listeners = process.listenerCount('SIGINT');
    const { out, done, socket } = run(t, (ws) => {
        ws.frame(frameOf(1));
        process.emit('SIGINT');
    });
    await done;
    t.mock.timers.tick(60_000);
    assert.equal(socket().closes, 1, 'at once, and the clock no longer runs');

    const { header } = parseCapture(Uint8Array.from(fs.readFileSync(out)));
    assert.deepEqual(Object.keys(header).sort(), ['capabilities', 'format', 'radarId', 'recordedAt', 'source']);
    assert.deepEqual(asked[0].init.headers, {});
    assert.equal(process.listenerCount('SIGINT'), listeners);
});

test('record: a server that closes the socket normally ends the recording', async (t) => {
    server(t, { ...BOAT, [`${RADARS}/r1/state`]: { status: 'transmit' } });
    const { out, done } = run(t, (ws) => {
        ws.frame(frameOf(1));
        ws.send('close', { code: 1000 });
    });
    await done;
    assert.ok(fs.existsSync(out));
    assert.equal(console.warn.mock.callCount(), 0, 'the radar transmits');
});

for (const [what, play, reason] of [
    ['a frame that does not decode', ws => { ws.frame(frameOf(1)); ws.frame([0x12, 0x05, 0x08]); }, /^frame 2 does not decode: /],
    ['a socket that drops', ws => ws.send('close', { code: 1006, reason: 'gone' }), /^spoke socket closed: 1006 gone$/],
    ['a socket that fails', ws => { ws.send('error'); ws.send('close', { code: 1006, reason: '' }); }, /^spoke socket error$/],
    ['a socket with no frames', ws => ws.send('close', { code: 1005 }), /^no frames received/],
]) {
    test(`record: ${what} fails and leaves no capture`, async (t) => {
        server(t, BOAT);
        const { out, done } = run(t, play);
        await assert.rejects(done, { message: reason });
        assert.deepEqual(fs.readdirSync(path.dirname(out)), []);
    });
}

for (const [what, answers, reason] of [
    ['a refused login', { 'http://boat/signalk/v1/auth/login': undefined }, /^login as admin: HTTP 404$/],
    ['a login without a token', { 'http://boat/signalk/v1/auth/login': {} }, /^login as admin: no token/],
    ['no capabilities', { [`${RADARS}/r1/capabilities`]: undefined }, /\/r1\/capabilities: HTTP 404$/],
]) {
    test(`record: ${what} ends it before a file is written`, async (t) => {
        const all = { ...BOAT, ...answers };
        server(t, Object.fromEntries(Object.entries(all).filter(([, body]) => body !== undefined)));
        const { out, done } = run(t, () => assert.fail('no socket is opened'),
            { argv: ['--user', 'admin'], env: { SIGNALK_PASSWORD: 'pw' } });
        await assert.rejects(done, { message: reason });
        assert.deepEqual(fs.readdirSync(path.dirname(out)), []);
    });
}

test('CLI: a wrong command line exits 1 with the reason', () => {
    const script = fileURLToPath(new URL('../record-radar-spokes.mjs', import.meta.url));
    const { status, stderr } = spawnSync(process.execPath, [script], { encoding: 'utf8' });
    assert.equal(status, 1);
    assert.match(stderr, /^--server is required\n/);
});

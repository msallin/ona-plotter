// Tests for scripts/record-radar-spokes.mjs: argument parsing, URL and
// radar-list handling, and that what it records is a capture the fake
// radar's replayer accepts and replays verbatim.
//   node --test scripts/__tests__/recordRadarSpokes.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {
    CaptureRecorder, DEFAULT_OUT, parseArgs, pickRadar, radarIds, spokeSocketUrl, writeCaptureAtomically,
} from '../record-radar-spokes.mjs';
import { ReplayCursor, parseCapture } from '../../docker/fake-radar/captureFile.mjs';
import { encodeRadarMessage } from '../../docker/fake-radar/spokeEncoder.mjs';

test('parseArgs: defaults, every flag, and refusals', () => {
    assert.deepEqual(parseArgs(['--server', 'http://boat:3000/'], {}), {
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
    assert.deepEqual(radarIds([{ id: 'x' }, { name: 'no id' }, null]), ['x']);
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

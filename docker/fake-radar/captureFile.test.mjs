// Tests for the .spokes capture format and the replay cursor.
//   node --test docker/fake-radar/captureFile.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
    CAPTURE_MAGIC, ReplayCursor, encodeCaptureHeader, encodeCaptureRecord, parseCapture,
} from './captureFile.mjs';

const CAPS = { spokesPerRevolution: 2048, maxSpokeLength: 512 };
const HEADER = { format: 1, radarId: 'nav1', recordedAt: '2026-12-20T10:00:00.000Z', capabilities: CAPS };

function concat(...parts) {
    const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
    let o = 0;
    for (const p of parts) { out.set(p, o); o += p.length; }
    return out;
}

function capture(header, records) {
    return concat(encodeCaptureHeader(header), ...records.map(([t, f]) => encodeCaptureRecord(t, Uint8Array.from(f))));
}

test('header and records round-trip', () => {
    const bytes = capture(HEADER, [[0, [1, 2]], [40, []], [80, [9]]]);
    const c = parseCapture(bytes);
    assert.deepEqual(c.header, HEADER);
    assert.equal(c.truncated, false);
    assert.deepEqual(c.records.map(r => [r.tMs, [...r.frame]]), [[0, [1, 2]], [40, []], [80, [9]]]);
});

test('the documented preamble layout', () => {
    const bytes = encodeCaptureHeader({ format: 1 });
    assert.equal(new TextDecoder().decode(bytes.subarray(0, 8)), CAPTURE_MAGIC);
    assert.equal(Buffer.from(bytes.subarray(8, 16)).toString('hex'), '01000000' + '0c000000');
    assert.equal(new TextDecoder().decode(bytes.subarray(16)), '{"format":1}');
});

test('a partial last record is dropped and reported, the rest kept', () => {
    const whole = capture(HEADER, [[0, [1]], [40, [2, 3, 4]]]);
    for (const cut of [1, 4, 8, 9]) {
        const c = parseCapture(whole.subarray(0, whole.length - cut));
        assert.equal(c.truncated, true, `cut ${cut}`);
        assert.equal(c.records.length, 1, `cut ${cut}`);
    }
});

test('files the replayer cannot use are refused with a reason', () => {
    const good = capture(HEADER, [[0, [1]]]);
    const wrongMagic = good.slice(); wrongMagic[0] = 0x58;
    const wrongVersion = good.slice(); wrongVersion[8] = 2;
    const cases = [
        [new Uint8Array(3), /too short/],
        [good.slice(0, 16), /past the end/],
        [wrongMagic, /not a ONASPOKE file/],
        [wrongVersion, /version 2/],
        [encodeCaptureHeader(HEADER), /no complete record/],
        [capture({ ...HEADER, radarId: '' }, [[0, [1]]]), /no radarId/],
        [capture({ ...HEADER, radarId: 7 }, [[0, [1]]]), /no radarId/],
        [capture({ ...HEADER, capabilities: { spokesPerRevolution: 0, maxSpokeLength: 512 } }, [[0, [1]]]), /capabilities/],
        [capture({ ...HEADER, capabilities: { spokesPerRevolution: 2048, maxSpokeLength: 0 } }, [[0, [1]]]), /capabilities/],
        [capture({ ...HEADER, capabilities: null }, [[0, [1]]]), /capabilities/],
        [capture({ radarId: 'x' }, [[0, [1]]]), /capabilities/],
        ...[[], null, 'text'].map((header) => [capture(header, [[0, [1]]]), /JSON object/]),
        [capture(HEADER, [[50, [1]], [10, [2]]]), /back in time/],
    ];
    for (const [bytes, reason] of cases) assert.throws(() => parseCapture(bytes), reason);

    const notJson = good.slice(); notJson[16] = 0x7d; // '}' where '{' was
    assert.throws(() => parseCapture(notJson), /not JSON/);
    const notUtf8 = good.slice(); notUtf8[good.indexOf(0x6e, 16)] = 0xff; // the first 'n'
    assert.throws(() => parseCapture(notUtf8), /not JSON/);
    const longHeader = good.slice(); longHeader[12] = 0xff; longHeader[13] = 0xff;
    assert.throws(() => parseCapture(longHeader), /past the end/);
});

test('record times must fit a uint32', () => {
    assert.throws(() => encodeCaptureRecord(-1, new Uint8Array()), RangeError);
    assert.throws(() => encodeCaptureRecord(2 ** 32, new Uint8Array()), RangeError);
    assert.throws(() => encodeCaptureRecord(1.5, new Uint8Array()), RangeError);
    assert.doesNotThrow(() => encodeCaptureRecord(2 ** 32 - 1, new Uint8Array()));
});

const rec = (tMs, id) => ({ tMs, frame: Uint8Array.of(id) });
const ids = (frames) => frames.map(f => f[0]);

test('replay sends each frame at its recorded time', () => {
    const cursor = new ReplayCursor([rec(0, 1), rec(40, 2), rec(80, 3)]);
    assert.deepEqual(ids(cursor.take(0)), [1]);
    assert.deepEqual(ids(cursor.take(39)), []);
    assert.deepEqual(ids(cursor.take(40)), [2]);
    assert.deepEqual(ids(cursor.take(100)), [3]);
});

test('replay loops one median gap after the last frame', () => {
    // Gaps 40, 200, 40: median 40, so the loop is 280 + 40 = 320 ms.
    const cursor = new ReplayCursor([rec(0, 1), rec(40, 2), rec(240, 3), rec(280, 4)]);
    assert.deepEqual(ids(cursor.take(280)), [1, 2, 3, 4]);
    assert.deepEqual(ids(cursor.take(319)), []);
    assert.deepEqual(ids(cursor.take(320)), [1]);
    assert.deepEqual(ids(cursor.take(360)), [2]);
});

test('a single-frame capture repeats every 100 ms', () => {
    const cursor = new ReplayCursor([rec(0, 7)]);
    assert.deepEqual(ids(cursor.take(0)), [7]);
    assert.deepEqual(ids(cursor.take(99)), []);
    assert.deepEqual(ids(cursor.take(100)), [7]);
});

test('a long stall sends at most one loop, then resumes on the cadence', () => {
    const cursor = new ReplayCursor([rec(0, 1), rec(10, 2)]); // loop 20 ms
    const burst = cursor.take(10_000);
    assert.ok(burst.length <= 2, `burst of ${burst.length}`);
    // Then the recorded cadence again: two frames per 20 ms loop.
    let sent = 0;
    for (let t = 10_001; t <= 10_100; t++) sent += cursor.take(t).length;
    assert.ok(sent >= 9 && sent <= 11, `sent ${sent} in 100 ms`);
});

test('an empty record list is refused', () => {
    assert.throws(() => new ReplayCursor([]), /no records/);
});

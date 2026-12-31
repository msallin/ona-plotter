// Round-trip tests: spokeEncoder.mjs against spokeDecoder.mjs, in both
// directions, and what the decoder does with fields it does not know and with
// damaged frames.
//   node --test docker/fake-radar/spokeEncoder.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { encodeRadarMessage, relocateSpokes, varintLength } from './spokeEncoder.mjs';
import { decodeRadarMessage } from './spokeDecoder.mjs';

// Seeded PRNG (mulberry32) so a fuzz failure reproduces.
function mulberry32(a) {
    return function () {
        let t = (a += 0x6D2B79F5);
        t = Math.imul(t ^ (t >>> 15), t | 1);
        t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}

function decoded(bytes) {
    return decodeRadarMessage(bytes).spokes.map(s => ({
        angle: s.angle, bearing: s.bearing, range: s.range, data: [...s.data], lat: s.lat, lon: s.lon,
    }));
}

// What the decoder yields for an encoder input: time is skipped, null
// optionals read as undefined, absent implicit fields as their default.
function expected(s) {
    return {
        angle: s.angle ?? 0,
        bearing: s.bearing ?? undefined,
        range: s.range ?? 0,
        data: [...(s.data ?? [])],
        lat: s.lat ?? undefined,
        lon: s.lon ?? undefined,
    };
}

function hex(bytes) {
    return Buffer.from(bytes).toString('hex');
}

test('encodes the documented example byte for byte', () => {
    const bytes = encodeRadarMessage({ spokes: [{ angle: 1, range: 300, data: [7] }] });
    assert.equal(hex(bytes), '1208' + '0801' + '18ac02' + '2a0107');
});

test('an empty message is zero bytes and decodes to no spokes', () => {
    const bytes = encodeRadarMessage({ spokes: [] });
    assert.equal(bytes.length, 0);
    assert.deepEqual(decoded(bytes), []);
});

test('proto3 defaults are left out; set optionals are written even when zero', () => {
    // angle 0, range 0 and empty data are implicit-presence defaults.
    assert.equal(hex(encodeRadarMessage({ spokes: [{ angle: 0, range: 0, data: [] }] })), '1200');
    assert.equal(hex(encodeRadarMessage({ spokes: [{ angle: 0, bearing: null, range: 0, time: null, data: [], lat: null, lon: null }] })), '1200');
    // bearing 0, lat 0 and lon 0 are explicitly set and must survive.
    const bytes = encodeRadarMessage({ spokes: [{ angle: 0, bearing: 0, range: 0, data: [], lat: 0, lon: 0 }] });
    assert.deepEqual(decoded(bytes), [{ angle: 0, bearing: 0, range: 0, data: [], lat: 0, lon: 0 }]);
});

test('uint32 boundaries round-trip, including values past 28 bits', () => {
    for (const v of [0, 1, 127, 128, 16383, 16384, 2 ** 28 - 1, 2 ** 28, 2 ** 31, 0xFFFFFFFF]) {
        const bytes = encodeRadarMessage({ spokes: [{ angle: v, bearing: v, range: v, data: [1] }] });
        assert.deepEqual(decoded(bytes), [{ angle: v, bearing: v, range: v, data: [1], lat: undefined, lon: undefined }], `value ${v}`);
    }
});

test('time is written as a uint64 varint the decoder skips cleanly', () => {
    const now = 1_766_000_000_000; // a 2025 epoch-ms value, > 2^32
    for (const time of [0, now, Number.MAX_SAFE_INTEGER, 0xFFFFFFFFFFFFFFFFn]) {
        const bytes = encodeRadarMessage({ spokes: [{ angle: 5, time, range: 9, data: [3, 4] }] });
        assert.deepEqual(decoded(bytes), [{ angle: 5, bearing: undefined, range: 9, data: [3, 4], lat: undefined, lon: undefined }]);
    }
    // Field 4, a number and a bigint alike.
    const timed = (time) => hex(encodeRadarMessage({ spokes: [{ angle: 0, range: 0, time, data: [] }] }));
    assert.equal(timed(300), '1203' + '20ac02');
    for (const time of [0, 127, 128, 300, now]) assert.equal(timed(BigInt(time)), timed(time), `time ${time}`);
    assert.equal(varintLength(0xFFFFFFFFFFFFFFFFn), 10);
    assert.equal(varintLength(now), 6);
});

test('doubles keep every bit, signs and extremes included', () => {
    for (const d of [-0, 1e-300, -90, 90, 47.12345678901234, -179.99999999, Number.MAX_VALUE]) {
        const [s] = decoded(encodeRadarMessage({ spokes: [{ angle: 1, range: 1, data: [1], lat: d, lon: -d }] }));
        assert.ok(Object.is(s.lat, d), `lat ${d}`);
        assert.ok(Object.is(s.lon, -d), `lon ${-d}`);
    }
});

test('Uint8Array and plain-array data encode identically', () => {
    const a = encodeRadarMessage({ spokes: [{ angle: 3, range: 10, data: [0, 255, 7] }] });
    const b = encodeRadarMessage({ spokes: [{ angle: 3, range: 10, data: Uint8Array.of(0, 255, 7) }] });
    assert.equal(hex(a), hex(b));
});

test('values the wire cannot carry throw instead of encoding wrongly', () => {
    const bad = [
        { angle: -1, range: 1, data: [] },
        { angle: 1.5, range: 1, data: [] },
        { angle: 2 ** 32, range: 1, data: [] },
        { angle: 1, bearing: -3, range: 1, data: [] },
        { angle: 1, range: NaN, data: [] },
        { angle: 1, range: 1, data: [256] },
        { angle: 1, range: 1, data: [-1] },
        { angle: 1, range: 1, time: -1, data: [] },
        { angle: 1, range: 1, time: 2 ** 60, data: [] },
        { angle: 1, range: 1, time: -1n, data: [] },
        { angle: 1, range: 1, time: 2n ** 64n, data: [] },
        { angle: 1, range: 1, data: [], lat: '47' },
    ];
    for (const s of bad) assert.throws(() => encodeRadarMessage({ spokes: [s] }), /radar encoder/, String(Object.entries(s)));
});

// Seeded fuzz over realistic frames: decode(encode(x)) == x, and for
// frames without time encode(decode(bytes)) == bytes.
test('fuzz: both round-trip directions hold for random frames', () => {
    const rng = mulberry32(20261220);
    const pick = (n) => Math.floor(rng() * n);
    for (let iter = 0; iter < 300; iter++) {
        const spokes = [];
        const count = pick(40);
        for (let i = 0; i < count; i++) {
            const len = pick(3) === 0 ? 0 : pick(1025);
            const data = new Uint8Array(len);
            for (let j = 0; j < len; j++) data[j] = pick(256);
            spokes.push({
                angle: pick(3) === 0 ? 0 : pick(8192),
                bearing: pick(2) ? pick(8192) : undefined,
                range: pick(4) === 0 ? 0 : pick(100_000),
                time: pick(2) ? 1_766_000_000_000 + pick(1e9) : undefined,
                data,
                lat: pick(2) ? (rng() - 0.5) * 180 : undefined,
                lon: pick(2) ? (rng() - 0.5) * 360 : undefined,
            });
        }
        const bytes = encodeRadarMessage({ spokes });
        assert.deepEqual(decoded(bytes), spokes.map(expected), `iteration ${iter}`);

        const untimed = encodeRadarMessage({ spokes: spokes.map(s => ({ ...s, time: undefined })) });
        const reencoded = encodeRadarMessage(decodeRadarMessage(untimed));
        assert.equal(hex(reencoded), hex(untimed), `iteration ${iter}: encode(decode(bytes)) differs`);
    }
});

// The shape mayara sends: a frame of consecutive spokes at full length.
test('a realistic 32-spoke frame round-trips', () => {
    const spokes = [];
    for (let a = 1000; a < 1032; a++) {
        const data = new Uint8Array(512).map((_, i) => (i * a) % 16);
        spokes.push({ angle: a, bearing: (a + 300) % 2048, range: 3704, time: 1_766_000_000_123, data, lat: 43.2, lon: -7.6 });
    }
    assert.deepEqual(decoded(encodeRadarMessage({ spokes })), spokes.map(expected));
});

test('the decoder skips fields it does not know, at the top and in a spoke', () => {
    const spoke = encodeRadarMessage({ spokes: [{ angle: 1, range: 300, data: [7] }] }).subarray(2);
    // A varint field (9), a 32-bit field (10), a bytes field (11) and a
    // 64-bit field (12).
    const unknown = [9 << 3, 0x96, 0x01, (10 << 3) | 5, 1, 2, 3, 4, (11 << 3) | 2, 1, 9, (12 << 3) | 1, 1, 2, 3, 4, 5, 6, 7, 8];
    const frame = Uint8Array.from([...unknown, (2 << 3) | 2, unknown.length + spoke.length, ...unknown, ...spoke]);
    assert.deepEqual(decoded(frame), [expected({ angle: 1, range: 300, data: [7] })]);
});

test('the decoder throws on a damaged frame', () => {
    const frame = encodeRadarMessage({ spokes: [{ angle: 1, range: 300, data: [7, 8, 9], lat: 1, lon: 2 }] });
    for (let length = 1; length < frame.length; length++) {
        assert.throws(() => decodeRadarMessage(frame.subarray(0, length)), /ran off end/, `cut to ${length}`);
    }
    assert.throws(() => decodeRadarMessage(Uint8Array.of(...new Array(10).fill(0xFF), 1)), /varint > 10 bytes/);
    assert.throws(() => decodeRadarMessage(Uint8Array.of((3 << 3) | 3)), /unknown wire type 3/);
});

test('relocateSpokes rewrites only lat and lon, in place', () => {
    const spokes = [
        // The pixels read like a lat field of their own.
        { angle: 1, bearing: 7, range: 300, time: 1_766_000_000_000, data: [49, 2, 3, 4, 5, 6, 7, 8, 9], lat: 52.1, lon: 4.3 },
        { angle: 2, range: 300, data: [4] }, // no position: stays without
        { angle: 3, range: 300, data: [5], lat: -0, lon: 180 },
    ];
    const frame = encodeRadarMessage({ spokes });
    const length = frame.length;
    assert.equal(relocateSpokes(frame, 43.2, -7.6), 4);
    const out = decodeRadarMessage(frame).spokes;
    assert.deepEqual(out.map(s => [s.lat, s.lon]), [[43.2, -7.6], [undefined, undefined], [43.2, -7.6]]);
    assert.equal(frame.length, length);
    // Every byte outside the four doubles is as the encoder wrote it.
    const relocated = spokes.map(s => (s.lat === undefined ? s : { ...s, lat: 43.2, lon: -7.6 }));
    assert.deepEqual(frame, encodeRadarMessage({ spokes: relocated }));
});

test('relocateSpokes skips fields it does not know and stops at a damaged frame', () => {
    // An unknown varint field (9) and a 32-bit field (10) inside the spoke,
    // and an unknown top-level varint field (3), all skipped.
    const spoke = encodeRadarMessage({ spokes: [{ angle: 1, range: 1, data: [], lat: 1, lon: 2 }] }).subarray(2);
    const extra = [9 << 3, 0x96, 0x01, (10 << 3) | 5, 1, 2, 3, 4];
    const body = [...extra, ...spoke];
    const frame = Uint8Array.from([3 << 3, 5, (2 << 3) | 2, body.length, ...body]);
    assert.equal(relocateSpokes(frame, 10, 20), 2);
    const tail = new DataView(frame.buffer, frame.length - 18);
    assert.equal(tail.getFloat64(1, true), 10);
    assert.equal(tail.getFloat64(10, true), 20);

    const good = encodeRadarMessage({ spokes: [{ angle: 1, range: 1, data: [], lat: 1, lon: 2 }] });
    assert.doesNotThrow(() => relocateSpokes(good.slice(0, good.length - 4), 10, 20));
    assert.equal(relocateSpokes(Uint8Array.from([0xFF]), 0, 0), 0);
    assert.equal(relocateSpokes(new Uint8Array(0), 0, 0), 0);
});

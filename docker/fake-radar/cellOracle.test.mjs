// Tests for the cell oracle (cellOracle.mjs): its single-ray reader
// returns radarPaint.js's own cell reduction, a recording names each reset
// and wedge in the format RadarCaptureOracleTests reads, the edge capture
// is what it says, and the committed fixtures are what the JS paints
// today, so a change to the JS paint rules fails here until the fixtures
// are regenerated (and the C# port then has to follow).
//   node --test docker/fake-radar/cellOracle.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import zlib from 'node:zlib';
import { encodeCaptureHeader, encodeCaptureRecord, parseCapture } from './captureFile.mjs';
import { encodeRadarMessage } from './spokeEncoder.mjs';
import {
    EDGE_DROPPED_FRAMES, EDGE_EXACT_GAPS, EDGE_KEEP_EVERY, EDGE_RANGE_CHANGE_FRAME, EDGE_TIE_BYTES, EDGE_TIE_FROM_FRAME,
    NO_ECHO, cellReader, deriveEdgeCapture, fnv1a, oracleFiles, recordOracle,
} from './cellOracle.mjs';

const { decodeRadarMessage } = await import('../../OnaPlotter/wwwroot/js/radarProtobuf.js');

const FIXTURES = new URL('../../OnaPlotter.Tests/fixtures/radar/', import.meta.url);
const readGz = (name) => zlib.gunzipSync(fs.readFileSync(new URL(name, FIXTURES)));

// The paint tests' legend: 0 none, 1-2 weak blue, 3 green, 4 red,
// 5 border, 6 doppler, 7 history.
const LEGEND = {
    mediumReturn: 3,
    pixels: [
        { type: 'normal', color: '#00000000' },
        { type: 'normal', color: '#0000ffff' },
        { type: 'normal', color: '#0000c0ff' },
        { type: 'normal', color: '#00ff00ff' },
        { type: 'normal', color: '#ff0000ff' },
        { type: 'targetBorder', color: '#ffffffff' },
        { type: 'dopplerApproaching', color: '#ff00ffff' },
        { type: 'history', color: '#808080ff' },
    ],
};
const RED = 0xff0000ff;
const WHITE = 0xffffffff;
const BLUE = 0xffff0000;
const NONE = NO_ECHO;

const cells = (len, entries = {}) => {
    const d = new Uint8Array(len);
    for (const [i, v] of Object.entries(entries)) d[Number(i)] = v;
    return d;
};

test('the cell reader returns the painter reduction per radius, colour and byte', () => {
    // 32 bytes onto 8 radii, 4 per radius: priority wins (the C#
    // RadarPolarImageTests case of the same name).
    const read = cellReader({ spokesPerRevolution: 64, maxSpokeLength: 32 }, LEGEND, false);
    const { colours, bytes } = read(cells(32, { 4: 4, 5: 4, 6: 4, 8: 1, 9: 4, 10: 2, 12: 4, 13: 5, 14: 4, 16: 7, 17: 1 }));
    assert.deepEqual([...colours], [0, RED, RED, WHITE, BLUE, 0, 0, 0]);
    assert.deepEqual([...bytes], [NONE, 4, 4, 5, 1, NONE, NONE, NONE]);
});

test('the cell reader tells bytes of one colour apart', () => {
    // Bytes 1 and 2 are both blue in the fallback palette.
    const read = cellReader({ spokesPerRevolution: 64, maxSpokeLength: 16 }, undefined, false);
    const { colours, bytes } = read(cells(16, { 0: 1, 4: 2 }));
    assert.equal(colours[0], colours[1]);
    assert.deepEqual([...bytes].slice(0, 2), [1, 2]);
});

test('the cell reader covers the whole radius of a large picture and starts clean', () => {
    const read = cellReader({ spokesPerRevolution: 2048, maxSpokeLength: 512 }, LEGEND, false);
    assert.deepEqual([...read(new Uint8Array(512).fill(4)).colours], new Array(128).fill(RED));
    assert.deepEqual([...read(new Uint8Array(512)).bytes], new Array(128).fill(NONE), 'nothing kept from the spoke before');
});

test('the cell reader applies the clutter filter', () => {
    const read = cellReader({ spokesPerRevolution: 64, maxSpokeLength: 16 }, LEGEND, true);
    const { colours, bytes } = read(cells(16, { 0: 1, 15: 3 }));
    assert.deepEqual([...colours], [0, 0, 0, 0xff00ff00]);
    assert.deepEqual([...bytes], [NONE, NONE, NONE, 3]);
});

test('fnv1a hashes the values as little-endian bytes', () => {
    assert.equal(fnv1a(new Uint32Array(0)), '811c9dc5');
    let h = 0x811c9dc5;
    for (const b of [0x61, 0, 0, 0]) h = Math.imul(h ^ b, 0x01000193) >>> 0;
    assert.equal(fnv1a(Uint32Array.of(0x61)), h.toString(16).padStart(8, '0'));
    assert.equal(fnv1a(Uint16Array.of(0x61, 0)), fnv1a(Uint32Array.of(0x61)));
});

test('a recording names the config, every reset and every wedge', () => {
    const header = {
        format: 1, radarId: 'r1', recordedAt: '2026-12-20T10:00:00.000Z',
        capabilities: { spokesPerRevolution: 64, maxSpokeLength: 16, legend: LEGEND },
        state: { controls: { range: { value: 1000 } } },
        position: { latitude: 43.2, longitude: -7.6 },
    };
    const frame = encodeRadarMessage({
        spokes: [
            { angle: 16, range: 1000, data: cells(16, { 15: 4 }) },
            { angle: 17, range: 2000, data: cells(16, { 15: 4 }) },
        ],
    });
    const bytes = new Uint8Array([...encodeCaptureHeader(header), ...encodeCaptureRecord(0, frame)]);
    const config = { name: 't', headingRad: 0, headingJitterRad: 0, useWireBearing: false, clutterFilter: false, hasSparseSpokes: false, trimDeg: 0 };
    const lines = recordOracle(parseCapture(bytes), config).trimEnd().split('\n');
    const rim = `${fnv1a(Uint32Array.of(0, 0, 0, RED))} ${fnv1a(Uint16Array.of(NONE, NONE, NONE, 4))}`;
    // The first wire range resets, the 2000 m spoke resets again; sequence
    // numbers are revolution 1 * 64 + angle.
    assert.deepEqual(lines, [`# ${JSON.stringify(config)}`, 'R', `W 16 1 80 ${rim}`, 'R', `W 17 1 81 ${rim}`]);
});

test('the edge capture drops frames, thins the spokes, doubles the range, hits the fill bound and ties', () => {
    const capture = parseCapture(readGz('synthetic-sweep.spokes.gz'));
    const edges = deriveEdgeCapture(capture);
    const n = capture.header.capabilities.spokesPerRevolution;
    const dropped = EDGE_DROPPED_FRAMES.to - EDGE_DROPPED_FRAMES.from + 1;
    assert.equal(edges.records.length, capture.records.length - dropped);
    const spokesOf = (i) => [...decodeRadarMessage(edges.records[i].frame).spokes].map((s) => ({ ...s, data: s.data.slice() }));
    const gapFrames = new Set(EDGE_EXACT_GAPS.map((g) => g.frame + 2));
    for (let i = 0; i < edges.records.length; i++) {
        const source = i < EDGE_DROPPED_FRAMES.from ? i : i + dropped;
        spokesOf(i).forEach((s, k) => {
            // A gap frame's first spoke sits at the bound, whatever its angle.
            if (!(gapFrames.has(source) && k === 0)) assert.equal(s.angle % EDGE_KEEP_EVERY, 0);
            assert.equal(s.range, source >= EDGE_RANGE_CHANGE_FRAME ? 7408 : 3704);
            if (source >= EDGE_TIE_FROM_FRAME) {
                const [h, d] = EDGE_TIE_BYTES.cells.map((c) => c * 4);
                assert.deepEqual([...s.data.subarray(h, h + 4)], [...EDGE_TIE_BYTES.history, 0, 0]);
                assert.deepEqual([...s.data.subarray(d, d + 4)], [...EDGE_TIE_BYTES.doppler, 0, 0]);
            }
        });
    }
    for (const { frame, gapFromBound } of EDGE_EXACT_GAPS) {
        assert.equal(spokesOf(frame + 1).length, 0, 'the frame between is empty');
        assert.equal(spokesOf(frame + 2)[0].angle, (spokesOf(frame).at(-1).angle + n / 32 - gapFromBound) % n);
    }
    const pixels = edges.header.capabilities.legend.pixels;
    assert.deepEqual(pixels.slice(16).map((p) => p.type), ['history', 'history', 'dopplerApproaching', 'dopplerReceding']);
    assert.equal(capture.header.capabilities.legend.pixels.length, 16, 'the source capture is untouched');
});

test('the committed fixtures are what the JS paints today', () => {
    // Regenerate after a deliberate JS paint change:
    //   node docker/fake-radar/cellOracle.mjs --capture OnaPlotter.Tests/fixtures/radar/synthetic-sweep.spokes.gz \
    //     --out-dir OnaPlotter.Tests/fixtures/radar --name synthetic-sweep
    const capture = parseCapture(readGz('synthetic-sweep.spokes.gz'));
    for (const { file, content } of oracleFiles(capture, 'synthetic-sweep')) {
        const committed = readGz(file);
        if (typeof content === 'string') assert.equal(committed.toString('utf8'), content, `${file} is stale`);
        else assert.deepEqual(new Uint8Array(committed), content, `${file} is stale`);
    }
});

#!/usr/bin/env node
// Records what Ona's JS radar paints from a `.spokes` capture, cell by
// cell, as the oracle for the C# port (OnaPlotter/Engine/Radar). Every
// frame goes through the real radarLayer.js composition (decode, spoke
// checks, wire range, heading policy) into the real radarPaint.js
// painter; each painted wedge and each picture reset is written out.
//
// A wedge's cells are the painter's own per-radius cell reduction: the
// same spoke bytes painted on a helper painter whose single ray runs
// along the canvas x axis, so pixel p of that row is what the painter
// picked for radius p (priority reduction, palette, clutter filter).
// The helper keeps the real priorities but paints every visible byte b
// in its own colour (b + 1), so the row names the winning byte as well
// as its real colour. Nothing here re-implements the reduction.
//
// Output, one gzip text file per config (`<name>.<config>.oracle.gz`):
//   # <json of the config>
//   R                        the picture was reset
//   W first count seq colours bytes
//                            a wedge: first north-up spoke (unwrapped, as
//                            the painter has it), spoke count, the spoke's
//                            sequence number, and the FNV-1a 32-bit hashes
//                            (hex) of its cells: their colours as one
//                            little-endian RGBA word per cell, and their
//                            visible bytes as one little-endian uint16 per
//                            cell (0xffff: paints nothing), cell 0 first
// Example:  W 1733 1 6875 9f3a01c2 07c1d2e4
//
// Besides the configs of the capture itself, `<name>-edges.spokes.gz` is
// derived from it (deriveEdgeCapture: a sparse radar dropping frames,
// changing range mid-stream, the sparse-fill bound hit exactly, priority
// ties) and recorded under a jittering heading.
//
// The write rule's boundaries (the stamp at exactly half a revolution, a
// tie going to the earlier byte, the n/32 gap, zero alpha) are also pinned
// by unit tests on both sides: radarPaint.test.mjs (JS) and
// RadarPolarImageTests (C#); the oracle shows they hold on stream data.
//
// Usage:
//   node docker/fake-radar/cellOracle.mjs --capture FILE[.gz] --out-dir DIR --name NAME

import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { encodeCaptureHeader, encodeCaptureRecord, parseCapture } from './captureFile.mjs';
import { encodeRadarMessage } from './spokeEncoder.mjs';

// The configs the C# test replays on the capture; each exercises a
// different heading policy and paint option. Bearing trim is in degrees,
// as the helm sets it; odd frames add headingJitterRad to the heading.
export const ORACLE_CONFIGS = Object.freeze([
    { name: 'bearing', headingRad: null, headingJitterRad: 0, useWireBearing: false, clutterFilter: false, hasSparseSpokes: false, trimDeg: 0 },
    { name: 'heading', headingRad: 1.2345, headingJitterRad: 0, useWireBearing: false, clutterFilter: true, hasSparseSpokes: true, trimDeg: -1.3 },
    { name: 'wire', headingRad: 0.5, headingJitterRad: 0, useWireBearing: true, clutterFilter: false, hasSparseSpokes: false, trimDeg: 2 },
]);

// The config of the derived edge capture: sparse fill over its gaps, and
// a heading jumping 4 spokes back and forth every frame, so a frame paints
// over rows the previous one painted (the stamp rule) and the fill anchor
// jumps backwards.
export const EDGE_CONFIG = Object.freeze(
    { name: 'edges', headingRad: 0.3, headingJitterRad: 0.0125, useWireBearing: false, clutterFilter: false, hasSparseSpokes: true, trimDeg: 0 });

// deriveEdgeCapture: every third spoke kept, five frames dropped (a gap
// the sparse fill must not bridge), the range doubled from a frame on.
export const EDGE_KEEP_EVERY = 3;
export const EDGE_DROPPED_FRAMES = Object.freeze({ from: 40, to: 44 });
export const EDGE_RANGE_CHANGE_FRAME = 60;
// Gaps at the sparse fill's bound: after `frame`'s last spoke the next one
// painted is `gapFromBound` short of n/32 later (frame + 1 sent empty, so
// both frames keep their heading). n/32 itself is never filled, n/32 - 1 is.
export const EDGE_EXACT_GAPS = Object.freeze([
    Object.freeze({ frame: 20, gapFromBound: 0 }),
    Object.freeze({ frame: 30, gapFromBound: 1 }),
]);
// Priority ties the radar's own legend cannot make: bytes 16-17 history and
// 18-19 doppler, one priority per pair and two colours, written into one
// cell each of every spoke from this frame on. The higher byte of each
// pair comes first in its cell, so a reduction keeping the last of a tie
// (or the larger byte) paints the other colour.
export const EDGE_TIE_FROM_FRAME = 70;
export const EDGE_TIE_BYTES = Object.freeze({ history: [17, 16], doppler: [19, 18], cells: [10, 11] });
const EDGE_TIE_PIXELS = Object.freeze([
    { type: 'history', color: '#606060ff' },
    { type: 'history', color: '#a0a0a0ff' },
    { type: 'dopplerApproaching', color: '#ffff00ff' },
    { type: 'dopplerReceding', color: '#00ffffff' },
]);

function arg(name) {
    const i = process.argv.indexOf(name);
    if (i < 0 || !process.argv[i + 1]) throw new Error(`missing ${name}`);
    return process.argv[i + 1];
}

// radarPaint.js draws through a 2D canvas and radarLayer.js opens a
// WebSocket; Node has neither. ImageData is a plain buffer, which is
// all the paint loop writes to, and frames are fired by hand below.
globalThis.document = {
    createElement: () => ({
        style: {},
        classList: { add() {} },
        getContext: () => ({
            createImageData: (w, h) => ({ width: w, height: h, data: new Uint8ClampedArray(w * h * 4) }),
            putImageData() {},
            clearRect() {},
        }),
    }),
};
globalThis.requestAnimationFrame = (fn) => { fn(); return 0; };
class FakeSocket {
    static last = null;
    constructor() { this.listeners = {}; FakeSocket.last = this; }
    addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
    close() {}
}
globalThis.WebSocket = FakeSocket;

const radar = await import('../../OnaPlotter/wwwroot/js/radarLayer.js');
const { RadarPainter } = await import('../../OnaPlotter/wwwroot/js/radarPaint.js');
const { decodeRadarMessage } = await import('../../OnaPlotter/wwwroot/js/radarProtobuf.js');

const mapHost = {
    attach() {}, updateAnchor() {}, setRings() {}, moveRings() {}, detach() {}, dispose() {},
    isAlive: () => true, isZooming: () => false, metresPerPixel: () => 1,
};

// The visible-byte value of a cell that paints nothing.
export const NO_ECHO = 0xffff;

/** FNV-1a over the bytes of a typed array (its little-endian values). */
export function fnv1a(values) {
    let h = 0x811c9dc5;
    const bytes = new Uint8Array(values.buffer, values.byteOffset, values.byteLength);
    for (const b of bytes) h = Math.imul(h ^ b, 0x01000193) >>> 0;
    return h.toString(16).padStart(8, '0');
}

/**
 * A painter that reports the cells of one spoke: its geometry puts the
 * wedge of spoke `quarter` on one ray along +x (theta exactly 0; a
 * power-of-two spoke count at least 4*pi*radius gives a single ray), so
 * canvas row `centre` holds radius 0..radius-1 left to right. Returns,
 * per cell, the colour the real painter paints and the winning byte
 * (NO_ECHO where it paints nothing). The arrays are reused per call.
 */
export function cellReader(caps, legend, clutterFilter) {
    const radius = Math.max(1, caps.maxSpokeLength >> 2);
    let spokes = 4;
    while (spokes < 4 * Math.PI * radius) spokes *= 2;
    const helper = new RadarPainter({ spokesPerRevolution: spokes, maxSpokeLength: caps.maxSpokeLength, legend, clutterFilter });
    const realColours = helper.byteToRgba32.slice();
    for (let b = 0; b < 256; b++) helper.byteToRgba32[b] = realColours[b] === 0 ? 0 : (0xff000000 | (b + 1)) >>> 0;
    const quarter = spokes / 4;
    const centre = helper.canvasRadius;
    const colours = new Uint32Array(radius);
    const bytes = new Uint16Array(radius);
    return (data) => {
        helper.reset();
        helper._paintWedge(quarter, 1, data, 1, helper.dirty);
        const start = centre * helper.canvasSize + centre;
        for (let p = 0; p < radius; p++) {
            const word = helper.imageData32[start + p];
            bytes[p] = word === 0 ? NO_ECHO : (word & 0xffff) - 1;
            colours[p] = word === 0 ? 0 : realColours[bytes[p]];
        }
        return { colours, bytes };
    };
}

/**
 * Replays `capture` under `config` through the real radarLayer.js overlay:
 * `watch(painter)` runs once the overlay is up (to wrap what it records),
 * `afterFrame(painter, i)` after each frame is handed over.
 */
function replay(capture, config, watch, afterFrame = () => {}) {
    const caps = capture.header.capabilities;
    const radarId = `oracle-${config.name}`;
    const lat = capture.header.position?.latitude ?? 0;
    const lon = capture.header.position?.longitude ?? 0;
    const headingAt = (i) => (config.headingRad === null ? null : config.headingRad + (i % 2 === 1 ? config.headingJitterRad : 0));
    radar.setRadarBearingCorrection(config.trimDeg);
    radar.setBoatState(lat, lon, headingAt(0));
    radar.enableRadarOverlay({ mapHost }, {
        radarId,
        spokeDataUrl: 'ws://oracle/spokes',
        spokesPerRevolution: caps.spokesPerRevolution,
        maxSpokeLength: caps.maxSpokeLength,
        range: capture.header.state?.controls?.range?.value ?? 1000,
        legend: caps.legend,
        useWireBearing: config.useWireBearing,
        hasSparseSpokes: config.hasSparseSpokes,
        clutterFilter: config.clutterFilter,
    });
    const socket = FakeSocket.last;
    const painter = radar._internal.overlayFor(radarId).painter;
    watch(painter);
    capture.records.forEach(({ frame }, i) => {
        radar.setBoatState(lat, lon, headingAt(i));
        // A copy, as the browser hands each message its own ArrayBuffer.
        // new Uint8Array(view) copies; a Node Buffer's slice() would not.
        const data = new Uint8Array(frame).buffer;
        for (const fn of socket.listeners.message) fn({ data });
        afterFrame(painter, i);
    });
    radar.disableRadarOverlay(radarId);
}

export function recordOracle(capture, config) {
    const caps = capture.header.capabilities;
    const readCells = cellReader(caps, caps.legend, config.clutterFilter);
    const lines = [`# ${JSON.stringify(config)}`];
    replay(capture, config, (painter) => {
        const paintWedge = painter._paintWedge.bind(painter);
        painter._paintWedge = (first, count, data, seq, dirty) => {
            const cells = readCells(data);
            lines.push(`W ${first} ${count} ${seq} ${fnv1a(cells.colours)} ${fnv1a(cells.bytes)}`);
            paintWedge(first, count, data, seq, dirty);
        };
        const reset = painter.reset.bind(painter);
        painter.reset = () => { lines.push('R'); reset(); };
    });
    return `${lines.join('\n')}\n`;
}

// The canvas oracle's file layout (`<name>.<config>.canvas.gz`), every
// number a little-endian u32: "ONACANVS", version 1, the canvas side, the
// frame count, then per frame the pixels that frame changed: a count, then
// (pixel index, RGBA word) pairs. RadarCanvasOracleTests replays them into
// the canvas the helm sees on Leaflet, frame by frame.
export const CANVAS_MAGIC = 'ONACANVS';
// The magic, then the version, the side and the frame count.
const CANVAS_HEADER_BYTES = CANVAS_MAGIC.length + 3 * 4;

/**
 * What radarPaint.js's canvas shows after each frame of `capture` under
 * `config`, as the frame-by-frame pixel changes described above: the oracle
 * the GL radar's polar sampling is compared against.
 */
export function recordCanvas(capture, config) {
    const words = [];
    let shown = null;
    let side = 0;
    replay(capture, config, (painter) => {
        side = painter.canvasSize;
        shown = new Uint32Array(side * side);
    }, (painter) => {
        const now = painter.imageData32;
        const countAt = words.length;
        words.push(0);
        for (let k = 0; k < now.length; k++) {
            if (now[k] === shown[k]) continue;
            words.push(k, now[k]);
            shown[k] = now[k];
        }
        words[countAt] = (words.length - countAt - 1) / 2;
    });
    const out = new Uint8Array(CANVAS_HEADER_BYTES + words.length * 4);
    out.set(new TextEncoder().encode(CANVAS_MAGIC), 0);
    const view = new DataView(out.buffer);
    view.setUint32(8, 1, true);
    view.setUint32(12, side, true);
    view.setUint32(16, capture.records.length, true);
    words.forEach((w, k) => view.setUint32(CANVAS_HEADER_BYTES + k * 4, w >>> 0, true));
    return out;
}

/**
 * The capture as a sparse radar on a lossy link: every EDGE_KEEP_EVERY-th
 * spoke, frames EDGE_DROPPED_FRAMES missing, the range doubled from frame
 * EDGE_RANGE_CHANGE_FRAME on, the sparse-fill bound hit exactly
 * (EDGE_EXACT_GAPS) and priority ties from EDGE_TIE_FROM_FRAME on, with
 * the four tie bytes added to the legend. Records keep their times.
 */
export function deriveEdgeCapture(capture) {
    const caps = capture.header.capabilities;
    const n = caps.spokesPerRevolution;
    const frames = capture.records.map(({ frame }, i) => decodeRadarMessage(frame).spokes.map((s) => ({
        angle: s.angle, bearing: s.bearing, data: s.data.slice(), lat: s.lat, lon: s.lon,
        range: i >= EDGE_RANGE_CHANGE_FRAME ? s.range * 2 : s.range,
    })));
    const kept = frames.map((spokes) => spokes.filter((s) => s.angle % EDGE_KEEP_EVERY === 0));
    for (const { frame, gapFromBound } of EDGE_EXACT_GAPS) {
        const last = kept[frame].at(-1).angle;
        const target = (last + n / 32 - gapFromBound) % n;
        const at = frames[frame + 2].findIndex((s) => s.angle === target);
        if (at < 0) throw new Error(`edge capture: frame ${frame + 2} has no spoke ${target}`);
        kept[frame + 1] = [];
        kept[frame + 2] = [frames[frame + 2][at], ...frames[frame + 2].slice(at + 1).filter((s) => s.angle % EDGE_KEEP_EVERY === 0)];
    }
    for (let i = EDGE_TIE_FROM_FRAME; i < kept.length; i++) {
        for (const s of kept[i]) {
            const per = s.data.length / (caps.maxSpokeLength >> 2);
            const [historyCell, dopplerCell] = EDGE_TIE_BYTES.cells;
            s.data.fill(0, historyCell * per, (dopplerCell + 1) * per);
            s.data.set(EDGE_TIE_BYTES.history, historyCell * per);
            s.data.set(EDGE_TIE_BYTES.doppler, dopplerCell * per);
        }
    }
    const records = [];
    capture.records.forEach(({ tMs }, i) => {
        if (i >= EDGE_DROPPED_FRAMES.from && i <= EDGE_DROPPED_FRAMES.to) return;
        records.push({ tMs, frame: encodeRadarMessage({ spokes: kept[i] }) });
    });
    const legend = { ...caps.legend, pixels: [...caps.legend.pixels, ...EDGE_TIE_PIXELS] };
    const header = { ...capture.header, capabilities: { ...caps, legend } };
    return { header, records, truncated: false };
}

/** The `.spokes` bytes of a capture. */
export function encodeCapture(capture) {
    const parts = [encodeCaptureHeader(capture.header), ...capture.records.map((r) => encodeCaptureRecord(r.tMs, r.frame))];
    const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
    let o = 0;
    for (const p of parts) { out.set(p, o); o += p.length; }
    return out;
}

/** Every fixture file for a capture: { file, content } with content the
 *  uncompressed text or bytes. */
export function oracleFiles(capture, name) {
    const files = ORACLE_CONFIGS.map((config) => ({ file: `${name}.${config.name}.oracle.gz`, content: recordOracle(capture, config) }));
    for (const config of ORACLE_CONFIGS) files.push({ file: `${name}.${config.name}.canvas.gz`, content: recordCanvas(capture, config) });
    const edges = deriveEdgeCapture(capture);
    files.push({ file: `${name}-edges.spokes.gz`, content: encodeCapture(edges) });
    files.push({ file: `${name}-edges.${EDGE_CONFIG.name}.oracle.gz`, content: recordOracle(edges, EDGE_CONFIG) });
    files.push({ file: `${name}-edges.${EDGE_CONFIG.name}.canvas.gz`, content: recordCanvas(edges, EDGE_CONFIG) });
    return files;
}

if (process.argv[1] && path.resolve(process.argv[1]) === path.resolve(new URL(import.meta.url).pathname)) {
    const file = arg('--capture');
    const raw = fs.readFileSync(file);
    const capture = parseCapture(new Uint8Array(file.endsWith('.gz') ? zlib.gunzipSync(raw) : raw));
    const outDir = arg('--out-dir');
    for (const { file: out, content } of oracleFiles(capture, arg('--name'))) {
        fs.writeFileSync(path.join(outDir, out), zlib.gzipSync(content, { level: 9 }));
        const wedges = typeof content === 'string' ? `${content.split('\n').filter((l) => l.startsWith('W ')).length} wedges` : `${content.length} bytes`;
        console.log(`${path.join(outDir, out)}: ${wedges}`);
    }
}

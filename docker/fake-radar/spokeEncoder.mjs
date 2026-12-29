// Protobuf encoder for the Signal K Radar spoke stream: the exact
// inverse of spokeDecoder.mjs (decodeRadarMessage).
//
//   message RadarMessage {
//     message Spoke {
//       uint32 angle = 1;            // [0..spokesPerRevolution), from bow clockwise
//       optional uint32 bearing = 2; // [0..spokesPerRevolution), from true north
//       uint32 range = 3;            // metres to last pixel
//       optional uint64 time = 4;    // millis since epoch
//       bytes data = 5;              // one byte per pixel, legend-indexed
//       optional double lat = 6;
//       optional double lon = 7;
//     }
//     repeated Spoke spokes = 2;
//   }
//
// Output is canonical proto3, the way prost (mayara) writes it: fields in
// field-number order; the implicit-presence fields (angle, range, data)
// are left out when they hold their default (0, 0, empty); the optional
// fields (bearing, time, lat, lon) are written whenever they are set,
// zero included. So for a frame without `time` (which the decoder skips)
//   encodeRadarMessage(decodeRadarMessage(bytes)) is byte-equal to bytes
// and for any spoke list
//   decodeRadarMessage(encodeRadarMessage({ spokes })) deep-equals spokes.
// spokeEncoder.test.mjs pins both directions.
//
// Example: { spokes: [{ angle: 1, range: 300, data: [7] }] }
//   -> 12 08  08 01  18 ac 02  2a 01 07
//      (spokes, len 8: angle=1, range=300, data=[7])
//
// The encoder runs in the fake radar's spoke pump (hundreds of spokes a
// second), so it sizes the message first and writes into one buffer.

import { Reader } from './spokeDecoder.mjs';

const UINT32_MAX = 0xFFFFFFFF;

// Tags: (field << 3) | wire type. 0 varint, 1 64-bit, 2 length-delimited.
const TAG_SPOKES = (2 << 3) | 2;
const TAG_ANGLE = (1 << 3) | 0;
const TAG_BEARING = (2 << 3) | 0;
const TAG_RANGE = (3 << 3) | 0;
const TAG_TIME = (4 << 3) | 0;
const TAG_DATA = (5 << 3) | 2;
const TAG_LAT = (6 << 3) | 1;
const TAG_LON = (7 << 3) | 1;

/**
 * @typedef {Object} SpokeInput
 * @property {number} angle
 * @property {number} [bearing]           omitted when null / undefined
 * @property {number} range
 * @property {number|bigint} [time]       ms since epoch, omitted when null / undefined
 * @property {Uint8Array|number[]} data
 * @property {number} [lat]
 * @property {number} [lon]
 */

/**
 * Encodes one RadarMessage (one WebSocket frame on the spoke stream).
 * Throws on a value the wire cannot carry (negative or fractional
 * uint32, a pixel outside 0..255) rather than writing a frame the
 * decoder would read back differently.
 *
 * @param {{ spokes: SpokeInput[] }} message
 * @returns {Uint8Array}
 */
export function encodeRadarMessage(message) {
    const spokes = message.spokes;
    const bodyLengths = new Array(spokes.length);
    let total = 0;
    for (let i = 0; i < spokes.length; i++) {
        const len = spokeBodyLength(spokes[i]);
        bodyLengths[i] = len;
        total += 1 + varintLength(len) + len;
    }
    const out = new Uint8Array(total);
    const w = new Writer(out);
    for (let i = 0; i < spokes.length; i++) {
        w.byte(TAG_SPOKES);
        w.varint(bodyLengths[i]);
        writeSpokeBody(w, spokes[i]);
    }
    if (w.offset !== total) throw new Error(`radar encoder: wrote ${w.offset} of ${total} bytes`);
    return out;
}

function isSet(v) {
    return v !== undefined && v !== null;
}

function checkUint32(name, v) {
    if (!Number.isInteger(v) || v < 0 || v > UINT32_MAX) {
        throw new RangeError(`radar encoder: ${name} must be a uint32, got ${v}`);
    }
}

function checkTime(v) {
    if (typeof v === 'bigint') {
        if (v < 0n || v > 0xFFFFFFFFFFFFFFFFn) throw new RangeError(`radar encoder: time must be a uint64, got ${v}`);
        return;
    }
    if (!Number.isSafeInteger(v) || v < 0) {
        throw new RangeError(`radar encoder: time must be a non-negative safe integer, got ${v}`);
    }
}

function checkData(data) {
    for (let i = 0; i < data.length; i++) {
        const b = data[i];
        if (!Number.isInteger(b) || b < 0 || b > 255) {
            throw new RangeError(`radar encoder: data[${i}] must be a byte, got ${b}`);
        }
    }
}

function checkDouble(name, v) {
    if (typeof v !== 'number') throw new TypeError(`radar encoder: ${name} must be a number, got ${typeof v}`);
}

// Validates while it sizes, so writeSpokeBody never sees a bad value.
function spokeBodyLength(s) {
    let len = 0;
    const angle = s.angle ?? 0;
    const range = s.range ?? 0;
    const data = s.data ?? [];
    checkUint32('angle', angle);
    checkUint32('range', range);
    if (angle !== 0) len += 1 + varintLength(angle);
    if (isSet(s.bearing)) {
        checkUint32('bearing', s.bearing);
        len += 1 + varintLength(s.bearing);
    }
    if (range !== 0) len += 1 + varintLength(range);
    if (isSet(s.time)) {
        checkTime(s.time);
        len += 1 + varintLength(s.time);
    }
    if (!(data instanceof Uint8Array)) checkData(data);
    if (data.length > 0) len += 1 + varintLength(data.length) + data.length;
    if (isSet(s.lat)) {
        checkDouble('lat', s.lat);
        len += 9;
    }
    if (isSet(s.lon)) {
        checkDouble('lon', s.lon);
        len += 9;
    }
    return len;
}

function writeSpokeBody(w, s) {
    const angle = s.angle ?? 0;
    const range = s.range ?? 0;
    const data = s.data ?? [];
    if (angle !== 0) { w.byte(TAG_ANGLE); w.varint(angle); }
    if (isSet(s.bearing)) { w.byte(TAG_BEARING); w.varint(s.bearing); }
    if (range !== 0) { w.byte(TAG_RANGE); w.varint(range); }
    if (isSet(s.time)) { w.byte(TAG_TIME); w.varint(s.time); }
    if (data.length > 0) { w.byte(TAG_DATA); w.varint(data.length); w.bytes(data); }
    if (isSet(s.lat)) { w.byte(TAG_LAT); w.double(s.lat); }
    if (isSet(s.lon)) { w.byte(TAG_LON); w.double(s.lon); }
}

/**
 * Overwrites, in place, every spoke's lat (field 6) and lon (field 7) in
 * an encoded RadarMessage with `lat` / `lon`, leaving every other byte as
 * it is: no re-encode, no copy. A replayed capture recorded elsewhere then
 * draws around the position it is replayed at. A spoke without the fields
 * stays without them (the wire has no room to add them in place). Stops at
 * the first malformed field and leaves the rest untouched, so a damaged
 * frame never throws inside the spoke pump.
 *
 * Example: a frame whose one spoke carries lat 52.1 / lon 4.3, relocated to
 * (43.2, -7.6) -> the same bytes with the two 8-byte doubles replaced; returns 2.
 *
 * @param {Uint8Array} frame
 * @param {number} lat
 * @param {number} lon
 * @returns {number} how many fields were rewritten
 */
export function relocateSpokes(frame, lat, lon) {
    let rewritten = 0;
    try {
        const message = new Reader(frame);
        while (!message.atEnd()) {
            const tag = message.varint();
            if (tag !== TAG_SPOKES) {
                message.skip(tag & 7);
                continue;
            }
            const spoke = new Reader(message.bytes());
            while (!spoke.atEnd()) {
                const field = spoke.varint();
                if (field === TAG_LAT || field === TAG_LON) {
                    spoke.view.setFloat64(spoke.take(8), field === TAG_LAT ? lat : lon, true);
                    rewritten++;
                } else {
                    spoke.skip(field & 7);
                }
            }
        }
    } catch {
        // A damaged frame: what is left of it stays as it is.
    }
    return rewritten;
}

/** Bytes a base-128 varint of `v` takes (Number up to 2^53, or BigInt). */
export function varintLength(v) {
    if (typeof v === 'bigint') {
        let n = 1;
        while (v > 0x7Fn) { v >>= 7n; n++; }
        return n;
    }
    let n = 1;
    while (v > 0x7F) { v = Math.floor(v / 128); n++; }
    return n;
}

// Sequential writer over a pre-sized buffer.
class Writer {
    constructor(buf) {
        this.buf = buf;
        this.offset = 0;
        this.view = new DataView(buf.buffer, buf.byteOffset, buf.byteLength);
    }

    byte(b) {
        this.buf[this.offset++] = b;
    }

    // Division rather than >>> so values past 2^32 (time in ms) stay exact.
    varint(v) {
        if (typeof v === 'bigint') {
            while (v > 0x7Fn) {
                this.buf[this.offset++] = Number(v & 0x7Fn) | 0x80;
                v >>= 7n;
            }
            this.buf[this.offset++] = Number(v);
            return;
        }
        while (v > 0x7F) {
            this.buf[this.offset++] = (v % 128) | 0x80;
            v = Math.floor(v / 128);
        }
        this.buf[this.offset++] = v;
    }

    bytes(data) {
        this.buf.set(data, this.offset);
        this.offset += data.length;
    }

    double(d) {
        this.view.setFloat64(this.offset, d, true);
        this.offset += 8;
    }
}

// The `.spokes` capture format: a recorded radar spoke stream that the
// fake radar replays at its recorded cadence. scripts/record-radar-spokes.mjs
// writes it; radarProvider.mjs reads it.
//
// Layout (all integers little-endian):
//   magic        8 bytes  "ONASPOKE"
//   version      u32      1
//   headerLength u32      byte length of the JSON header that follows
//   header       UTF-8 JSON, see CaptureHeader
//   records      repeated until end of file:
//     tMs        u32      ms since the first recorded frame (non-decreasing)
//     length     u32      byte length of the frame
//     frame      bytes    one spoke-stream WebSocket message, verbatim
//                         (a RadarMessage, see spokeEncoder.mjs)
//
// Frames are stored as received, never re-encoded, so a replay hands
// Ona the same bytes the real radar sent. A recorder killed mid-write
// leaves a partial last record; parseCapture drops it and reports
// `truncated` instead of refusing the whole file.
//
// Example (one 3-byte frame at t=0, header {"format":1}):
//   4f 4e 41 53 50 4f 4b 45  01 00 00 00  0c 00 00 00  {"format":1}
//   00 00 00 00  03 00 00 00  12 01 08 ...

export const CAPTURE_MAGIC = 'ONASPOKE';
export const CAPTURE_VERSION = 1;

const MAGIC_BYTES = new TextEncoder().encode(CAPTURE_MAGIC);
const PREAMBLE_LENGTH = MAGIC_BYTES.length + 8;
const RECORD_HEAD_LENGTH = 8;
const UINT32_MAX = 0xFFFFFFFF;

/**
 * @typedef {Object} CaptureHeader
 * @property {number} format          CAPTURE_VERSION
 * @property {string} radarId         id of the recorded radar on its server
 * @property {string} recordedAt      ISO time the recording started
 * @property {string} [source]        server the capture came from
 * @property {object} [info]          GET /radars/{id} body
 * @property {object} capabilities    GET /radars/{id}/capabilities body;
 *                                    the replay serves it as recorded
 * @property {object} [state]         GET /radars/{id}/state body
 * @property {{latitude:number, longitude:number}} [position]
 *                                    own position when recording started
 */

/** Preamble + header bytes; records follow with encodeCaptureRecord. */
export function encodeCaptureHeader(header) {
    const json = new TextEncoder().encode(JSON.stringify(header));
    const out = new Uint8Array(PREAMBLE_LENGTH + json.length);
    out.set(MAGIC_BYTES, 0);
    const view = new DataView(out.buffer);
    view.setUint32(MAGIC_BYTES.length, CAPTURE_VERSION, true);
    view.setUint32(MAGIC_BYTES.length + 4, json.length, true);
    out.set(json, PREAMBLE_LENGTH);
    return out;
}

/** One record: the frame received `tMs` after the first one. */
export function encodeCaptureRecord(tMs, frame) {
    if (!Number.isInteger(tMs) || tMs < 0 || tMs > UINT32_MAX) {
        throw new RangeError(`capture: tMs must be a uint32, got ${tMs}`);
    }
    const out = new Uint8Array(RECORD_HEAD_LENGTH + frame.length);
    const view = new DataView(out.buffer);
    view.setUint32(0, tMs, true);
    view.setUint32(4, frame.length, true);
    out.set(frame, RECORD_HEAD_LENGTH);
    return out;
}

/**
 * Parses a whole capture. Throws on anything the replayer cannot use:
 * wrong magic or version, an unreadable header, a header without
 * radarId or capabilities, records going back in time, or no complete
 * record at all.
 *
 * @param {Uint8Array} bytes
 * @returns {{ header: CaptureHeader, records: Array<{tMs: number, frame: Uint8Array}>, truncated: boolean }}
 */
export function parseCapture(bytes) {
    if (bytes.length < PREAMBLE_LENGTH) throw new Error('capture: file too short for the preamble');
    for (let i = 0; i < MAGIC_BYTES.length; i++) {
        if (bytes[i] !== MAGIC_BYTES[i]) throw new Error(`capture: not a ${CAPTURE_MAGIC} file`);
    }
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    const version = view.getUint32(MAGIC_BYTES.length, true);
    if (version !== CAPTURE_VERSION) throw new Error(`capture: version ${version} is not supported (expected ${CAPTURE_VERSION})`);
    const headerLength = view.getUint32(MAGIC_BYTES.length + 4, true);
    const headerEnd = PREAMBLE_LENGTH + headerLength;
    if (headerEnd > bytes.length) throw new Error('capture: header runs past the end of the file');

    let header;
    try {
        header = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes.subarray(PREAMBLE_LENGTH, headerEnd)));
    } catch (e) {
        throw new Error(`capture: header is not JSON (${e.message})`, { cause: e });
    }
    validateHeader(header);

    const records = [];
    let offset = headerEnd;
    let lastT = 0;
    let truncated = false;
    while (offset < bytes.length) {
        if (offset + RECORD_HEAD_LENGTH > bytes.length) { truncated = true; break; }
        const tMs = view.getUint32(offset, true);
        const length = view.getUint32(offset + 4, true);
        const start = offset + RECORD_HEAD_LENGTH;
        if (start + length > bytes.length) { truncated = true; break; }
        if (tMs < lastT) throw new Error(`capture: record ${records.length} at ${tMs} ms goes back in time (previous ${lastT} ms)`);
        lastT = tMs;
        records.push({ tMs, frame: bytes.subarray(start, start + length) });
        offset = start + length;
    }
    if (records.length === 0) throw new Error('capture: no complete record');
    return { header, records, truncated };
}

function validateHeader(header) {
    if (header === null || typeof header !== 'object' || Array.isArray(header)) {
        throw new Error('capture: header must be a JSON object');
    }
    if (typeof header.radarId !== 'string' || header.radarId === '') {
        throw new Error('capture: header has no radarId');
    }
    const caps = header.capabilities;
    if (caps === null || typeof caps !== 'object'
        || !(caps.spokesPerRevolution > 0) || !(caps.maxSpokeLength > 0)) {
        throw new Error('capture: header capabilities need spokesPerRevolution and maxSpokeLength');
    }
}

/**
 * Walks a capture's records on a replay clock, looping forever. The
 * loop restarts one median frame gap after the last record, so the
 * seam keeps the recorded cadence instead of bursting two frames.
 *
 *   const cursor = new ReplayCursor(records);
 *   cursor.take(elapsedMs)  // frames due since the previous take
 */
export class ReplayCursor {
    constructor(records) {
        if (records.length === 0) throw new Error('replay: no records');
        this.records = records;
        this.loopMs = records[records.length - 1].tMs + medianGap(records);
        this.index = 0;
        this.loopStartMs = 0;
    }

    /**
     * Frames whose recorded time has come by `elapsedMs` (replay clock,
     * non-decreasing), in order. A stalled caller catching up gets at
     * most one loop's worth, so a long pause never floods the socket.
     */
    take(elapsedMs) {
        const due = [];
        while (due.length < this.records.length) {
            const r = this.records[this.index];
            if (this.loopStartMs + r.tMs > elapsedMs) break;
            due.push(r.frame);
            this.index++;
            if (this.index === this.records.length) {
                this.index = 0;
                this.loopStartMs += this.loopMs;
            }
        }
        if (due.length === this.records.length && this.loopStartMs + this.records[this.index].tMs <= elapsedMs) {
            // Skip the loops the caller slept through instead of replaying them.
            const behind = elapsedMs - this.loopStartMs;
            this.loopStartMs += Math.floor(behind / this.loopMs) * this.loopMs;
        }
        return due;
    }
}

// Median of the gaps between consecutive records; 100 ms for a single
// record (a plausible spoke-frame interval).
function medianGap(records) {
    if (records.length < 2) return 100;
    const gaps = [];
    for (let i = 1; i < records.length; i++) gaps.push(records[i].tMs - records[i - 1].tMs);
    gaps.sort((a, b) => a - b);
    return Math.max(1, gaps[Math.floor(gaps.length / 2)]);
}

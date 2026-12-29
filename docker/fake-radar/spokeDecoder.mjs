// Protobuf decoder for the Signal K Radar spoke stream, the inverse of
// spokeEncoder.mjs (which has the schema). The app decodes the stream in
// C# (OnaPlotter/Engine/Radar/RadarSpokeDecoder.cs); this one checks frames
// in the fake radar's tests, its smoke check and the spoke recorder, and its
// field walk serves the encoder's relocateSpokes.
// Unknown fields are skipped, a truncated frame throws.

/**
 * @typedef {Object} Spoke
 * @property {number} angle
 * @property {number} [bearing]
 * @property {number} range
 * @property {Uint8Array} data a view into the frame
 * @property {number} [lat]
 * @property {number} [lon]
 */

/**
 * @param {Uint8Array} bytes
 * @returns {{ spokes: Spoke[] }}
 */
export function decodeRadarMessage(bytes) {
    const reader = new Reader(bytes);
    const spokes = [];
    while (!reader.atEnd()) {
        const tag = reader.varint();
        if (tag === ((2 << 3) | 2)) spokes.push(decodeSpoke(reader.bytes()));
        else reader.skip(tag & 7);
    }
    return { spokes };
}

function decodeSpoke(bytes) {
    const reader = new Reader(bytes);
    const spoke = { angle: 0, bearing: undefined, range: 0, data: new Uint8Array(0), lat: undefined, lon: undefined };
    while (!reader.atEnd()) {
        const tag = reader.varint();
        switch (tag >>> 3) {
            case 1: spoke.angle = reader.varint(); break;
            case 2: spoke.bearing = reader.varint(); break;
            case 3: spoke.range = reader.varint(); break;
            case 5: spoke.data = reader.bytes(); break;
            case 6: spoke.lat = reader.double(); break;
            case 7: spoke.lon = reader.double(); break;
            default: reader.skip(tag & 7); break;
        }
    }
    return spoke;
}

/** Walks the fields of a protobuf message; throws when one runs off its end. */
export class Reader {
    constructor(bytes) {
        this.buf = bytes;
        this.view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        this.offset = 0;
    }

    atEnd() { return this.offset >= this.buf.length; }

    /** The offset of the next `length` bytes, which it steps over. */
    take(length) {
        const start = this.offset;
        if (start + length > this.buf.length) throw new Error('radar: field ran off end');
        this.offset = start + length;
        return start;
    }

    /** Exact up to 2^53; multiplies rather than shifts, so bit 31 does not turn it negative. */
    varint() {
        let value = 0;
        let scale = 1;
        for (let i = 0; i < 10; i++) {
            const b = this.buf[this.take(1)];
            value += (b & 0x7F) * scale;
            if ((b & 0x80) === 0) return value;
            scale *= 128;
        }
        throw new Error('radar: varint > 10 bytes');
    }

    bytes() {
        const length = this.varint();
        const start = this.take(length);
        return this.buf.subarray(start, start + length);
    }

    double() { return this.view.getFloat64(this.take(8), true); }

    skip(wire) {
        if (wire === 0) this.varint();
        else if (wire === 1) this.take(8);
        else if (wire === 2) this.bytes();
        else if (wire === 5) this.take(4);
        else throw new Error(`radar: unknown wire type ${wire}`);
    }
}

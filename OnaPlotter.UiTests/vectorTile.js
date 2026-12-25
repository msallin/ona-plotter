// A Mapbox vector tile for the specs, in the layers OpenMapTiles has: seen
// from the west, half of it is water, a quarter bare land and a quarter wood.
// Written by hand as protobuf, so a spec needs neither a library nor the
// internet.

const EXTENT = 4096;

function varint(value) {
    const bytes = [];
    for (; value >= 0x80; value >>>= 7) bytes.push((value & 0x7f) | 0x80);
    bytes.push(value);
    return bytes;
}

const number = (field, value) => [...varint(field << 3), ...varint(value)];
const block = (field, bytes) => [...varint((field << 3) | 2), ...varint(bytes.length), ...bytes];
const text = (field, value) => block(field, [...Buffer.from(value)]);
const zigzag = (value) => varint((value << 1) ^ (value >> 31));

/** A layer with one feature of `kind` (its "class"): the tile from `west` to `east`, in shares of its width. */
function band(name, kind, west, east) {
    const x = west * EXTENT, width = (east - west) * EXTENT;
    // MoveTo the corner, three LineTo round it, ClosePath.
    const geometry = [...varint(9), ...zigzag(x), ...zigzag(0), ...varint(26),
        ...zigzag(width), ...zigzag(0), ...zigzag(0), ...zigzag(EXTENT), ...zigzag(-width), ...zigzag(0), ...varint(15)];
    const feature = [...block(2, [0, 0]), ...number(3, 3), ...block(4, geometry)];
    return block(3, [...text(1, name), ...block(2, feature), ...text(3, 'class'), ...block(4, text(1, kind)),
        ...number(5, EXTENT), ...number(15, 2)]);
}

export const vectorTile = () => Buffer.from([...band('water', 'ocean', 0, 0.5), ...band('landcover', 'wood', 0.75, 1)]);

/** Where a tile shows what, in shares of its width. */
export const PLACES = Object.freeze({ water: 0.25, land: 0.625, wood: 0.875 });

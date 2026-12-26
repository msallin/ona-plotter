// A Mapbox vector tile for the specs, in the layers OpenMapTiles has: seen
// from the west, half of it is water, a quarter bare land and a quarter wood;
// with names, if asked for. Written by hand as protobuf, so a spec needs neither a library nor the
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

/** A layer with one named feature: a point, or with `to` a line. Places are in shares of the tile, and may be outside it. */
function named({ layer, kind, name, at, to }) {
    const unit = share => Math.round(share * EXTENT);
    const [x, y] = at.map(unit);
    const geometry = [...varint(9), ...zigzag(x), ...zigzag(y),
        ...(to ? [...varint(10), ...zigzag(unit(to[0]) - x), ...zigzag(unit(to[1]) - y)] : [])];
    const tags = { [layer === 'poi' ? 'subclass' : 'class']: kind, name };
    const feature = [...block(2, Object.keys(tags).flatMap((_, i) => [i, i])), ...number(3, to ? 2 : 1), ...block(4, geometry)];
    return block(3, [...text(1, layer), ...block(2, feature), ...Object.keys(tags).flatMap(key => text(3, key)),
        ...Object.values(tags).flatMap(value => block(4, text(1, value))), ...number(5, EXTENT), ...number(15, 2)]);
}

export const vectorTile = (names = []) => Buffer.from(
    [...band('water', 'ocean', 0, 0.5), ...band('landcover', 'wood', 0.75, 1), ...names.flatMap(named)]);

/** A tile that is water from edge to edge. */
export const waterTile = () => Buffer.from(band('water', 'ocean', 0, 1));

/** Where a tile shows what, in shares of its width. */
export const PLACES = Object.freeze({ water: 0.25, land: 0.625, wood: 0.875 });

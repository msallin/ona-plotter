// A Mapbox vector tile for the specs, in the layers OpenMapTiles has: seen
// from the west, half of it is water, a quarter bare land and a quarter wood;
// with names, if asked for. And one of an electronic chart (S-57), with depths
// and land. Written by hand as protobuf, so a spec needs neither a library nor
// the internet.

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

/** A layer with one area: the tile from `west` to `east`, in shares of its width; `tag` is its one tag, the value encoded. */
function area(name, tag, west, east) {
    const x = west * EXTENT, width = (east - west) * EXTENT;
    // MoveTo the corner, three LineTo round it, ClosePath.
    const geometry = [...varint(9), ...zigzag(x), ...zigzag(0), ...varint(26),
        ...zigzag(width), ...zigzag(0), ...zigzag(0), ...zigzag(EXTENT), ...zigzag(-width), ...zigzag(0), ...varint(15)];
    const feature = [...block(2, [0, 0]), ...number(3, 3), ...block(4, geometry)];
    return block(3, [...text(1, name), ...block(2, feature), ...text(3, tag.key), ...block(4, tag.value),
        ...number(5, EXTENT), ...number(15, 2)]);
}

/** A layer with one area of `kind` (its "class"). */
const band = (name, kind, west, east) => area(name, { key: 'class', value: text(1, kind) }, west, east);

/** An MVT value: a double. */
function double(value) {
    const bytes = Buffer.alloc(8);
    bytes.writeDoubleLE(value);
    return [...varint((3 << 3) | 1), ...bytes];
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

/** A tile of an electronic chart: depth areas and land, each { depth (its least, in metres; left out: land), west, east }, in this order. */
export const chartTile = (areas) => Buffer.from(areas.flatMap(({ depth, west = 0, east = 1 }) => depth === undefined
    ? area('LNDARE', { key: 'OBJNAM', value: text(1, 'Island') }, west, east)
    : area('DEPARE', { key: 'DRVAL1', value: double(depth) }, west, east)));

// The points of one layer of a chart: its keys and values once each.
function points(name, marks) {
    const keys = [], values = [];
    const index = (list, item) => {
        const at = list.indexOf(item);
        return at >= 0 ? at : list.push(item) - 1;
    };
    const features = marks.flatMap(({ at: [x, y], tags = {} }) => {
        const geometry = [...varint(9), ...zigzag(Math.round(x * EXTENT)), ...zigzag(Math.round(y * EXTENT))];
        const tagged = Object.entries(tags).flatMap(([key, value]) => [index(keys, key), index(values, value)]);
        return block(2, [...block(2, tagged), ...number(3, 1), ...block(4, geometry)]);
    });
    return block(3, [...text(1, name), ...features, ...keys.flatMap(key => text(3, key)),
        ...values.flatMap(value => block(4, typeof value === 'number' ? double(value) : text(1, value))),
        ...number(5, EXTENT), ...number(15, 2)]);
}

/**
 * A tile of an electronic chart with marks: `areas` as chartTile takes them, and
 * `marks`, each { layer, at: [x, y] in shares of the tile, tags }.
 */
export const marksTile = (areas, marks) => Buffer.concat([chartTile(areas),
    Buffer.from([...new Set(marks.map(m => m.layer))].flatMap(layer => points(layer, marks.filter(m => m.layer === layer))))]);

/** Where a tile shows what, in shares of its width. */
export const PLACES = Object.freeze({ water: 0.25, land: 0.625, wood: 0.875 });

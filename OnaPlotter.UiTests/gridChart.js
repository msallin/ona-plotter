// A chart whose tiles say where they belong: each carries its own "z/x/y"
// label, a 32 px grid, its border and a diagonal from the top left to the
// bottom right, so a tile drawn in the wrong place, flipped (TMS for XYZ) or
// stretched is seen pixel by pixel. The specs serve it the way
// @signalk/charts-plugin serves a chart: metadata in the resource, tiles at
// /signalk/chart-tiles/<id>/<z>/<x>/<y>. No dependencies: PNGs are encoded
// with node:zlib and the label font is a 5x7 bitmap below.

import { crc32, deflateSync } from 'node:zlib';

export const TILE_SIZE = 256;
/** Zoom levels the chart states: native tiles at each of them. */
const ZOOMS = Object.freeze([12, 13, 14, 15, 16]);

/** Half extent of the chart box around its centre, in degrees: 3.6 nm of
 *  latitude, and about as much longitude at 43 deg N. */
const HALF_LAT_DEG = 0.06;
const HALF_LON_DEG = 0.08;

/** The chart: its id, its metadata and its colours (RGBA). */
export const GRID = Object.freeze({
    id: 'ona-grid',
    name: 'Ona test grid',
    type: 'baselayer',
    background: [244, 239, 225, 255],
    grid: [205, 196, 170, 255],
    border: [40, 40, 40, 255],
    ink: [31, 111, 178, 255],
});

/**
 * XYZ (slippy map, y down from the north) tile index of a point.
 * Example: lat 43.2, lon -7.6, z 14 -> { x: 7846, y: 6007 }.
 */
export function tileOf(lat, lon, z) {
    const n = 2 ** z;
    const x = Math.floor(((lon + 180) / 360) * n);
    const latRad = (lat * Math.PI) / 180;
    const y = Math.floor(((1 - Math.log(Math.tan(latRad) + 1 / Math.cos(latRad)) / Math.PI) / 2) * n);
    return { x: clamp(x, 0, n - 1), y: clamp(y, 0, n - 1) };
}

function clamp(v, lo, hi) {
    return Math.min(hi, Math.max(lo, v));
}

// 5x7 glyphs, one string per row, '#' = ink. Only what "z/x/y" needs.
const FONT = {
    '0': ['.###.', '#...#', '#..##', '#.#.#', '##..#', '#...#', '.###.'],
    '1': ['..#..', '.##..', '..#..', '..#..', '..#..', '..#..', '.###.'],
    '2': ['.###.', '#...#', '....#', '...#.', '..#..', '.#...', '#####'],
    '3': ['####.', '....#', '....#', '.###.', '....#', '....#', '####.'],
    '4': ['...#.', '..##.', '.#.#.', '#..#.', '#####', '...#.', '...#.'],
    '5': ['#####', '#....', '####.', '....#', '....#', '#...#', '.###.'],
    '6': ['..##.', '.#...', '#....', '####.', '#...#', '#...#', '.###.'],
    '7': ['#####', '....#', '...#.', '..#..', '.#...', '.#...', '.#...'],
    '8': ['.###.', '#...#', '#...#', '.###.', '#...#', '#...#', '.###.'],
    '9': ['.###.', '#...#', '#...#', '.####', '....#', '...#.', '.##..'],
    '/': ['....#', '....#', '...#.', '..#..', '.#...', '#....', '#....'],
};
const GLYPH_W = 5;
const GLYPH_H = 7;
const GLYPH_ADVANCE = GLYPH_W + 1;

// Writes `rgba` at pixel (cx, cy) of a TILE_SIZE square; off-tile is a no-op.
function setPixel(px, cx, cy, rgba) {
    if (cx < 0 || cy < 0 || cx >= TILE_SIZE || cy >= TILE_SIZE) return;
    px.set(rgba, (cy * TILE_SIZE + cx) * 4);
}

// The pixels every tile shares (background, grid, border, diagonal), drawn
// once; each tile copies them and adds its label.
let template = null;

function templatePixels() {
    if (template) return template;
    const px = new Uint8Array(TILE_SIZE * TILE_SIZE * 4);
    for (let i = 0; i < px.length; i += 4) px.set(GRID.background, i);
    for (let k = 32; k < TILE_SIZE; k += 32) {
        for (let t = 0; t < TILE_SIZE; t++) {
            setPixel(px, k, t, GRID.grid);
            setPixel(px, t, k, GRID.grid);
        }
    }
    // Two-pixel border: both sides of every tile seam carry a line, so
    // the seam is a four-pixel band whichever tile wins a rounding.
    for (let t = 0; t < TILE_SIZE; t++) {
        for (const e of [0, 1, TILE_SIZE - 2, TILE_SIZE - 1]) {
            setPixel(px, t, e, GRID.border);
            setPixel(px, e, t, GRID.border);
        }
    }
    for (let t = 0; t < TILE_SIZE; t++) {
        setPixel(px, t, t, GRID.ink);
        setPixel(px, t + 1, t, GRID.ink);
    }
    template = px;
    return px;
}

/** RGBA pixels of the tile (x, y) at zoom z. */
export function renderTile(z, x, y) {
    const px = new Uint8Array(templatePixels());
    const label = `${z}/${x}/${y}`;
    const scale = Math.max(1, Math.min(3, Math.floor((TILE_SIZE - 16) / (label.length * GLYPH_ADVANCE))));
    const width = (label.length * GLYPH_ADVANCE - 1) * scale;
    const left = Math.floor((TILE_SIZE - width) / 2);
    const top = Math.floor(TILE_SIZE / 2 - (GLYPH_H * scale) / 2);
    for (let i = 0; i < label.length; i++) {
        const glyph = FONT[label[i]];
        for (let gy = 0; gy < GLYPH_H; gy++) {
            const row = glyph[gy];
            for (let gx = 0; gx < GLYPH_W; gx++) {
                if (row[gx] !== '#') continue;
                for (let sy = 0; sy < scale; sy++) {
                    for (let sx = 0; sx < scale; sx++) {
                        setPixel(px, left + (i * GLYPH_ADVANCE + gx) * scale + sx, top + gy * scale + sy, GRID.ink);
                    }
                }
            }
        }
    }
    return px;
}

function chunk(type, data) {
    const out = Buffer.alloc(data.length + 12);
    out.writeUInt32BE(data.length, 0);
    out.write(type, 4, 'ascii');
    out.set(data, 8);
    out.writeUInt32BE(crc32(out.subarray(4, 8 + data.length)), 8 + data.length);
    return out;
}

const PNG_SIGNATURE = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
const IEND = chunk('IEND', Buffer.alloc(0));

/**
 * 8-bit RGBA, non-interlaced PNG of `rgba` (width * height * 4 bytes).
 * zlib level 1: a flat test tile compresses to ~1 KB either way.
 */
export function encodePng(width, height, rgba) {
    const ihdr = Buffer.alloc(13);
    ihdr.writeUInt32BE(width, 0);
    ihdr.writeUInt32BE(height, 4);
    ihdr[8] = 8; // bit depth
    ihdr[9] = 6; // colour type RGBA
    // Each scanline is prefixed with filter type 0 (none).
    const stride = width * 4;
    const raw = Buffer.alloc(height * (stride + 1));
    for (let row = 0; row < height; row++) {
        raw.set(rgba.subarray(row * stride, (row + 1) * stride), row * (stride + 1) + 1);
    }
    return Buffer.concat([
        PNG_SIGNATURE,
        chunk('IHDR', ihdr),
        chunk('IDAT', deflateSync(raw, { level: 1 })),
        IEND,
    ]);
}

/** The chart as the charts resource lists it (MBTiles keys), around a centre. */
export function gridMetadata(lat, lon) {
    return {
        identifier: GRID.id,
        name: GRID.name,
        format: 'png',
        type: GRID.type,
        minzoom: ZOOMS[0],
        maxzoom: ZOOMS[ZOOMS.length - 1],
        bounds: [lon - HALF_LON_DEG, lat - HALF_LAT_DEG, lon + HALF_LON_DEG, lat + HALF_LAT_DEG],
        scale: 50000,
        tilemapUrl: `/signalk/chart-tiles/${GRID.id}/{z}/{x}/{y}`,
    };
}

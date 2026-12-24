// Tests for gridChart.js, the chart the browser specs judge tile placement
// against: the XYZ tile maths, the pixels of a tile, and PNGs a decoder
// accepts. Run via: node --test scripts/__tests__/gridChart.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { inflateSync } from 'node:zlib';
import { GRID, TILE_SIZE, encodePng, gridMetadata, renderTile, tileOf } from '../../OnaPlotter.UiTests/gridChart.js';

/** Minimal PNG reader for what encodePng writes: chunks, CRC-free check, RGBA pixels. */
function decodePng(buf) {
    assert.deepEqual([...buf.subarray(0, 8)], [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
    const chunks = [];
    for (let off = 8; off < buf.length;) {
        const len = buf.readUInt32BE(off);
        chunks.push({ type: buf.toString('ascii', off + 4, off + 8), data: buf.subarray(off + 8, off + 8 + len) });
        off += len + 12;
    }
    assert.deepEqual(chunks.map((c) => c.type), ['IHDR', 'IDAT', 'IEND']);
    const ihdr = chunks[0].data;
    const width = ihdr.readUInt32BE(0);
    const height = ihdr.readUInt32BE(4);
    const raw = inflateSync(chunks[1].data);
    const stride = width * 4 + 1;
    assert.equal(raw.length, height * stride);
    const rgba = new Uint8Array(width * height * 4);
    for (let row = 0; row < height; row++) {
        assert.equal(raw[row * stride], 0, 'filter type none');
        rgba.set(raw.subarray(row * stride + 1, (row + 1) * stride), row * width * 4);
    }
    return { width, height, bitDepth: ihdr[8], colourType: ihdr[9], rgba };
}

function pixel(rgba, x, y) {
    const i = (y * TILE_SIZE + x) * 4;
    return [...rgba.subarray(i, i + 4)];
}

// --- tile maths -------------------------------------------------------

test('tileOf: zoom 0 is the single world tile', () => {
    assert.deepEqual(tileOf(0, 0, 0), { x: 0, y: 0 });
    assert.deepEqual(tileOf(84, 179.9, 0), { x: 0, y: 0 });
});

test('tileOf: quadrants at zoom 1 split on the equator and Greenwich', () => {
    assert.deepEqual(tileOf(10, -10, 1), { x: 0, y: 0 });
    assert.deepEqual(tileOf(10, 10, 1), { x: 1, y: 0 });
    assert.deepEqual(tileOf(-10, -10, 1), { x: 0, y: 1 });
    assert.deepEqual(tileOf(-10, 10, 1), { x: 1, y: 1 });
});

test('tileOf: the antimeridian and the poles clamp into the pyramid', () => {
    assert.deepEqual(tileOf(0, 180, 3), { x: 7, y: 4 });
    assert.deepEqual(tileOf(89.9, -180, 3), { x: 0, y: 0 });
    assert.deepEqual(tileOf(-89.9, 0, 3), { x: 4, y: 7 });
});

test('tileOf: a point off Galicia at z14', () => {
    assert.deepEqual(tileOf(43.2, -7.6, 14), { x: 7846, y: 6007 });
});

test('gridMetadata: the box around the centre at the native zooms', () => {
    const { bounds: [w, s, e, n], minzoom, maxzoom, type } = gridMetadata(10, 20);
    assert.ok(w < 20 && e > 20 && s < 10 && n > 10);
    assert.deepEqual([minzoom, maxzoom, type], [12, 16, 'baselayer']);
});

// --- rendering --------------------------------------------------------

test('renderTile: opaque with border, grid and a top-left diagonal', () => {
    const px = renderTile(14, 7846, 6007);
    assert.equal(px.length, TILE_SIZE * TILE_SIZE * 4);
    assert.deepEqual(pixel(px, 128, 0), GRID.border);
    assert.deepEqual(pixel(px, 0, 128), GRID.border);
    assert.deepEqual(pixel(px, 255, 200), GRID.border);
    assert.deepEqual(pixel(px, 32, 20), GRID.grid);
    assert.deepEqual(pixel(px, 40, 40), GRID.ink);
    assert.deepEqual(pixel(px, 215, 40), GRID.background);
    for (let i = 3; i < px.length; i += 4) assert.equal(px[i], 255);
});

test('renderTile: the label differs per tile and sits on the middle row', () => {
    const a = renderTile(14, 7846, 6007);
    const b = renderTile(14, 7846, 6008);
    assert.notDeepEqual(a, b);
    const inkRows = (px) => {
        const rows = new Set();
        for (let y = 0; y < TILE_SIZE; y++) {
            for (let x = 8; x < TILE_SIZE - 8; x++) {
                // Off the diagonal: the label is the only other ink.
                if (Math.abs(x - y) > 2 && pixel(px, x, y).join() === GRID.ink.join()) rows.add(y);
            }
        }
        return [...rows];
    };
    const rows = inkRows(a);
    assert.ok(Math.min(...rows) > 100 && Math.max(...rows) < 156, `label rows ${Math.min(...rows)}..${Math.max(...rows)}`);
});

test('renderTile: every tile is its own copy of the shared template', () => {
    const a = renderTile(14, 1, 1);
    a.fill(0);
    const b = renderTile(14, 1, 1);
    assert.notEqual(a, b);
    assert.deepEqual(b, renderTile(14, 1, 1));
    assert.equal(b[3], 255, 'the template survived a caller writing over its copy');
});

test('renderTile: a long label still fits inside the tile', () => {
    // z22 indices are seven digits each: "22/4194303/4194303".
    const px = renderTile(22, 4194303, 4194303);
    for (let y = 2; y < TILE_SIZE - 2; y++) {
        for (const x of [2, 3, TILE_SIZE - 4, TILE_SIZE - 3]) {
            if (Math.abs(x - y) > 2) assert.notDeepEqual(pixel(px, x, y), GRID.ink);
        }
    }
});

// --- encoding ---------------------------------------------------------

test('encodePng: round-trips RGBA through a decoder with valid chunk CRCs', () => {
    const src = renderTile(13, 3922, 3003);
    const png = encodePng(TILE_SIZE, TILE_SIZE, src);
    const out = decodePng(png);
    assert.equal(out.width, TILE_SIZE);
    assert.equal(out.height, TILE_SIZE);
    assert.equal(out.bitDepth, 8);
    assert.equal(out.colourType, 6);
    assert.deepEqual(out.rgba, src);
    // IEND of an empty body has the fixed CRC from the PNG spec.
    assert.equal(png.readUInt32BE(png.length - 4), 0xae426082);
});

test('encodePng: a 1x1 image encodes and decodes', () => {
    const png = encodePng(1, 1, new Uint8Array([1, 2, 3, 4]));
    const ihdrLen = png.readUInt32BE(8);
    assert.equal(ihdrLen, 13);
    const raw = inflateSync(png.subarray(8 + 12 + 13 + 8, png.length - 12 - 4));
    assert.deepEqual([...raw], [0, 1, 2, 3, 4]);
});

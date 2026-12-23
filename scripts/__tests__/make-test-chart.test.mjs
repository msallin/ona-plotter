// Tests for make-test-chart.mjs, the bench grid-chart generator. Run via:
//   node --test scripts/__tests__/make-test-chart.test.mjs
//
// The grid charts are the placement oracle for both map engines, so the
// tests pin what an engine is judged against: the XYZ tile maths, the
// tile-directory layout @signalk/charts-plugin scans (metadata.json plus
// <z>/<x>/<y>.png), PNGs a decoder accepts, and byte-identical reruns.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, readdirSync, rmSync, existsSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { inflateSync } from 'node:zlib';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import {
    TEST_CHARTS, TILE_SIZE, ZOOMS, GENERATOR_VERSION, boundsAround, encodePng, metadataFor, staleCharts,
    requireCrc32,
    parseArgs, renderTile, tileOf, tileRange, writeTestCharts,
} from '../make-test-chart.mjs';

const SCRIPT = fileURLToPath(new URL('../make-test-chart.mjs', import.meta.url));
const [BASE, OVERLAY] = TEST_CHARTS;

function withTempDir(fn) {
    const dir = mkdtempSync(join(tmpdir(), 'ona-test-chart-'));
    try { return fn(dir); } finally { rmSync(dir, { recursive: true, force: true }); }
}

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

// Fake-data scene centre (docker/fake-data FAKE_CENTRE_LAT/LON defaults).
test('tileOf: the fake-data centre lands on the documented z14 tile', () => {
    assert.deepEqual(tileOf(43.2, -7.6, 14), { x: 7846, y: 6007 });
});

test('tileRange: covers the box with the north edge at the smallest y', () => {
    const r = tileRange(boundsAround(43.2, -7.6), 14);
    assert.deepEqual(r, { minX: 7842, maxX: 7849, minY: 6004, maxY: 6011 });
});

test('boundsAround: west, south, east, north around the centre', () => {
    const [w, s, e, n] = boundsAround(10, 20);
    assert.ok(w < 20 && e > 20 && s < 10 && n > 10);
    assert.ok(Math.abs((e - w) / 2 - 0.08) < 1e-12);
    assert.ok(Math.abs((n - s) / 2 - 0.06) < 1e-12);
});

// --- rendering --------------------------------------------------------

test('renderTile: base chart is opaque with border, grid and a top-left diagonal', () => {
    const px = renderTile(BASE, 14, 7846, 6007);
    assert.equal(px.length, TILE_SIZE * TILE_SIZE * 4);
    assert.deepEqual(pixel(px, 128, 0), BASE.border);
    assert.deepEqual(pixel(px, 0, 128), BASE.border);
    assert.deepEqual(pixel(px, 255, 200), BASE.border);
    assert.deepEqual(pixel(px, 32, 20), BASE.grid);
    assert.deepEqual(pixel(px, 40, 40), BASE.ink);
    assert.deepEqual(pixel(px, 215, 40), BASE.background);
    for (let i = 3; i < px.length; i += 4) assert.equal(px[i], 255);
});

test('renderTile: overlay is transparent apart from its marks, diagonal top-right', () => {
    const px = renderTile(OVERLAY, 14, 7846, 6007);
    assert.deepEqual(pixel(px, 40, 100), [0, 0, 0, 0]);
    assert.deepEqual(pixel(px, 215, 40), OVERLAY.ink);
    assert.deepEqual(pixel(px, 40, 40), [0, 0, 0, 0]);
    assert.deepEqual(pixel(px, 128, 255), OVERLAY.border);
});

test('renderTile: the label differs per tile and sits on the chart label row', () => {
    const a = renderTile(BASE, 14, 7846, 6007);
    const b = renderTile(BASE, 14, 7846, 6008);
    assert.notDeepEqual(a, b);
    const inkRows = (px) => {
        const rows = new Set();
        for (let y = 0; y < TILE_SIZE; y++) {
            for (let x = 8; x < TILE_SIZE - 8; x++) {
                // Off the diagonal: the label is the only other ink.
                if (Math.abs(x - y) > 2 && pixel(px, x, y).join() === BASE.ink.join()) rows.add(y);
            }
        }
        return [...rows];
    };
    const rows = inkRows(a);
    assert.ok(Math.min(...rows) > 100 && Math.max(...rows) < 156, `label rows ${Math.min(...rows)}..${Math.max(...rows)}`);
});

test('renderTile: every tile is its own copy of the shared chart template', () => {
    const a = renderTile(BASE, 14, 1, 1);
    a.fill(0);
    const b = renderTile(BASE, 14, 1, 1);
    assert.notEqual(a, b);
    assert.deepEqual(b, renderTile(BASE, 14, 1, 1));
    assert.equal(b[3], 255, 'the template survived a caller writing over its copy');
});

test('renderTile: a long label still fits inside the tile', () => {
    // z22 indices are seven digits each: "22/4194303/4194303".
    const px = renderTile(BASE, 22, 4194303, 4194303);
    for (let y = 2; y < TILE_SIZE - 2; y++) {
        for (const x of [2, 3, TILE_SIZE - 4, TILE_SIZE - 3]) {
            if (Math.abs(x - y) > 2) assert.notDeepEqual(pixel(px, x, y), BASE.ink);
        }
    }
});

// --- encoding ---------------------------------------------------------

test('encodePng: round-trips RGBA through a decoder with valid chunk CRCs', () => {
    const src = renderTile(OVERLAY, 13, 3922, 3003);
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

// --- metadata and layout ------------------------------------------------

test('metadataFor: MBTiles keys the charts plugin reads', () => {
    const md = metadataFor(OVERLAY, [-7.68, 43.14, -7.52, 43.26]);
    assert.deepEqual(md, {
        name: 'Ona test grid overlay',
        description: 'Ona Plotter placement oracle: every tile is labelled z/x/y',
        format: 'png',
        type: 'overlay',
        minzoom: 12,
        maxzoom: 16,
        bounds: [-7.68, 43.14, -7.52, 43.26],
        scale: 50000,
        onaGenerator: GENERATOR_VERSION,
    });
    assert.equal(metadataFor(BASE, [0, 0, 1, 1]).type, 'baselayer');
    assert.equal(metadataFor(BASE, [0, 0, 1, 1], [12, 13]).maxzoom, 13);
});

test('chart ids: the overlay carries the -overlay token, the base does not', () => {
    assert.deepEqual(TEST_CHARTS.map((c) => c.id), ['ona-grid', 'ona-grid-overlay']);
});

test('ZOOMS: native tiles up to the bench peak zoom (BenchScript.PeakZoom)', () => {
    assert.deepEqual(ZOOMS, [12, 13, 14, 15, 16]);
});

test('writeTestCharts: one tile directory per chart covering every zoom', () => withTempDir((dir) => {
    const count = writeTestCharts(dir, 43.2, -7.6);
    const bounds = boundsAround(43.2, -7.6);
    const expected = ZOOMS.reduce((sum, z) => {
        const r = tileRange(bounds, z);
        return sum + (r.maxX - r.minX + 1) * (r.maxY - r.minY + 1);
    }, 0);
    assert.equal(count, expected);
    assert.deepEqual(readdirSync(dir).sort(), ['ona-grid', 'ona-grid-overlay']);
    for (const chart of TEST_CHARTS) {
        const md = JSON.parse(readFileSync(join(dir, chart.id, 'metadata.json'), 'utf8'));
        assert.equal(md.type, chart.type);
        assert.deepEqual(readdirSync(join(dir, chart.id)).filter((n) => n !== 'metadata.json').sort(), ZOOMS.map(String));
        const tile = decodePng(readFileSync(join(dir, chart.id, '14', '7846', '6007.png')));
        assert.deepEqual(tile.rgba, renderTile(chart, 14, 7846, 6007));
        const { x, y } = tileOf(43.2, -7.6, 16);
        const peak = decodePng(readFileSync(join(dir, chart.id, '16', String(x), `${y}.png`)));
        assert.deepEqual(peak.rgba, renderTile(chart, 16, x, y));
    }
}));

test('writeTestCharts: a rerun writes identical bytes and drops stale tiles', () => withTempDir((dir) => {
    // Two zooms keep the three writes quick; the full set is covered above.
    const zooms = [12, 13];
    writeTestCharts(dir, 50, 1, zooms);
    assert.ok(existsSync(join(dir, 'ona-grid', '12')));
    const staleX = tileOf(50, 1, 13).x;
    writeTestCharts(dir, 43.2, -7.6, zooms);
    assert.ok(!existsSync(join(dir, 'ona-grid', '13', String(staleX))), 'tiles of the old centre removed');
    const first = readFileSync(join(dir, 'ona-grid-overlay', '13', '3922', '3003.png'));
    writeTestCharts(dir, 43.2, -7.6, zooms);
    assert.deepEqual(readFileSync(join(dir, 'ona-grid-overlay', '13', '3922', '3003.png')), first);
}));

// --- CLI ----------------------------------------------------------------

test('parseArgs: defaults follow the fake-data centre env', () => {
    assert.deepEqual(parseArgs([], {}), { out: 'docker/charts', lat: 43.2, lon: -7.6, ifStale: false, explicitCentre: false });
    assert.deepEqual(parseArgs([], { FAKE_CENTRE_LAT: '50.5', FAKE_CENTRE_LON: '-1.25' }),
        { out: 'docker/charts', lat: 50.5, lon: -1.25, ifStale: false, explicitCentre: false });
    assert.deepEqual(parseArgs(['--out', 'x', '--lat', '-80', '--lon', '179'], { FAKE_CENTRE_LAT: '1' }),
        { out: 'x', lat: -80, lon: 179, ifStale: false, explicitCentre: true });
    assert.deepEqual(parseArgs(['--if-stale', '--out', 'y'], {}),
        { out: 'y', lat: 43.2, lon: -7.6, ifStale: true, explicitCentre: false });
    assert.deepEqual(parseArgs(['--out', 'y', '--if-stale'], {}),
        { out: 'y', lat: 43.2, lon: -7.6, ifStale: true, explicitCentre: false });
});

test('parseArgs: rejects unknown flags, missing values and out-of-range centres', () => {
    assert.throws(() => parseArgs(['--zoom', '3'], {}), /unknown option --zoom/);
    assert.throws(() => parseArgs(['--out'], {}), /--out needs a value/);
    assert.throws(() => parseArgs(['--lat', 'north'], {}), /latitude NaN/);
    assert.throws(() => parseArgs(['--lat', '43abc'], {}), /latitude NaN/);
    assert.throws(() => parseArgs(['--lon', ' '], {}), /longitude NaN/);
    assert.throws(() => parseArgs(['--lat', '80.01'], {}), /latitude/);
    assert.throws(() => parseArgs(['--lon', '-179.5'], {}), /longitude/);
    assert.throws(() => parseArgs([], { FAKE_CENTRE_LON: 'x' }), /longitude NaN/);
});

test('CLI: writes both charts to --out and names them', () => withTempDir((dir) => {
    const out = execFileSync(process.execPath, [SCRIPT, '--out', dir, '--lat', '43.2', '--lon', '-7.6'], {
        encoding: 'utf8',
        env: { PATH: process.env.PATH },
    });
    assert.match(out, /Wrote ona-grid, ona-grid-overlay \(1303 tiles each, z12\/13\/14\/15\/16\)/);
    assert.ok(existsSync(join(dir, 'ona-grid-overlay', 'metadata.json')));
}));

// --- staleness ----------------------------------------------------------

test('staleCharts: missing charts are stale at the given centre', () => withTempDir((dir) => {
    assert.deepEqual(staleCharts(dir, 43.2, -7.6), { reason: 'ona-grid is missing', lat: 43.2, lon: -7.6 });
}));

test('staleCharts: charts from this generator are current', () => withTempDir((dir) => {
    writeTestCharts(dir, 50, 1, [12]);
    assert.equal(staleCharts(dir, 43.2, -7.6), null);
}));

test('staleCharts: an older generator (z12-14, no stamp) is stale at its own centre', () => withTempDir((dir) => {
    writeTestCharts(dir, 50, 1, [12]);
    for (const chart of TEST_CHARTS) {
        const file = join(dir, chart.id, 'metadata.json');
        const md = JSON.parse(readFileSync(file, 'utf8'));
        delete md.onaGenerator;
        md.maxzoom = 14;
        writeFileSync(file, JSON.stringify(md));
    }
    const stale = staleCharts(dir, 43.2, -7.6);
    assert.equal(stale.reason, `ona-grid is from generator version none, not ${GENERATOR_VERSION}`);
    assert.ok(Math.abs(stale.lat - 50) < 1e-9 && Math.abs(stale.lon - 1) < 1e-9, JSON.stringify(stale));
}));

test('CLI --if-stale: leaves current charts alone, rewrites stale ones at their centre', () => withTempDir((dir) => {
    const run = (...args) => execFileSync(process.execPath, [SCRIPT, '--out', dir, ...args], {
        encoding: 'utf8',
        env: { PATH: process.env.PATH },
    });
    writeTestCharts(dir, 50, 1, [12]);
    assert.match(run('--if-stale'), /are current/);
    assert.ok(!existsSync(join(dir, 'ona-grid', '16')), 'nothing written');

    const file = join(dir, 'ona-grid', 'metadata.json');
    const md = JSON.parse(readFileSync(file, 'utf8'));
    md.onaGenerator = GENERATOR_VERSION - 1;
    writeFileSync(file, JSON.stringify(md));
    assert.match(run('--if-stale'), /Rewriting the test charts: ona-grid is from generator version/);
    const after = JSON.parse(readFileSync(file, 'utf8'));
    assert.equal(after.maxzoom, ZOOMS[ZOOMS.length - 1]);
    assert.equal(after.onaGenerator, GENERATOR_VERSION);
    assert.ok(Math.abs((after.bounds[1] + after.bounds[3]) / 2 - 50) < 1e-6, 'kept the centre');
}));

// --- runtime floor ------------------------------------------------------

test('requireCrc32: names the Node floor instead of failing mid-write', () => {
    assert.throws(() => requireCrc32({}), /needs Node >= 22\.2 for zlib\.crc32/);
    const fn = () => 0;
    assert.equal(requireCrc32({ crc32: fn }), fn);
});

test('package.json states the same Node floor the generator needs', () => {
    const pkg = JSON.parse(readFileSync(fileURLToPath(new URL('../../package.json', import.meta.url)), 'utf8'));
    assert.equal(pkg.engines?.node, '>=22.2');
});

test('parseArgs: --lat or --lon alone makes the centre explicit', () => {
    assert.equal(parseArgs(['--lat', '50'], {}).explicitCentre, true);
    assert.equal(parseArgs(['--lon', '1'], {}).explicitCentre, true);
    assert.equal(parseArgs([], { FAKE_CENTRE_LAT: '50' }).explicitCentre, false);
});

test('staleCharts: an explicit centre wins over the stale charts\' own', () => withTempDir((dir) => {
    writeTestCharts(dir, 50, 1, [12]);
    const file = join(dir, 'ona-grid', 'metadata.json');
    const md = JSON.parse(readFileSync(file, 'utf8'));
    md.onaGenerator = GENERATOR_VERSION - 1;
    writeFileSync(file, JSON.stringify(md));

    const stale = staleCharts(dir, 43.2, -7.6, true);
    assert.equal(stale.lat, 43.2);
    assert.equal(stale.lon, -7.6);
}));

test('staleCharts: current charts for another centre are stale for an explicit one', () => withTempDir((dir) => {
    writeTestCharts(dir, 50, 1, [12]);
    assert.equal(staleCharts(dir, 43.2, -7.6, false), null);
    assert.equal(staleCharts(dir, 50, 1, true), null);
    const stale = staleCharts(dir, 43.2, -7.6, true);
    assert.match(stale.reason, /the charts are for 50\.00000, 1\.00000, not 43\.2, -7\.6/);
    assert.deepEqual([stale.lat, stale.lon], [43.2, -7.6]);
}));

test('CLI --if-stale with --lat / --lon writes the charts there', () => withTempDir((dir) => {
    writeTestCharts(dir, 50, 1, [12]);
    const out = execFileSync(process.execPath, [SCRIPT, '--out', dir, '--if-stale', '--lat', '43.2', '--lon', '-7.6'], {
        encoding: 'utf8',
        env: { PATH: process.env.PATH },
    });
    assert.match(out, /Rewriting the test charts: the charts are for 50/);
    const md = JSON.parse(readFileSync(join(dir, 'ona-grid', 'metadata.json'), 'utf8'));
    assert.ok(Math.abs((md.bounds[1] + md.bounds[3]) / 2 - 43.2) < 1e-6, 'written at the explicit centre');
}));

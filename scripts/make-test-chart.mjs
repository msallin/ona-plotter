#!/usr/bin/env node
/**
 * Writes the two bench "grid" charts as @signalk/charts-plugin tile
 * directories: the placement oracle for every map engine.
 *
 *   <out>/ona-grid/metadata.json            type "baselayer", opaque
 *   <out>/ona-grid/<z>/<x>/<y>.png
 *   <out>/ona-grid-overlay/metadata.json    type "overlay", transparent
 *   <out>/ona-grid-overlay/<z>/<x>/<y>.png
 *
 * Every tile carries its own "z/x/y" label, a 32 px grid, its border
 * and a diagonal (top-left to bottom-right on the base chart, top-right
 * to bottom-left on the overlay), so a tile drawn in the wrong place,
 * flipped (TMS vs XYZ) or stretched is visible at a glance and the two
 * charts can be told apart when stacked. The plugin serves a directory
 * chart's tiles from <dir>/<z>/<x>/<y>.<format> under
 * /signalk/chart-tiles/<directory name>/<z>/<x>/<y>; the directory name
 * is the chart id, and the "-overlay" token plus `type: "overlay"` make
 * Ona put the second chart in the overlay pane (SignalkChart.IsOverlay).
 *
 * Output is deterministic (no timestamps, fixed zlib level): a rerun on
 * the same Node build rewrites identical bytes. No dependencies: PNGs are
 * encoded with node:zlib and the label font is a 5x7 bitmap below.
 *
 * Tile URLs carry no version and the service worker caches chart tiles
 * cache-first without expiry, so after changing the drawing or the
 * centre clear the browser's tile cache (or site data) to see the new
 * tiles.
 *
 * Usage:
 *   node scripts/make-test-chart.mjs [--out docker/charts] [--lat 43.2] [--lon -7.6] [--if-stale]
 * --lat / --lon default to FAKE_CENTRE_LAT / FAKE_CENTRE_LON (the
 * fake-data scene centre), else 43.2 / -7.6.
 * --if-stale writes only when --out holds no charts, charts from another
 * GENERATOR_VERSION, or (with an explicit --lat / --lon) charts for
 * another centre. Without --lat / --lon a rewrite keeps the centre the
 * old charts were written for; an explicit centre always wins
 * (scripts/dev-sk-plugins.sh runs it on every install, without one).
 */

import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import * as zlib from 'node:zlib';
import { fileURLToPath } from 'node:url';

/**
 * zlib.crc32 (Node >= 22.2, the floor package.json `engines` states) or
 * a clear error: the PNG chunk checksums need it, and an older Node
 * would otherwise fail with "crc32 is not a function" mid-write.
 */
export function requireCrc32(zlibModule) {
    if (typeof zlibModule.crc32 !== 'function') {
        throw new Error(`make-test-chart needs Node >= 22.2 for zlib.crc32 (running ${process.version})`);
    }
    return zlibModule.crc32;
}

const crc32 = requireCrc32(zlib);
const { deflateSync } = zlib;

export const TILE_SIZE = 256;
/**
 * Zoom levels written: 12 up to the bench's peak zoom 16
 * (BenchScript.PeakZoom), so the zoom phase measures native tiles at
 * every level, never an engine's overzoom.
 */
export const ZOOMS = Object.freeze([12, 13, 14, 15, 16]);

/**
 * Stamped into every metadata.json as `onaGenerator`. Bump it with any
 * change to the tiles, the zooms or the box, so --if-stale (and with it
 * dev-sk-plugins.sh) replaces charts an older generator wrote.
 */
export const GENERATOR_VERSION = 2;
/**
 * Half extent of the chart box around the centre, in degrees. 0.06 deg
 * of latitude is 3.6 nm, so the box covers the bench's 6 nm AIS square
 * with a margin; longitude is widened for ~43 deg N.
 */
export const HALF_LAT_DEG = 0.06;
export const HALF_LON_DEG = 0.08;

/** Base chart first: it is listed, and stacked, below the overlay. */
export const TEST_CHARTS = Object.freeze([
    Object.freeze({
        id: 'ona-grid',
        name: 'Ona test grid',
        type: 'baselayer',
        background: [244, 239, 225, 255],
        grid: [205, 196, 170, 255],
        border: [40, 40, 40, 255],
        diagonal: 'tl-br',
        ink: [31, 111, 178, 255],
        labelRow: 0.5,
    }),
    Object.freeze({
        id: 'ona-grid-overlay',
        name: 'Ona test grid overlay',
        type: 'overlay',
        background: [0, 0, 0, 0],
        grid: null,
        border: [200, 0, 160, 255],
        diagonal: 'tr-bl',
        ink: [200, 0, 160, 255],
        labelRow: 0.75,
    }),
]);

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

/** Inclusive tile index range covering [west, south, east, north] at z. */
export function tileRange(bounds, z) {
    const [west, south, east, north] = bounds;
    const nw = tileOf(north, west, z);
    const se = tileOf(south, east, z);
    return { minX: nw.x, maxX: se.x, minY: nw.y, maxY: se.y };
}

/** [west, south, east, north] of the chart box around a centre. */
export function boundsAround(lat, lon) {
    return [lon - HALF_LON_DEG, lat - HALF_LAT_DEG, lon + HALF_LON_DEG, lat + HALF_LAT_DEG];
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

// The pixels every tile of a chart shares (background, grid, border,
// diagonal), drawn once per chart; each tile copies them and adds its label.
const templates = new Map();

function templateOf(chart) {
    let px = templates.get(chart);
    if (px) return px;
    px = new Uint8Array(TILE_SIZE * TILE_SIZE * 4);
    const [r, g, b, a] = chart.background;
    for (let i = 0; i < px.length; i += 4) {
        px[i] = r;
        px[i + 1] = g;
        px[i + 2] = b;
        px[i + 3] = a;
    }
    if (chart.grid) {
        for (let k = 32; k < TILE_SIZE; k += 32) {
            for (let t = 0; t < TILE_SIZE; t++) {
                setPixel(px, k, t, chart.grid);
                setPixel(px, t, k, chart.grid);
            }
        }
    }
    // Two-pixel border: both sides of every tile seam carry a line, so
    // the seam is a four-pixel band whichever tile wins a rounding.
    for (let t = 0; t < TILE_SIZE; t++) {
        for (const e of [0, 1, TILE_SIZE - 2, TILE_SIZE - 1]) {
            setPixel(px, t, e, chart.border);
            setPixel(px, e, t, chart.border);
        }
    }
    for (let t = 0; t < TILE_SIZE; t++) {
        const cx = chart.diagonal === 'tl-br' ? t : TILE_SIZE - 1 - t;
        setPixel(px, cx, t, chart.ink);
        setPixel(px, cx + 1, t, chart.ink);
    }
    templates.set(chart, px);
    return px;
}

/** RGBA pixels of one tile of `chart`. */
export function renderTile(chart, z, x, y) {
    const px = new Uint8Array(templateOf(chart));
    const label = `${z}/${x}/${y}`;
    const scale = Math.max(1, Math.min(3, Math.floor((TILE_SIZE - 16) / (label.length * GLYPH_ADVANCE))));
    const width = (label.length * GLYPH_ADVANCE - 1) * scale;
    const left = Math.floor((TILE_SIZE - width) / 2);
    const top = Math.floor(TILE_SIZE * chart.labelRow - (GLYPH_H * scale) / 2);
    for (let i = 0; i < label.length; i++) {
        const glyph = FONT[label[i]];
        for (let gy = 0; gy < GLYPH_H; gy++) {
            const row = glyph[gy];
            for (let gx = 0; gx < GLYPH_W; gx++) {
                if (row[gx] !== '#') continue;
                for (let sy = 0; sy < scale; sy++) {
                    for (let sx = 0; sx < scale; sx++) {
                        setPixel(px, left + (i * GLYPH_ADVANCE + gx) * scale + sx, top + gy * scale + sy, chart.ink);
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
 * zlib level 1: a flat test tile compresses to ~1 KB either way, and the
 * bench writes thousands of them.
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

/** The charts-plugin metadata.json (MBTiles-spec keys) for one chart. */
export function metadataFor(chart, bounds, zooms = ZOOMS) {
    return {
        name: chart.name,
        description: 'Ona Plotter placement oracle: every tile is labelled z/x/y',
        format: 'png',
        type: chart.type,
        minzoom: zooms[0],
        maxzoom: zooms[zooms.length - 1],
        bounds: bounds.map((v) => Number(v.toFixed(6))),
        scale: 50000,
        onaGenerator: GENERATOR_VERSION,
    };
}

// Centres closer than this (degrees) are the same centre: the metadata
// rounds the bounds to 6 decimals.
const CENTRE_TOLERANCE_DEG = 1e-5;

/**
 * Why the charts under `outDir` need writing: null when every test chart
 * is there from this GENERATOR_VERSION (and, for an explicit centre, was
 * written for it), else { reason, lat, lon } with the centre to write
 * them for. An explicit centre (`explicitCentre`, the CLI's --lat /
 * --lon) is always the one written; otherwise it is the existing charts'
 * own centre, so a custom --lat / --lon run survives a refresh, and
 * `lat` / `lon` when there is none to read.
 * Example: charts at z12-14 from version 1, no explicit centre ->
 * { reason: 'ona-grid is from generator version 1, not 2', lat: <their centre>, lon: <their centre> }.
 */
export function staleCharts(outDir, lat, lon, explicitCentre = false) {
    let centre = null;
    const target = () => (explicitCentre || centre === null ? { lat, lon } : centre);
    for (const chart of TEST_CHARTS) {
        let md;
        try {
            md = JSON.parse(readFileSync(join(outDir, chart.id, 'metadata.json'), 'utf8'));
        } catch {
            return { reason: `${chart.id} is missing`, ...target() };
        }
        const b = Array.isArray(md.bounds) && md.bounds.length === 4 && md.bounds.every(Number.isFinite) ? md.bounds : null;
        centre ??= b ? { lat: (b[1] + b[3]) / 2, lon: (b[0] + b[2]) / 2 } : null;
        if (md.onaGenerator !== GENERATOR_VERSION) {
            return {
                reason: `${chart.id} is from generator version ${md.onaGenerator ?? 'none'}, not ${GENERATOR_VERSION}`,
                ...target(),
            };
        }
    }
    if (explicitCentre && (centre === null
        || Math.abs(centre.lat - lat) > CENTRE_TOLERANCE_DEG || Math.abs(centre.lon - lon) > CENTRE_TOLERANCE_DEG)) {
        const was = centre === null ? 'an unknown centre' : `${centre.lat.toFixed(5)}, ${centre.lon.toFixed(5)}`;
        return { reason: `the charts are for ${was}, not ${lat}, ${lon}`, lat, lon };
    }
    return null;
}

/**
 * Writes every test chart under `outDir` at `zooms` (ascending; all of
 * ZOOMS unless a test asks for fewer), replacing earlier output of the
 * same ids. Returns the number of tiles written per chart.
 */
export function writeTestCharts(outDir, lat, lon, zooms = ZOOMS) {
    const bounds = boundsAround(lat, lon);
    // Every chart shares the bounds, so each holds the same tiles.
    const tilesPerChart = zooms.reduce((sum, z) => {
        const r = tileRange(bounds, z);
        return sum + (r.maxX - r.minX + 1) * (r.maxY - r.minY + 1);
    }, 0);
    for (const chart of TEST_CHARTS) {
        const dir = join(outDir, chart.id);
        rmSync(dir, { recursive: true, force: true });
        mkdirSync(dir, { recursive: true });
        writeFileSync(join(dir, 'metadata.json'), JSON.stringify(metadataFor(chart, bounds, zooms), null, 2) + '\n');
        for (const z of zooms) {
            const r = tileRange(bounds, z);
            for (let x = r.minX; x <= r.maxX; x++) {
                mkdirSync(join(dir, String(z), String(x)), { recursive: true });
                for (let y = r.minY; y <= r.maxY; y++) {
                    const png = encodePng(TILE_SIZE, TILE_SIZE, renderTile(chart, z, x, y));
                    writeFileSync(join(dir, String(z), String(x), `${y}.png`), png);
                }
            }
        }
    }
    return tilesPerChart;
}

/** A decimal degree string as a number; NaN for "", "43abc" and the like. */
function toDegrees(text) {
    return text.trim() === '' ? Number.NaN : Number(text);
}

/** Parses `--out DIR --lat N --lon N --if-stale`; unknown flags and bad numbers throw. */
export function parseArgs(argv, env) {
    const opts = {
        out: 'docker/charts',
        lat: toDegrees(env.FAKE_CENTRE_LAT || '43.2'),
        lon: toDegrees(env.FAKE_CENTRE_LON || '-7.6'),
        ifStale: false,
        // True once --lat or --lon is given: that centre beats the one
        // stale charts were written for.
        explicitCentre: false,
    };
    for (let i = 0; i < argv.length; i += 2) {
        const flag = argv[i];
        if (flag === '--if-stale') {
            opts.ifStale = true;
            i--;
            continue;
        }
        const value = argv[i + 1];
        if (value === undefined) throw new Error(`${flag} needs a value`);
        if (flag === '--out') opts.out = value;
        else if (flag === '--lat') { opts.lat = toDegrees(value); opts.explicitCentre = true; }
        else if (flag === '--lon') { opts.lon = toDegrees(value); opts.explicitCentre = true; }
        else throw new Error(`unknown option ${flag}`);
    }
    if (!(Math.abs(opts.lat) <= 80)) throw new Error(`latitude ${opts.lat} is not within +-80`);
    if (!(Math.abs(opts.lon) <= 179)) throw new Error(`longitude ${opts.lon} is not within +-179`);
    return opts;
}

/**
 * The command line: writes the charts `argv` asks for at `zooms` (all of
 * ZOOMS unless a test asks for fewer) and says through `log` what it did.
 */
export function run(argv, env, log, zooms = ZOOMS) {
    const opts = parseArgs(argv, env);
    let { lat, lon } = opts;
    if (opts.ifStale) {
        const stale = staleCharts(opts.out, lat, lon, opts.explicitCentre);
        if (stale === null) {
            log(`Test charts in ${opts.out} are current (generator version ${GENERATOR_VERSION})`);
            return;
        }
        log(`Rewriting the test charts: ${stale.reason}`);
        ({ lat, lon } = stale);
    }
    const count = writeTestCharts(opts.out, lat, lon, zooms);
    log(`Wrote ${TEST_CHARTS.map((c) => c.id).join(', ')} (${count} tiles each, z${zooms.join('/')}) to ${opts.out}`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    run(process.argv.slice(2), process.env, console.log);
}

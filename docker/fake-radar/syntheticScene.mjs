// Synthetic radar picture for the fake radar when no capture is
// mounted: a sweep over a fixed little world (two targets and a stretch
// of coastline north of the scene centre, plus sea clutter around the
// antenna), sampled spoke by spoke from wherever the own vessel is.
//
// The world is fixed in true coordinates, so the echoes sit still on
// the chart while the fake-data vessel circles and turns: a misplaced
// heading or bearing in Ona shows as echoes sliding off their spots.
//
// Pure: every function is a function of its arguments and the seed. No
// clock reads, no Math.random. radarProvider.mjs does the timing.

export const METRES_PER_DEG_LAT = 111_320;

export const SPOKES_PER_REVOLUTION = 2048;
export const MAX_SPOKE_LENGTH = 512;
export const ROTATIONS_PER_MINUTE = 24;
const SUPPORTED_RANGES = [463, 926, 1852, 3704, 7408, 14816];
export const DEFAULT_RANGE = 3704;

// Legend bytes (see LEGEND): 1-4 weak, 5-9 medium, 10-15 strong.
const CLUTTER_MAX = 4;
const COAST = 14;
const TARGET_CORE = 15;
const TARGET_EDGE = 10;

// World features in metres east / north of the scene centre.
export const TARGETS = Object.freeze([
    Object.freeze({ east: 700, north: 500, radius: 50 }),
    Object.freeze({ east: -600, north: -800, radius: 35 }),
]);
// Land is a disk whose southern rim is the coastline, 1200 m north of
// the centre; only the first COAST_DEPTH_M of land returns an echo
// (the rest is in the coast's radar shadow).
export const LAND = Object.freeze({ east: 0, north: 3200, radius: 2000 });
const COAST_DEPTH_M = 150;
// Sea clutter reaches this far from the antenna, thinning with range.
const CLUTTER_RANGE_M = 300;
// Share of the cells that return clutter right at the antenna.
const CLUTTER_DENSITY = 0.6;

/** Mayara-shaped legend: 16 byte values, weak blue to strong red. */
export const LEGEND = Object.freeze({
    lowReturn: 1,
    mediumReturn: 5,
    strongReturn: 10,
    pixelColors: 16,
    pixels: [
        { type: 'normal', color: '#00000000' },
        ...[1, 2, 3, 4].map(() => ({ type: 'normal', color: '#0050c8ff' })),
        ...[5, 6, 7, 8, 9].map(() => ({ type: 'normal', color: '#00c850ff' })),
        ...[10, 11, 12, 13, 14, 15].map(() => ({ type: 'normal', color: '#e02020ff' })),
    ],
});

/** Spokes the antenna turns through per millisecond. */
export const SPOKES_PER_MS = SPOKES_PER_REVOLUTION * ROTATIONS_PER_MINUTE / 60_000;

/**
 * Local metres east / north of `centre` for a position. Equirectangular:
 * exact enough over the few nautical miles a radar sees.
 * Example: centre 43.2/-7.6, position 43.2045/-7.6 -> { east: 0, north: ~501 }
 */
export function toLocalMetres(centre, position) {
    const north = (position.latitude - centre.latitude) * METRES_PER_DEG_LAT;
    const east = (position.longitude - centre.longitude) * METRES_PER_DEG_LAT
        * Math.cos(centre.latitude * Math.PI / 180);
    return { east, north };
}

// Integer hash of the inputs -> [0, 1). Deterministic noise for clutter.
function noise(seed, revolution, spoke, cell) {
    let h = Math.imul(seed ^ 0x9E3779B9, 0x85EBCA6B);
    h = Math.imul(h ^ revolution, 0xC2B2AE35);
    h = Math.imul(h ^ spoke, 0x27D4EB2F);
    h = Math.imul(h ^ cell, 0x165667B1);
    h ^= h >>> 15;
    h = Math.imul(h, 0x2C1B3C6D);
    h ^= h >>> 12;
    return (h >>> 0) / 4294967296;
}

/** Echo byte of the world at a point (metres from the scene centre). */
export function echoAt(east, north) {
    for (const t of TARGETS) {
        const d = Math.hypot(east - t.east, north - t.north);
        if (d <= t.radius) return d <= t.radius * 0.6 ? TARGET_CORE : TARGET_EDGE;
    }
    const depth = LAND.radius - Math.hypot(east - LAND.east, north - LAND.north);
    if (depth >= 0 && depth <= COAST_DEPTH_M) return COAST;
    return 0;
}

/**
 * One spoke's pixels: `length` cells out to `rangeM`, looking along the
 * true bearing `bearingRad` from `origin` (metres from the centre).
 * `revolution` and `spoke` vary the clutter from sweep to sweep.
 *
 * @returns {Uint8Array}
 */
export function renderSpoke({ origin, bearingRad, rangeM, length, seed, revolution, spoke }) {
    const data = new Uint8Array(length);
    const sin = Math.sin(bearingRad);
    const cos = Math.cos(bearingRad);
    const cell = rangeM / length;
    for (let i = 0; i < length; i++) {
        const r = (i + 0.5) * cell;
        let v = echoAt(origin.east + r * sin, origin.north + r * cos);
        if (v === 0 && r < CLUTTER_RANGE_M) {
            const n = noise(seed, revolution, spoke, i);
            const density = 1 - r / CLUTTER_RANGE_M;
            if (n < density * CLUTTER_DENSITY) v = 1 + Math.floor(n / CLUTTER_DENSITY * CLUTTER_MAX) % CLUTTER_MAX;
        }
        data[i] = v;
    }
    return data;
}

/** The fake radar's /capabilities body (mayara shape, as Ona reads it). */
export function syntheticCapabilities() {
    return {
        maxRange: SUPPORTED_RANGES[SUPPORTED_RANGES.length - 1],
        minRange: SUPPORTED_RANGES[0],
        supportedRanges: [...SUPPORTED_RANGES],
        spokesPerRevolution: SPOKES_PER_REVOLUTION,
        maxSpokeLength: MAX_SPOKE_LENGTH,
        pixelValues: LEGEND.pixelColors,
        legend: LEGEND,
        hasDoppler: false,
        hasDualRadar: false,
        hasDualRange: false,
        hasSparseSpokes: false,
        noTransmitSectors: 0,
        stationary: false,
        controls: {
            power: { id: 0, name: 'Power', category: 'base', dataType: 'number', minValue: 0, maxValue: 2, stepValue: 1,
                descriptions: { 0: 'Off', 1: 'Standby', 2: 'Transmit' } },
            range: { id: 1, name: 'Range', category: 'base', dataType: 'number', minValue: SUPPORTED_RANGES[0],
                maxValue: SUPPORTED_RANGES[SUPPORTED_RANGES.length - 1], units: 'm', validValues: [...SUPPORTED_RANGES] },
            gain: { id: 2, name: 'Gain', category: 'base', dataType: 'number', minValue: 0, maxValue: 100, stepValue: 1, hasAuto: true },
        },
    };
}

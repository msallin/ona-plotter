// Pure scene generator for the fake-data pump (index.js does the I/O).
//
// Everything here is a function of the parsed config, the tick / elapsed
// time and a timestamp passed in, so a given FAKE_SEED reproduces the
// same deltas byte for byte (scene.test.mjs pins this). No clock reads,
// no Math.random.
//
// Knobs (all optional; read by parseConfig):
//   FAKE_SEED          PRNG seed (default 42)
//   FAKE_TICK_MS       own-vessel tick (default 1000)
//   FAKE_CENTRE_LAT/LON scene centre (default 43.2 / -7.6)
//   FAKE_AIS_COUNT     AIS targets (default 5): the five named vessels,
//                      then N-5 seeded extras inside a 6 nm box around
//                      the centre. Below 5 the first N named vessels.
//   FAKE_AIS_RATE_HZ   AIS emit rate; unset = once per own-vessel tick
//   FAKE_TRACK_LOOPS   own-vessel laps before it stops at the lap start
//                      (default 0 = circle forever). Bounds the track
//                      length, e.g. so a soak run's memory is not
//                      dominated by a growing track.
//   FAKE_ATONS         1 (default) puts a fixed set of AIS aids to
//                      navigation around the centre; 0 leaves them out.

// Static data (own design draft, AIS name / MMSI / ship type / callsign)
// goes out on a stream's first send and then every STATIC_EVERY_SENDS
// sends, like a real transponder repeating its static report, instead of
// riding along with every position. A client that connects in between
// gets it at once (staticDeltas).
export const STATIC_EVERY_SENDS = 60;

// True on the sends that carry static data; `sendIndex` counts a
// stream's sends from 0. Example: 0, 60, 120 -> true; 1, 59 -> false.
export function isStaticSend(sendIndex) {
    return sendIndex >= 0 && sendIndex % STATIC_EVERY_SENDS === 0;
}

// Deterministic PRNG so a given seed produces the same run.
export function mulberry32(a) {
    return function () {
        let t = (a += 0x6D2B79F5);
        t = Math.imul(t ^ (t >>> 15), t | 1);
        t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}

// MMSIs 211999001..211999999 are the dev range used here, so 999 is the
// most targets that stay unique.
export const MAX_AIS_COUNT = 999;
const MMSI_BASE = 211999000;

const METRES_PER_DEG_LAT = 111000;
const NM = 1852;
// 6 nm box centred on the scene centre: +-3 nm on each axis.
export const EXTRAS_HALF_BOX_M = 3 * NM;

const CIRCLE_RADIUS_DEG = 0.01;         // ~1 km
export const CIRCLE_PERIOD_SEC = 600;   // 10 min per lap
const BOAT_SPEED_MS = 2.57;             // ~5 kn

// The extras draw from their own PRNG stream so adding targets never
// shifts the own-vessel jitter sequence (which seeds from FAKE_SEED
// directly).
const EXTRAS_SEED_SALT = 0x5EED_A15;

function readNumber(env, name, fallback, parse, isValid, rule) {
    const raw = env[name];
    if (raw === undefined || raw.trim() === '') return fallback;
    const value = parse(raw.trim());
    if (!isValid(value)) {
        throw new Error(`${name}=${JSON.stringify(raw)} is invalid: expected ${rule}`);
    }
    return value;
}

const isInt = s => /^-?\d+$/.test(s);
const parseIntStrict = s => (isInt(s) ? parseInt(s, 10) : NaN);

// Reads the FAKE_* knobs. Throws on a malformed value so a typo in a
// compose file fails the container at start instead of silently running
// the default scene.
// Example: { FAKE_AIS_COUNT: '200', FAKE_AIS_RATE_HZ: '0.5' }
//       -> { aisCount: 200, aisRateHz: 0.5, seed: 42, tickMs: 1000, ... }
export function parseConfig(env) {
    const tickMs = readNumber(env, 'FAKE_TICK_MS', 1000, parseIntStrict,
        v => Number.isInteger(v) && v > 0, 'a positive integer (ms)');
    return {
        seed: readNumber(env, 'FAKE_SEED', 42, parseIntStrict,
            Number.isInteger, 'an integer'),
        tickMs,
        centreLat: readNumber(env, 'FAKE_CENTRE_LAT', 43.2, Number,
            v => Number.isFinite(v) && v > -85 && v < 85, 'a latitude in (-85, 85)'),
        centreLon: readNumber(env, 'FAKE_CENTRE_LON', -7.6, Number,
            v => Number.isFinite(v) && v >= -180 && v <= 180, 'a longitude in [-180, 180]'),
        aisCount: readNumber(env, 'FAKE_AIS_COUNT', 5, parseIntStrict,
            v => Number.isInteger(v) && v >= 0 && v <= MAX_AIS_COUNT,
            `an integer in [0, ${MAX_AIS_COUNT}]`),
        // null = emit AIS on the own-vessel tick (the historical cadence).
        aisRateHz: readNumber(env, 'FAKE_AIS_RATE_HZ', null, Number,
            v => Number.isFinite(v) && v > 0 && v <= 50, 'a rate in (0, 50] Hz'),
        trackLoops: readNumber(env, 'FAKE_TRACK_LOOPS', 0, parseIntStrict,
            v => Number.isInteger(v) && v >= 0, 'a non-negative integer (0 = forever)'),
        atons: readNumber(env, 'FAKE_ATONS', 1, parseIntStrict, v => v === 0 || v === 1, '0 or 1') === 1,
        // 0 takes a free port.
        listenPort: readNumber(env, 'FAKE_LISTEN_PORT', 10111, parseIntStrict,
            v => Number.isInteger(v) && v >= 0 && v <= 65535, 'a port'),
    };
}

// --- Own vessel ---
// Circles a small loop around the centre. Gives a track that exercises
// the TrackBuffer and makes AIS targets pass within guard-zone distance.
// `rng` is consumed exactly four times per call (depth, tws, awa, aws)
// whether or not the boat has stopped, so the jitter stream is stable.
// `tick` is the pump's 1-based tick (its first send is tick 1).
export function ownVesselDelta(cfg, tick, rng, timestamp) {
    const t = (tick * cfg.tickMs) / 1000;
    const lapsDone = cfg.trackLoops > 0 && t >= cfg.trackLoops * CIRCLE_PERIOD_SEC;
    const theta = lapsDone
        ? 2 * Math.PI * cfg.trackLoops
        : (2 * Math.PI * t) / CIRCLE_PERIOD_SEC;
    const lat = cfg.centreLat + CIRCLE_RADIUS_DEG * Math.sin(theta);
    const lon = cfg.centreLon + CIRCLE_RADIUS_DEG * Math.cos(theta);
    // The heading is the tangent; theta runs from east through north.
    const cog = wrapRadians(-theta);
    const depth = 8.0 + 4.0 * Math.sin(theta * 3) + (rng() - 0.5) * 0.3;
    const twd = Math.PI;                                 // southerly
    const tws = 7.5 + (rng() - 0.5) * 0.4;               // ~15 kn
    const awa = 0.6 + (rng() - 0.5) * 0.1;
    const aws = 9.0 + (rng() - 0.5) * 0.3;

    const values = [
        { path: 'navigation.position', value: { latitude: lat, longitude: lon } },
        { path: 'navigation.speedOverGround', value: lapsDone ? 0 : BOAT_SPEED_MS },
        { path: 'navigation.courseOverGroundTrue', value: cog },
        { path: 'navigation.headingTrue', value: cog },
        { path: 'environment.depth.belowTransducer', value: depth },
        { path: 'environment.wind.directionTrue', value: twd },
        { path: 'environment.wind.speedTrue', value: tws },
        { path: 'environment.wind.angleApparent', value: awa },
        { path: 'environment.wind.speedApparent', value: aws },
    ];
    // Design data on the first tick and then every STATIC_EVERY_SENDS ticks
    // (once a minute at the default 1 s tick), so
    // OnaPlotter's DraftFromSignalK auto-fills at once without hammering
    // the bus.
    if (isStaticSend(tick - 1)) values.push(...OWN_STATIC_VALUES);
    return { context: 'vessels.self', updates: [{ timestamp, values }] };
}

const OWN_STATIC_VALUES = [
    { path: 'design.draft.current', value: 1.8 },
    { path: 'design.draft.maximum', value: 2.0 },
];

// --- AIS targets ---
// Five named vessels at fixed offsets (degrees from the centre). One
// crosses near the guard zone on a predictable cadence; one loiters; the
// rest hold steady courses. Each turns back NAMED_REACH_M from its start, and
// again as far on the other side of it, so all stay near the boat however long
// the stack runs.
const NAMED_TARGETS = [
    { name: 'SALTY BREEZE', mmsi: '211999001', shipType: 36, callsign: 'DEV01',
        offsetLat: 0.015, offsetLon: 0.010, sog: 2.0, cog: Math.PI * 0.75 },
    { name: 'ATLANTIC STAR', mmsi: '211999002', shipType: 70, callsign: 'DEV02',
        offsetLat: -0.010, offsetLon: 0.020, sog: 6.5, cog: Math.PI * 1.1 },
    { name: 'MOORED PETE', mmsi: '211999003', shipType: 30, callsign: 'DEV03',
        offsetLat: 0.003, offsetLon: -0.005, sog: 0.0, cog: 0 },
    { name: 'FERRY JANET', mmsi: '211999004', shipType: 60, callsign: 'DEV04',
        offsetLat: -0.020, offsetLon: -0.012, sog: 10.0, cog: Math.PI * 0.3 },
    { name: 'FISH KING', mmsi: '211999005', shipType: 30, callsign: 'DEV05',
        offsetLat: 0.020, offsetLon: -0.018, sog: 3.0, cog: Math.PI * 1.8 },
];

// How far a named target goes from its start before it turns back.
export const NAMED_REACH_M = NM;

// Fishing, sailing, pleasure, tug, passenger, cargo, tanker.
const EXTRA_SHIP_TYPES = [30, 36, 37, 52, 60, 70, 80];
const KN = NM / 3600;

// Builds the target list: named vessels first, then seeded extras.
// Extras carry their start offset in metres (north, east) and bounce off
// the 6 nm box walls (see foldIntoBox) so a long soak keeps all of them
// in view at constant density.
export function buildAisTargets(cfg) {
    const named = NAMED_TARGETS.slice(0, cfg.aisCount).map(v => ({ ...v, kind: 'named' }));
    const rng = mulberry32(cfg.seed ^ EXTRAS_SEED_SALT);
    const extras = [];
    for (let i = NAMED_TARGETS.length + 1; i <= cfg.aisCount; i++) {
        const id = String(i).padStart(3, '0');
        const northM = (rng() * 2 - 1) * EXTRAS_HALF_BOX_M;
        const eastM = (rng() * 2 - 1) * EXTRAS_HALF_BOX_M;
        const shipType = EXTRA_SHIP_TYPES[Math.floor(rng() * EXTRA_SHIP_TYPES.length)];
        // One in five sits still; the rest make 0.5..12 kn.
        const moving = rng() >= 0.2;
        const sog = moving ? (0.5 + rng() * 11.5) * KN : 0;
        const cog = rng() * 2 * Math.PI;
        extras.push({
            kind: 'extra', name: `TARGET ${id}`, mmsi: String(MMSI_BASE + i),
            shipType, callsign: `BN${id}`, northM, eastM, sog, cog,
        });
    }
    return named.concat(extras);
}

// Folds an unbounded 1-D offset into [-h, h] as a ball bouncing between
// two walls (a triangle wave of period 4h). Returns the folded offset and
// the direction sign (+1 moving as launched, -1 reflected).
// Example (h = 10): u = 12 -> { pos: 8, sign: -1 }; u = -25 -> { pos: 5, sign: -1 }
// (u = -25 passed the -10 wall 15 m ago and is coming back up).
export function foldIntoBox(u, h) {
    const period = 4 * h;
    const p = (((u + h) % period) + period) % period;
    return p < 2 * h ? { pos: p - h, sign: 1 } : { pos: 3 * h - p, sign: -1 };
}

function wrapRadians(a) {
    const twoPi = 2 * Math.PI;
    return ((a % twoPi) + twoPi) % twoPi;
}

// Position and course of a target `tSec` seconds into the run.
export function targetStateAt(cfg, v, tSec) {
    const cosLat = Math.cos(cfg.centreLat * Math.PI / 180);
    if (v.kind === 'named') {
        const { pos, sign } = foldIntoBox(v.sog * tSec, NAMED_REACH_M);
        return {
            latitude: cfg.centreLat + (v.offsetLat + (Math.cos(v.cog) * pos) / METRES_PER_DEG_LAT),
            longitude: cfg.centreLon + (v.offsetLon + (Math.sin(v.cog) * pos) / (METRES_PER_DEG_LAT * cosLat)),
            cog: sign > 0 ? v.cog : wrapRadians(v.cog + Math.PI),
        };
    }
    const vN = v.sog * Math.cos(v.cog);
    const vE = v.sog * Math.sin(v.cog);
    const n = foldIntoBox(v.northM + vN * tSec, EXTRAS_HALF_BOX_M);
    const e = foldIntoBox(v.eastM + vE * tSec, EXTRAS_HALF_BOX_M);
    return {
        latitude: cfg.centreLat + n.pos / METRES_PER_DEG_LAT,
        longitude: cfg.centreLon + e.pos / (METRES_PER_DEG_LAT * cosLat),
        // A reflection flips that velocity component, so the reported
        // course follows the actual direction of travel.
        cog: v.sog === 0 ? v.cog : wrapRadians(Math.atan2(e.sign * vE, n.sign * vN)),
    };
}

// One delta per target at `tSec` into the run. `sendIndex` counts the
// AIS stream's sends from 0: static sends (isStaticSend) add the name,
// MMSI, ship type and callsign to the position report.
export function aisDeltas(cfg, targets, tSec, timestamp, sendIndex) {
    const withStatic = isStaticSend(sendIndex);
    return targets.map(v => {
        const s = targetStateAt(cfg, v, tSec);
        const values = [
            { path: 'navigation.position', value: { latitude: s.latitude, longitude: s.longitude } },
            { path: 'navigation.speedOverGround', value: v.sog },
            { path: 'navigation.courseOverGroundTrue', value: s.cog },
        ];
        if (withStatic) {
            const [identity, ...rest] = aisStaticValues(v);
            values.unshift(identity);
            values.push(...rest);
        }
        return aisDelta(v, timestamp, values);
    });
}

function aisStaticValues(v) {
    return [
        { path: '', value: { name: v.name, mmsi: v.mmsi } },
        { path: 'design.aisShipType', value: { id: v.shipType } },
        { path: 'communication.callsignVhf', value: v.callsign },
    ];
}

function aisDelta(v, timestamp, values) {
    return {
        context: `vessels.urn:mrn:imo:mmsi:${v.mmsi}`,
        updates: [{ timestamp, values }],
    };
}

// The static data alone, own vessel and every target. A reader that
// connects after a static send would otherwise hold positions without
// name or ship type until the next one, STATIC_EVERY_SENDS sends later.
export function staticDeltas(targets, timestamp) {
    return [
        { context: 'vessels.self', updates: [{ timestamp, values: OWN_STATIC_VALUES }] },
        ...targets.map(v => aisDelta(v, timestamp, aisStaticValues(v))),
    ];
}

// --- Aids to navigation ---
// AIS Type 21 marks at fixed offsets (degrees from the centre), one of each
// kind the chart draws: the four cardinals outside the own vessel's
// 0.01 degree circle, and inside it a lateral pair, a virtual isolated
// danger (a wreck warning with nothing in the water) and a safe-water
// mark, each well clear of the circle, so the own boat never covers one.
// MMSIs 992111001.. are the dev AtoN range.
export const ATONS = [
    { mmsi: '992111001', name: 'NORTH ROCK', typeId: 9, typeName: 'Cardinal Mark N', offsetLat: 0.015, offsetLon: 0.000 },
    { mmsi: '992111002', name: 'EAST ROCK', typeId: 10, typeName: 'Cardinal Mark E', offsetLat: 0.000, offsetLon: 0.020 },
    { mmsi: '992111003', name: 'SOUTH ROCK', typeId: 11, typeName: 'Cardinal Mark S', offsetLat: -0.015, offsetLon: 0.000 },
    { mmsi: '992111004', name: 'WEST ROCK', typeId: 12, typeName: 'Cardinal Mark W', offsetLat: 0.000, offsetLon: -0.020 },
    { mmsi: '992111005', name: 'RED 1', typeId: 13, typeName: 'Port hand Mark', offsetLat: 0.004, offsetLon: -0.004 },
    { mmsi: '992111006', name: 'GREEN 2', typeId: 14, typeName: 'Starboard hand Mark', offsetLat: 0.004, offsetLon: 0.004 },
    { mmsi: '992111007', name: 'WRECK', typeId: 28, typeName: 'Isolated danger', offsetLat: -0.004, offsetLon: 0.004,
        virtual: true },
    { mmsi: '992111008', name: 'FAIRWAY', typeId: 29, typeName: 'Safe Water', offsetLat: -0.004, offsetLon: -0.004 },
];

// One delta per AtoN (none with FAKE_ATONS=0): the identity bundle plugins
// send (name, MMSI), its position, type and virtual flag. The marks do not
// move, so every send is the same report.
export function atonDeltas(cfg, timestamp) {
    if (!cfg.atons) return [];
    return ATONS.map(a => ({
        context: `atons.urn:mrn:imo:mmsi:${a.mmsi}`,
        updates: [{
            timestamp,
            values: [
                { path: '', value: { name: a.name, mmsi: a.mmsi } },
                { path: 'navigation.position',
                    value: { latitude: cfg.centreLat + a.offsetLat, longitude: cfg.centreLon + a.offsetLon } },
                { path: 'atonType', value: { id: a.typeId, name: a.typeName } },
                { path: 'virtual', value: a.virtual === true },
            ],
        }],
    }));
}

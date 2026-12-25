// The fake radar behind the Signal K Radar API 3.4: the provider methods
// signalk-server's /signalk/v2/api/vessels/self/radars routes call, and
// the spoke pump that feeds the server's binary stream manager (which
// serves .../radars/{id}/spokes). index.js wires it into the server.
//
// Two sources:
//   * replay: a `.spokes` capture (see captureFile.mjs), its frames sent
//     at the recorded cadence, looping, byte for byte except each spoke's
//     lat / lon, which are patched in place with the own position (else
//     the scene centre) so a capture recorded elsewhere draws in this scene;
//     /capabilities answers with the recorded body so the legend and
//     geometry match the data.
//   * synthetic (no capture): syntheticScene.mjs sampled from the own
//     vessel's position and true heading as the server knows them.
//
// Like mayara, the radar starts in the power FAKE_RADAR_POWER names
// (transmit unless told otherwise), answers /state with status and
// controls, and publishes power, range and any antenna offset on the v1 stream as
// radars.{id}.controls.* when they change (no heartbeat). A radar in
// standby sends no spokes, so Ona opens no overlay until it transmits.
//
// Everything with a side effect comes in through `io`, so the tests
// drive the pump with a fake clock and capture what it emits.

import { encodeRadarMessage, relocateSpokes } from './spokeEncoder.mjs';
import { ReplayCursor, parseCapture } from './captureFile.mjs';
import {
    DEFAULT_RANGE, MAX_SPOKE_LENGTH, METRES_PER_DEG_LAT, SPOKES_PER_MS, SPOKES_PER_REVOLUTION,
    renderSpoke, syntheticCapabilities, toLocalMetres,
} from './syntheticScene.mjs';

/** How often the pump wakes to send what is due. */
export const FRAME_INTERVAL_MS = 40;
/** Most spokes in one synthetic frame; a late tick sends the rest next time. */
export const MAX_SPOKES_PER_FRAME = 128;

// Power control values, as mayara and Ona's RadarPower use them.
export const POWER = Object.freeze({ off: 0, standby: 1, transmit: 2 });
const STATUS_BY_POWER = Object.freeze({ 0: 'off', 1: 'standby', 2: 'transmit' });

/**
 * Reads the fake radar's knobs. Throws on a malformed value so a typo in
 * a compose file fails the plugin at start, not silently.
 *   FAKE_RADAR_ID       radar id (default fake0)
 *   FAKE_RADAR_CAPTURE  path to a .spokes capture; unset = defaultCapturePath
 *                       when that file exists, else synthetic
 *   FAKE_RADAR_SEED     clutter noise seed (default 42)
 *   FAKE_RADAR_POWER    power at start: transmit (default), standby or off
 *   FAKE_RADAR_ANTENNA  "forward,starboard" metres of the synthetic radar's
 *                       antenna from the GPS, e.g. "-30,10"; unset = on the
 *                       GPS, without the controls that say so. A replay
 *                       ignores it: its capture has its own antenna
 *   FAKE_CENTRE_LAT/LON world centre, shared with fake-data (43.2 / -7.6)
 * Example: { FAKE_RADAR_ID: 'nav1' } -> { radarId: 'nav1', seed: 42, power: 2, ... }
 */
export function parseRadarConfig(env, defaultCapturePath, fileExists) {
    const radarId = (env.FAKE_RADAR_ID ?? '').trim() || 'fake0';
    if (!/^[A-Za-z0-9_-]+$/.test(radarId)) throw new Error(`FAKE_RADAR_ID=${JSON.stringify(radarId)} is invalid: expected [A-Za-z0-9_-]+`);
    const seedRaw = (env.FAKE_RADAR_SEED ?? '').trim();
    if (seedRaw !== '' && !/^-?\d+$/.test(seedRaw)) throw new Error(`FAKE_RADAR_SEED=${JSON.stringify(seedRaw)} is invalid: expected an integer`);
    const lat = readCoordinate(env, 'FAKE_CENTRE_LAT', 43.2, 85);
    const lon = readCoordinate(env, 'FAKE_CENTRE_LON', -7.6, 180);
    const powerRaw = (env.FAKE_RADAR_POWER ?? '').trim().toLowerCase();
    if (powerRaw !== '' && !Object.hasOwn(POWER, powerRaw)) {
        throw new Error(`FAKE_RADAR_POWER=${JSON.stringify(env.FAKE_RADAR_POWER)} is invalid: expected transmit, standby or off`);
    }
    const explicit = (env.FAKE_RADAR_CAPTURE ?? '').trim();
    let capturePath = null;
    if (explicit !== '') capturePath = explicit;
    else if (defaultCapturePath && fileExists(defaultCapturePath)) capturePath = defaultCapturePath;
    return {
        radarId,
        seed: seedRaw === '' ? 42 : parseInt(seedRaw, 10),
        antenna: readAntenna(env.FAKE_RADAR_ANTENNA),
        power: powerRaw === '' ? POWER.transmit : POWER[powerRaw],
        centre: { latitude: lat, longitude: lon },
        capturePath,
    };
}

// "-30,10" -> { forward: -30, starboard: 10 }, "" -> null. Mayara's limit
// is 100 m either way.
function readAntenna(value) {
    const raw = (value ?? '').trim();
    if (raw === '') return null;
    const parts = raw.split(',').map((p) => (p.trim() === '' ? NaN : Number(p)));
    if (parts.length !== 2 || !parts.every((v) => Math.abs(v) <= 100)) {
        throw new Error(`FAKE_RADAR_ANTENNA=${JSON.stringify(value)} is invalid: expected "forward,starboard" metres in [-100, 100]`);
    }
    return { forward: parts[0], starboard: parts[1] };
}

function readCoordinate(env, name, fallback, limit) {
    const raw = (env[name] ?? '').trim();
    if (raw === '') return fallback;
    const v = Number(raw);
    if (!Number.isFinite(v) || Math.abs(v) > limit) throw new Error(`${name}=${JSON.stringify(raw)} is invalid: expected a number in [-${limit}, ${limit}]`);
    return v;
}

/**
 * @param {object} cfg            parseRadarConfig result
 * @param {object} io
 * @param {(path: string) => Uint8Array} io.readFile
 * @param {(path: string) => unknown} io.getSelfPath   SK self value (node or bare)
 * @param {(frame: Uint8Array) => void} io.emitFrame   one spoke-stream message
 * @param {(values: Array<{path: string, value: unknown}>) => void} io.publish
 * @param {() => number} io.now                        ms, monotonic
 * @param {() => number} io.wallClock                  ms since epoch
 * @param {(fn: Function, ms: number) => unknown} io.setInterval
 * @param {(handle: unknown) => void} io.clearInterval
 * @param {(message: string) => void} [io.log]         one-off operator notes
 */
export function createFakeRadar(cfg, io) {
    const id = cfg.radarId;
    const capture = cfg.capturePath ? parseCapture(io.readFile(cfg.capturePath)) : null;
    if (capture) io.log?.(describeRecordedPosition(capture.header));
    const capabilities = capture ? capture.header.capabilities : syntheticCapabilities();
    let range = capture ? recordedRange(capture.header, rangesOf(capabilities)) : DEFAULT_RANGE;
    // A replay's frames carry the recorded range; another one would put
    // the overlay's scale and the data out of step.
    const ranges = capture ? [range] : rangesOf(capabilities);
    let power = cfg.power ?? POWER.transmit;
    const antenna = capture ? null : cfg.antenna ?? null;
    let gain = { auto: true, value: 50 };
    let timer = null;
    let startedAt = 0;
    let cursor = null;
    let spokesSent = 0;

    const info = capture
        ? { ...(capture.header.info ?? {}), name: `Replay of ${capture.header.info?.name ?? capture.header.radarId}`, radarIpAddress: '127.0.0.1' }
        : { name: 'Ona fake radar', brand: 'Ona', model: 'Synthetic', radarIpAddress: '127.0.0.1' };

    function controls() {
        return { power: { value: power }, range: { value: range }, gain: { ...gain }, ...antennaControls() };
    }

    function antennaControls() {
        return antenna ? { antennaForward: { value: antenna.forward }, antennaStarboard: { value: antenna.starboard } } : {};
    }

    function publishLive() {
        io.publish([
            { path: `radars.${id}.controls.power`, value: { value: power } },
            { path: `radars.${id}.controls.range`, value: { value: range } },
            ...Object.entries(antennaControls()).map(([control, value]) => ({ path: `radars.${id}.controls.${control}`, value })),
        ]);
    }

    function tick() {
        if (power !== POWER.transmit) return;
        const elapsed = io.now() - startedAt;
        if (cursor) {
            const due = cursor.take(elapsed);
            if (due.length === 0) return;
            const at = ownPosition() ?? cfg.centre;
            for (const frame of due) {
                // Patched in the capture buffer itself: the frame is sent
                // again only a loop later, re-patched with the then current
                // position, so no copy per send is needed.
                relocateSpokes(frame, at.latitude, at.longitude);
                io.emitFrame(frame);
            }
            return;
        }
        sendSyntheticSpokes(elapsed);
    }

    function sendSyntheticSpokes(elapsed) {
        let due = Math.floor(elapsed * SPOKES_PER_MS);
        // Behind by more than a revolution (a stalled event loop): drop
        // the backlog rather than sweeping several turns at once.
        if (due - spokesSent > SPOKES_PER_REVOLUTION) spokesSent = due - SPOKES_PER_REVOLUTION;
        if (due <= spokesSent) return;
        due = Math.min(due, spokesSent + MAX_SPOKES_PER_FRAME);
        const own = ownVessel();
        const headingSpokes = own.headingRad === null ? 0
            : Math.round(own.headingRad * SPOKES_PER_REVOLUTION / (2 * Math.PI));
        const time = io.wallClock();
        const spokes = [];
        for (let n = spokesSent; n < due; n++) {
            const angle = n % SPOKES_PER_REVOLUTION;
            const bearing = ((angle + headingSpokes) % SPOKES_PER_REVOLUTION + SPOKES_PER_REVOLUTION) % SPOKES_PER_REVOLUTION;
            spokes.push({
                angle,
                bearing: own.headingRad === null ? undefined : bearing,
                range,
                time,
                data: renderSpoke({
                    origin: own.local,
                    bearingRad: bearing * 2 * Math.PI / SPOKES_PER_REVOLUTION,
                    rangeM: range,
                    length: MAX_SPOKE_LENGTH,
                    seed: cfg.seed,
                    revolution: Math.floor(n / SPOKES_PER_REVOLUTION),
                    spoke: angle,
                }),
                lat: own.position?.latitude,
                lon: own.position?.longitude,
            });
        }
        spokesSent = due;
        io.emitFrame(encodeRadarMessage({ spokes }));
    }

    // Own position from the server, or null while it is unknown.
    function ownPosition() {
        const position = valueOf(io.getSelfPath('navigation.position'));
        return position && Number.isFinite(position.latitude) && Number.isFinite(position.longitude) ? position : null;
    }

    // Own position and true heading from the server; the scene centre
    // and no heading (spokes without a bearing) while they are unknown.
    function ownVessel() {
        const position = ownPosition();
        const headingRad = trueHeading();
        const at = position && antennaPosition(position, headingRad);
        return {
            position: at,
            local: at ? toLocalMetres(cfg.centre, at) : { east: 0, north: 0 },
            headingRad,
        };
    }

    // True heading, else magnetic plus variation, as mayara and Ona read
    // it; null while neither is known.
    function trueHeading() {
        const heading = valueOf(io.getSelfPath('navigation.headingTrue'));
        if (Number.isFinite(heading)) return heading;
        const magnetic = valueOf(io.getSelfPath('navigation.headingMagnetic'));
        const variation = valueOf(io.getSelfPath('navigation.magneticVariation'));
        return Number.isFinite(magnetic) && Number.isFinite(variation) ? magnetic + variation : null;
    }

    // The spokes come from the antenna, as mayara's do.
    function antennaPosition(position, headingRad) {
        if (!antenna || headingRad === null) return position;
        const sin = Math.sin(headingRad), cos = Math.cos(headingRad);
        const north = antenna.forward * cos - antenna.starboard * sin;
        const east = antenna.forward * sin + antenna.starboard * cos;
        return {
            latitude: position.latitude + north / METRES_PER_DEG_LAT,
            longitude: position.longitude + east / (METRES_PER_DEG_LAT * Math.cos(position.latitude * Math.PI / 180)),
        };
    }

    const methods = {
        getRadars: async () => [id],
        getRadarInfo: async (radarId) => (radarId === id ? { ...info } : null),
        getCapabilities: async (radarId) => (radarId === id ? capabilities : null),
        getState: async (radarId) => (radarId === id
            ? { id, timestamp: new Date(io.wallClock()).toISOString(), status: STATUS_BY_POWER[power], controls: controls() }
            : null),
        getControl: async (radarId, controlId) => (radarId === id ? controls()[controlId] ?? null : null),
        setControl: async (radarId, controlId, value) => {
            if (radarId !== id) return { success: false, error: `Radar ${radarId} not found` };
            const result = applyControl(controlId, value);
            if (result.success) publishLive();
            return result;
        },
    };

    // Mayara-style control writes. A refusal names the value, the way
    // mayara's "Control range value 12000 is not a legal value" does.
    function applyControl(controlId, value) {
        const raw = value !== null && typeof value === 'object' ? value.value : value;
        switch (controlId) {
            case 'power': {
                const p = typeof raw === 'string' ? POWER[raw] : raw;
                if (p !== POWER.off && p !== POWER.standby && p !== POWER.transmit) {
                    return { success: false, error: `Control power value ${JSON.stringify(raw)} is not a legal value` };
                }
                if (p === POWER.transmit && power !== POWER.transmit) restartClock();
                power = p;
                return { success: true };
            }
            case 'range': {
                if (!ranges.includes(raw)) {
                    return { success: false, error: `Control range value ${JSON.stringify(raw)} is not a legal value` };
                }
                range = raw;
                return { success: true };
            }
            case 'gain': {
                const g = value !== null && typeof value === 'object' ? value : { value };
                if (typeof g.value !== 'number' || g.value < 0 || g.value > 100) {
                    return { success: false, error: `Control gain value ${JSON.stringify(g.value)} is not a legal value` };
                }
                gain = { auto: g.auto === true, value: g.value };
                return { success: true };
            }
            default:
                return { success: false, error: `Control ${controlId} is not supported by the fake radar` };
        }
    }

    function restartClock() {
        startedAt = io.now();
        spokesSent = 0;
        cursor = capture ? new ReplayCursor(capture.records) : null;
    }

    return {
        id,
        mode: capture ? 'replay' : 'synthetic',
        capture,
        methods,
        start() {
            restartClock();
            publishLive();
            timer = io.setInterval(tick, FRAME_INTERVAL_MS);
        },
        stop() {
            if (timer !== null) io.clearInterval(timer);
            timer = null;
        },
        /** Tests: run one pump pass now. */
        tick,
    };
}

/**
 * The operator note for a replay: where the capture was recorded, which
 * the replay moves to the own position.
 * Example: { position: { latitude: 52.1, longitude: 4.3 } } ->
 *   "replay: capture recorded at 52.1, 4.3; spokes are drawn at the own position"
 */
export function describeRecordedPosition(header) {
    const p = header.position;
    const where = p && Number.isFinite(p.latitude) && Number.isFinite(p.longitude)
        ? `recorded at ${p.latitude}, ${p.longitude}`
        : 'has no recorded position';
    return `replay: capture ${where}; spokes are drawn at the own position`;
}

function valueOf(node) {
    if (node !== null && typeof node === 'object' && 'value' in node) return node.value;
    return node ?? null;
}

// Ranges a control write may pick: supportedRanges, else the range
// control's validValues (mayara lists them there).
function rangesOf(caps) {
    if (Array.isArray(caps.supportedRanges) && caps.supportedRanges.length > 0) return caps.supportedRanges;
    const valid = caps.controls?.range?.validValues;
    return Array.isArray(valid) ? valid : [];
}

// The range the capture was recorded at, from its /state. Without one,
// the largest listed range: Ona scales each spoke by the range it
// carries, so this only sizes the overlay until the first spoke lands.
function recordedRange(header, ranges) {
    const v = header.state?.controls?.range?.value;
    if (Number.isFinite(v) && v > 0) return v;
    return ranges.length > 0 ? ranges[ranges.length - 1] : DEFAULT_RANGE;
}

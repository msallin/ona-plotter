// Tests for the fake radar: the synthetic scene, the provider methods
// signalk-server calls, and the spoke pump on a fake clock. Frames are
// read back with Ona's own decoder.
//   node --test docker/fake-radar/radarProvider.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { decodeRadarMessage } from './spokeDecoder.mjs';
import { encodeRadarMessage } from './spokeEncoder.mjs';
import { encodeCaptureHeader, encodeCaptureRecord } from './captureFile.mjs';
import {
    FRAME_INTERVAL_MS, MAX_SPOKES_PER_FRAME, POWER, createFakeRadar, parseRadarConfig,
} from './radarProvider.mjs';
import {
    DEFAULT_RANGE, LAND, MAX_SPOKE_LENGTH, SPOKES_PER_MS, SPOKES_PER_REVOLUTION, TARGETS,
    echoAt, renderSpoke, syntheticCapabilities, toLocalMetres,
} from './syntheticScene.mjs';

const CENTRE = { latitude: 43.2, longitude: -7.6 };

// --- scene --------------------------------------------------------------

test('echoAt: targets, coast band, shadowed land and open sea', () => {
    for (const t of TARGETS) {
        assert.equal(echoAt(t.east, t.north), 15, 'target core');
        assert.equal(echoAt(t.east + t.radius * 0.6, t.north), 15, 'core up to its edge');
        assert.equal(echoAt(t.east + t.radius * 0.9, t.north), 10, 'target edge');
        assert.equal(echoAt(t.east + t.radius, t.north), 10, 'target rim');
        assert.equal(echoAt(t.east + t.radius * 1.1, t.north), 0, 'just outside');
    }
    const coastNorth = LAND.north - LAND.radius;
    assert.equal(echoAt(0, coastNorth - 1), 0, 'sea just off the coast');
    assert.equal(echoAt(0, coastNorth), 14, 'coast');
    assert.equal(echoAt(0, coastNorth + 150), 14, 'still in the coast band');
    assert.equal(echoAt(0, coastNorth + 400), 0, 'radar shadow inland');
    assert.equal(echoAt(0, 0), 0, 'open sea at the centre');
});

test('renderSpoke hits a target along its true bearing, and is deterministic', () => {
    const t = TARGETS[0];
    const bearing = Math.atan2(t.east, t.north);
    const dist = Math.hypot(t.east, t.north);
    const args = { origin: { east: 0, north: 0 }, bearingRad: bearing, rangeM: 1852, length: 512, seed: 42, revolution: 3, spoke: 17 };
    const data = renderSpoke(args);
    const cell = Math.floor(dist / (1852 / 512));
    assert.equal(data.length, 512);
    assert.equal(data[cell], 15);
    assert.deepEqual(renderSpoke(args), data);
    // Clutter varies with the revolution, the echoes do not.
    const next = renderSpoke({ ...args, revolution: 4 });
    assert.equal(next[cell], 15);
    assert.notDeepEqual(next.subarray(0, 80), data.subarray(0, 80));
});

test('renderSpoke samples each cell at its middle', () => {
    // Cells of 300 m; the coast shows from 1200 to 1350 m.
    const data = renderSpoke({ origin: { east: 0, north: 0 }, bearingRad: 0, rangeM: 2400, length: 8, seed: 1, revolution: 0, spoke: 0 });
    assert.deepEqual([...data.subarray(1)], [0, 0, 0, 14, 0, 0, 0]);
});

test('clutter thins with range, in all its strengths, another one in each spoke, and covers no echo', () => {
    const sweep = (seed, origin) => Array.from({ length: 64 }, (_, spoke) =>
        renderSpoke({ origin, bearingRad: Math.PI, rangeM: 300, length: 100, seed, revolution: 0, spoke }));
    const openSea = sweep(1, { east: 0, north: -3000 });
    const share = (from, to) => openSea.flatMap(s => [...s.subarray(from, to)]).filter(v => v > 0).length / (64 * (to - from));
    assert.ok(Math.abs(share(0, 20) - 0.54) < 0.08, `near ${share(0, 20)}`);
    assert.ok(Math.abs(share(80, 100) - 0.06) < 0.04, `far ${share(80, 100)}`);
    assert.deepEqual([...new Set(openSea.flatMap(s => [...s]))].sort(), [0, 1, 2, 3, 4]);
    assert.equal(new Set(openSea.map(String)).size, 64);
    assert.notDeepEqual(sweep(2, { east: 0, north: -3000 }), openSea);
    // From the middle of a target 50 m wide.
    for (const spoke of sweep(1, TARGETS[0])) assert.ok(spoke.subarray(0, 16).every(v => v >= 10));
});

test('clutter stays in the weak band and near the antenna', () => {
    const data = renderSpoke({ origin: { east: 0, north: -3000 }, bearingRad: Math.PI, rangeM: 1852, length: 512, seed: 1, revolution: 0, spoke: 0 });
    // Looking south from 3 km south of the centre: open sea only.
    const cellM = 1852 / 512;
    for (let i = 0; i < data.length; i++) {
        if (data[i] === 0) continue;
        assert.ok(data[i] >= 1 && data[i] <= 4, `cell ${i} value ${data[i]}`);
        assert.ok((i + 0.5) * cellM < 300, `clutter at ${(i + 0.5) * cellM} m`);
    }
    assert.ok(data.some(v => v > 0), 'some clutter near the antenna');
});

test('toLocalMetres: documented example', () => {
    const p = toLocalMetres(CENTRE, { latitude: 43.2045, longitude: -7.6 });
    assert.equal(Math.round(p.east), 0);
    assert.ok(Math.abs(p.north - 501) < 1);
});

test('capabilities carry the geometry and range list Ona needs to start the overlay', () => {
    const caps = syntheticCapabilities();
    assert.equal(caps.spokesPerRevolution, SPOKES_PER_REVOLUTION);
    assert.equal(caps.maxSpokeLength, MAX_SPOKE_LENGTH);
    assert.ok(caps.supportedRanges.includes(DEFAULT_RANGE));
    assert.equal(caps.maxRange, Math.max(...caps.supportedRanges));
    assert.equal(caps.hasSparseSpokes, false);
    assert.deepEqual(caps.controls.range.validValues, caps.supportedRanges);
    assert.deepEqual(caps.controls.power.descriptions, { 0: 'Off', 1: 'Standby', 2: 'Transmit' });
    // No echo, then weak blue, medium green and strong red.
    assert.equal(caps.legend.pixels.length, caps.legend.pixelColors);
    assert.ok(caps.legend.pixels.every(p => p.type === 'normal'));
    assert.deepEqual(caps.legend.pixels.map(p => p.color),
        ['#00000000', ...Array(4).fill('#0050c8ff'), ...Array(5).fill('#00c850ff'), ...Array(6).fill('#e02020ff')]);
});

// --- config -------------------------------------------------------------

test('parseRadarConfig: defaults, capture discovery and refusals', () => {
    const none = () => false;
    assert.deepEqual(parseRadarConfig({}, '/x/capture.spokes', none),
        { radarId: 'fake0', seed: 42, antenna: null, power: POWER.transmit, centre: CENTRE, capturePath: null });
    assert.equal(parseRadarConfig({}, '/x/capture.spokes', () => true).capturePath, '/x/capture.spokes');
    assert.equal(parseRadarConfig({ FAKE_RADAR_CAPTURE: ' /y.spokes ' }, '/x/capture.spokes', none).capturePath, '/y.spokes');
    const custom = parseRadarConfig({ FAKE_RADAR_ID: 'nav1', FAKE_RADAR_SEED: '-7', FAKE_CENTRE_LAT: '50', FAKE_CENTRE_LON: '' }, null, none);
    assert.deepEqual([custom.radarId, custom.seed, custom.centre], ['nav1', -7, { latitude: 50, longitude: -7.6 }]);
    const spaced = parseRadarConfig({ FAKE_RADAR_ID: ' nav1 ', FAKE_RADAR_SEED: ' 12 ', FAKE_CENTRE_LAT: ' ', FAKE_CENTRE_LON: '180', FAKE_RADAR_ANTENNA: ' ' }, null, none);
    assert.deepEqual([spaced.radarId, spaced.seed, spaced.centre, spaced.antenna], ['nav1', 12, { latitude: 43.2, longitude: 180 }, null]);
    assert.deepEqual(parseRadarConfig({ FAKE_RADAR_ANTENNA: '100,-100' }, null, none).antenna, { forward: 100, starboard: -100 });
    for (const env of [{ FAKE_RADAR_ID: 'a/b' }, { FAKE_RADAR_SEED: '1.5' }, { FAKE_CENTRE_LAT: '91' }, { FAKE_CENTRE_LON: 'x' },
        { FAKE_RADAR_POWER: 'warming' }, { FAKE_RADAR_POWER: 'toString' },
        { FAKE_RADAR_ANTENNA: '5' }, { FAKE_RADAR_ANTENNA: '5,' }, { FAKE_RADAR_ANTENNA: '101,0' }]) {
        assert.throws(() => parseRadarConfig(env, null, none), /is invalid/, JSON.stringify(env));
    }
});

test('parseRadarConfig: FAKE_RADAR_POWER picks the power at start', () => {
    const none = () => false;
    assert.equal(parseRadarConfig({ FAKE_RADAR_POWER: 'standby' }, null, none).power, POWER.standby);
    assert.equal(parseRadarConfig({ FAKE_RADAR_POWER: ' Transmit ' }, null, none).power, POWER.transmit);
    assert.equal(parseRadarConfig({ FAKE_RADAR_POWER: 'off' }, null, none).power, POWER.off);
    assert.equal(parseRadarConfig({ FAKE_RADAR_POWER: '' }, null, none).power, POWER.transmit);
});

test('an antenna off the GPS: its controls and the place the spokes come from', async () => {
    const antenna = parseRadarConfig({ FAKE_RADAR_ANTENNA: ' -30, 10 ' }, null, () => false).antenna;
    // Heading 30 degrees: 30 m aft is 15 m west and 26 m south, 10 m to
    // starboard 8.7 m east and 5 m south.
    const h = harness({ heading: Math.PI / 6, antenna });
    h.radar.start();
    const { controls } = await h.radar.methods.getState('fake0');
    assert.deepEqual([controls.antennaForward, controls.antennaStarboard], [{ value: -30 }, { value: 10 }]);
    assert.deepEqual(h.deltas[0].slice(2), [
        { path: 'radars.fake0.controls.antennaForward', value: { value: -30 } },
        { path: 'radars.fake0.controls.antennaStarboard', value: { value: 10 } },
    ]);
    h.advance(FRAME_INTERVAL_MS);
    const spoke = decodeRadarMessage(h.frames[0]).spokes[0];
    const from = toLocalMetres(CENTRE, { latitude: spoke.lat, longitude: spoke.lon });
    assert.ok(Math.abs(from.east + 6.34) < 0.01 && Math.abs(from.north + 30.98) < 0.01, JSON.stringify(from));
});

test('an antenna off the GPS stays on it while no heading says where it is', () => {
    const h = harness({ heading: null, magnetic: { heading: 1 }, antenna: { forward: 20, starboard: 5 } });
    h.radar.start();
    h.advance(FRAME_INTERVAL_MS);
    const [spoke] = spokesOf(h.frames);
    assert.deepEqual([spoke.bearing, spoke.lat, spoke.lon], [undefined, CENTRE.latitude, CENTRE.longitude]);
});

test('without a true heading, magnetic plus variation turns spokes and antenna', () => {
    const h = harness({ heading: null, magnetic: { heading: Math.PI / 2 - 0.1, variation: 0.1 }, antenna: { forward: 20, starboard: 0 } });
    h.radar.start();
    h.advance(FRAME_INTERVAL_MS);
    const spoke = decodeRadarMessage(h.frames[0]).spokes[0];
    assert.equal(spoke.bearing - spoke.angle, SPOKES_PER_REVOLUTION / 4);
    assert.ok(Math.abs(toLocalMetres(CENTRE, { latitude: spoke.lat, longitude: spoke.lon }).east - 20) < 0.01);
});

// --- provider + pump ----------------------------------------------------

function harness({ capture = null, heading = 0.5, position = { latitude: 43.2, longitude: -7.6 }, log = () => {}, power = POWER.transmit, antenna = null, magnetic = undefined } = {}) {
    let now = 1000;
    const frames = [];
    const deltas = [];
    let interval = null;
    const self = { 'navigation.position': position && { value: position }, 'navigation.headingTrue': heading === null ? undefined : { value: heading },
        'navigation.headingMagnetic': magnetic && { value: magnetic.heading }, 'navigation.magneticVariation': magnetic && { value: magnetic.variation } };
    const radar = createFakeRadar(
        { radarId: 'fake0', seed: 42, power, antenna, centre: CENTRE, capturePath: capture ? '/c.spokes' : null },
        {
            readFile: () => capture,
            getSelfPath: (p) => self[p],
            emitFrame: (f) => frames.push(Uint8Array.from(f)),
            publish: (v) => deltas.push(v),
            now: () => now,
            wallClock: () => 1_766_000_000_000 + now,
            setInterval: (fn, ms) => { interval = { fn, ms }; return interval; },
            clearInterval: (h) => { if (h === interval) interval = null; },
            log,
        });
    return {
        radar, frames, deltas,
        advance(ms) { now += ms; interval.fn(); },
        get interval() { return interval; },
    };
}

function spokesOf(frames) {
    return frames.flatMap(f => decodeRadarMessage(f).spokes.map(s => ({ ...s, data: Uint8Array.from(s.data) })));
}

test('start publishes power and range, arms the pump; stop disarms it', () => {
    const h = harness();
    h.radar.start();
    assert.equal(h.interval.ms, FRAME_INTERVAL_MS);
    assert.deepEqual(h.deltas, [[
        { path: 'radars.fake0.controls.power', value: { value: POWER.transmit } },
        { path: 'radars.fake0.controls.range', value: { value: DEFAULT_RANGE } },
    ]]);
    h.radar.stop();
    assert.equal(h.interval, null);
});

test('a radar started in standby says so, sends no spokes, and transmits when told', async () => {
    // A standby radar sends nothing, so no overlay is in the scene.
    const h = harness({ power: POWER.standby });
    h.radar.start();
    assert.deepEqual(h.deltas[0][0], { path: 'radars.fake0.controls.power', value: { value: POWER.standby } });
    assert.equal((await h.radar.methods.getState('fake0')).status, 'standby');
    for (let i = 0; i < 25; i++) h.advance(FRAME_INTERVAL_MS);
    assert.equal(h.frames.length, 0);
    assert.deepEqual(await h.radar.methods.setControl('fake0', 'power', POWER.transmit), { success: true });
    for (let i = 0; i < 25; i++) h.advance(FRAME_INTERVAL_MS);
    assert.ok(h.frames.length > 0);
});

test('the Radar API 3.4 bodies: lean list entry, state, capabilities, unknown ids', async () => {
    const h = harness();
    const m = h.radar.methods;
    assert.deepEqual(await m.getRadars(), ['fake0']);
    assert.deepEqual(await m.getRadarInfo('fake0'),
        { name: 'Ona fake radar', brand: 'Ona', model: 'Synthetic', radarIpAddress: '127.0.0.1' });
    const state = await m.getState('fake0');
    assert.equal(state.status, 'transmit');
    assert.deepEqual(state.controls,
        { power: { value: POWER.transmit }, range: { value: DEFAULT_RANGE }, gain: { auto: true, value: 50 } });
    assert.equal(state.id, 'fake0');
    assert.ok(!Number.isNaN(Date.parse(state.timestamp)));
    assert.equal((await m.getCapabilities('fake0')).spokesPerRevolution, SPOKES_PER_REVOLUTION);
    assert.deepEqual(await m.getControl('fake0', 'range'), { value: DEFAULT_RANGE });
    assert.equal(await m.getControl('fake0', 'nope'), null);
    assert.equal(await m.getControl('other', 'range'), null);
    for (const call of [m.getRadarInfo, m.getCapabilities, m.getState]) assert.equal(await call('other'), null);
});

test('synthetic pump sends the sweep at the antenna rate, in order, with true bearings', () => {
    const h = harness({ heading: Math.PI / 2 });
    h.radar.start();
    for (let i = 0; i < 25; i++) h.advance(FRAME_INTERVAL_MS); // 1 s
    const spokes = spokesOf(h.frames);
    assert.equal(spokes.length, Math.floor(25 * FRAME_INTERVAL_MS * SPOKES_PER_MS));
    spokes.forEach((s, i) => {
        assert.equal(s.angle, i);
        assert.equal(s.bearing, (i + SPOKES_PER_REVOLUTION / 4) % SPOKES_PER_REVOLUTION);
        assert.equal(s.range, DEFAULT_RANGE);
        assert.equal(s.data.length, MAX_SPOKE_LENGTH);
        assert.equal(s.lat, 43.2);
        assert.equal(s.lon, -7.6);
    });
});

test('the picture is fixed in true coordinates: the target shows on its bearing whatever the heading', () => {
    const t = TARGETS[0];
    const trueSpoke = Math.round(Math.atan2(t.east, t.north) / (2 * Math.PI) * SPOKES_PER_REVOLUTION);
    const cell = Math.floor(Math.hypot(t.east, t.north) / (DEFAULT_RANGE / MAX_SPOKE_LENGTH));
    for (const heading of [0, 1, 4]) {
        const h = harness({ heading });
        h.radar.start();
        for (let i = 0; i < 70; i++) h.advance(FRAME_INTERVAL_MS); // > one revolution
        const hit = spokesOf(h.frames).find(s => s.bearing === trueSpoke);
        assert.ok(hit, `heading ${heading}: spoke at bearing ${trueSpoke} sent`);
        assert.equal(hit.data[cell], 15, `heading ${heading}`);
    }
});

test('without heading or position: no bearing, the scene centre as origin', () => {
    const sweep = (options) => {
        const h = harness(options);
        h.radar.start();
        for (let i = 0; i < 25; i++) h.advance(FRAME_INTERVAL_MS);
        return spokesOf(h.frames);
    };
    const pictures = (spokes) => spokes.map(s => String(s.data));
    const atCentre = pictures(sweep({ heading: 0, position: CENTRE }));
    // Signal K sends nulls for a position it has lost.
    for (const position of [null, { latitude: null, longitude: null }]) {
        const spokes = sweep({ heading: null, position });
        assert.deepEqual([spokes[0].bearing, spokes[0].lat, spokes[0].lon], [undefined, undefined, undefined]);
        assert.deepEqual(pictures(spokes), atCentre);
    }
});

test('a late tick caps the frame size; a stall longer than a revolution drops the backlog', () => {
    const h = harness();
    h.radar.start();
    h.advance(0);
    assert.equal(h.frames.length, 0, 'nothing is due yet');
    h.advance(1000);
    assert.equal(decodeRadarMessage(h.frames[0]).spokes.length, MAX_SPOKES_PER_FRAME);
    h.frames.length = 0;
    h.advance(60_000);
    const [first] = spokesOf([h.frames[0]]);
    const due = Math.floor(61_000 * SPOKES_PER_MS);
    assert.equal(first.angle, (due - SPOKES_PER_REVOLUTION) % SPOKES_PER_REVOLUTION);
});

test('control writes: range and power take effect and publish; bad values are refused', async () => {
    const h = harness();
    const m = h.radar.methods;
    h.radar.start();
    h.deltas.length = 0;
    assert.deepEqual(await m.setControl('fake0', 'range', 1852), { success: true });
    assert.equal((await m.getState('fake0')).controls.range.value, 1852);
    assert.deepEqual(h.deltas.at(-1)[1], { path: 'radars.fake0.controls.range', value: { value: 1852 } });
    h.advance(FRAME_INTERVAL_MS);
    assert.equal(spokesOf(h.frames)[0].range, 1852);

    assert.deepEqual(await m.setControl('fake0', 'range', 12000),
        { success: false, error: 'Control range value 12000 is not a legal value' });
    assert.deepEqual(await m.setControl('fake0', 'power', { value: 'standby' }), { success: true });
    assert.equal((await m.getState('fake0')).status, 'standby');
    h.frames.length = 0;
    h.advance(1000);
    assert.equal(h.frames.length, 0, 'standby sends nothing');
    assert.deepEqual(await m.setControl('fake0', 'power', 2), { success: true });
    h.advance(FRAME_INTERVAL_MS);
    assert.equal(spokesOf(h.frames)[0].angle, 0, 'transmit restarts the sweep clock');

    await m.setControl('fake0', 'power', 'transmit');
    h.advance(FRAME_INTERVAL_MS);
    assert.notEqual(spokesOf([h.frames.at(-1)])[0].angle, 0, 'transmit again: the sweep goes on');

    await m.setControl('fake0', 'power', 'off');
    assert.equal((await m.getState('fake0')).status, 'off');
    for (const [value, held] of [[{ auto: true, value: 0 }, { auto: true, value: 0 }], [100, { auto: false, value: 100 }]]) {
        assert.deepEqual(await m.setControl('fake0', 'gain', value), { success: true });
        assert.deepEqual(await m.getControl('fake0', 'gain'), held);
    }
    h.deltas.length = 0;
    for (const [id, control, value, error] of [
        ['fake0', 'power', 7, 'Control power value 7 is not a legal value'],
        ['fake0', 'power', null, 'Control power value null is not a legal value'],
        ['fake0', 'gain', 101, 'Control gain value 101 is not a legal value'],
        ['fake0', 'gain', { value: -1 }, 'Control gain value -1 is not a legal value'],
        ['fake0', 'gain', { value: '5' }, 'Control gain value "5" is not a legal value'],
        ['fake0', 'rain', 1, 'Control rain is not supported by the fake radar'],
        ['other', 'range', 1852, 'Radar other not found'],
    ]) assert.deepEqual(await m.setControl(id, control, value), { success: false, error });
    assert.equal(h.deltas.length, 0, 'a refused write publishes nothing');
});

// --- replay ---------------------------------------------------------------

function captureBytes(state) {
    const caps = { spokesPerRevolution: 4096, maxSpokeLength: 1024, supportedRanges: [1852, 5556], legend: { pixels: [] } };
    const frames = [0, 1, 2].map(a => encodeRadarMessage({ spokes: [{ angle: a, range: 5556, data: [a + 1] }] }));
    const parts = [
        encodeCaptureHeader({ format: 1, radarId: 'nav1034A', recordedAt: '2026-12-20T00:00:00Z', info: { name: 'HALO A', brand: 'Navico' }, capabilities: caps, state }),
        encodeCaptureRecord(0, frames[0]), encodeCaptureRecord(100, frames[1]), encodeCaptureRecord(200, frames[2]),
    ];
    return { bytes: Uint8Array.from(Buffer.concat(parts)), frames, caps };
}

test('replay serves the recorded capabilities and sends the frames verbatim at their cadence', async () => {
    const { bytes, frames, caps } = captureBytes({ status: 'transmit', controls: { range: { value: 5556 } } });
    const h = harness({ capture: bytes });
    assert.deepEqual(await h.radar.methods.getCapabilities('fake0'), caps);
    assert.deepEqual(await h.radar.methods.getRadarInfo('fake0'),
        { name: 'Replay of HALO A', brand: 'Navico', radarIpAddress: '127.0.0.1' });
    assert.equal((await h.radar.methods.getState('fake0')).controls.range.value, 5556);
    h.radar.start();
    h.advance(0);
    assert.deepEqual(h.frames, [frames[0]]);
    h.advance(50);
    assert.deepEqual(h.frames, [frames[0]], 'nothing is due between two frames');
    h.advance(100);
    assert.deepEqual(h.frames, [frames[0], frames[1]]);
    h.advance(150); // 300 ms: frame 2 at 200, then the loop (300 ms) restarts
    assert.deepEqual(h.frames, [frames[0], frames[1], frames[2], frames[0]]);
});

test('replay starts at its recorded range, else the largest listed one', async () => {
    const rangeOf = async (state) =>
        (await harness({ capture: captureBytes(state).bytes }).radar.methods.getControl('fake0', 'range')).value;
    assert.equal(await rangeOf({ controls: { range: { value: 1852 } } }), 1852);
    for (const state of [undefined, {}, { controls: {} }, { controls: { range: { value: 0 } } }, { controls: { range: { value: '1852' } } }]) {
        assert.equal(await rangeOf(state), 5556, JSON.stringify(state));
    }
});

test('replay keeps its recorded range: another one is refused', async () => {
    const { bytes } = captureBytes(undefined);
    const h = harness({ capture: bytes });
    assert.equal((await h.radar.methods.setControl('fake0', 'range', 1852)).success, false);
    assert.equal((await h.radar.methods.setControl('fake0', 'range', 5556)).success, true);
});

test('a capture that lists no supported ranges offers those of its range control, else the default', async () => {
    const rangeOf = async (controls, supportedRanges) => {
        const bytes = Uint8Array.from(Buffer.concat([
            encodeCaptureHeader({ format: 1, radarId: 'r', capabilities: { spokesPerRevolution: 4096, maxSpokeLength: 1024, supportedRanges, controls } }),
            encodeCaptureRecord(0, encodeRadarMessage({ spokes: [] })),
        ]));
        const h = harness({ capture: bytes });
        return (await h.radar.methods.getState('fake0')).controls.range.value;
    };
    // As mayara lists them.
    assert.equal(await rangeOf({ range: { validValues: [926, 5556] } }), 5556);
    assert.equal(await rangeOf({ range: { validValues: [926, 5556] } }, []), 5556);
    assert.equal(await rangeOf({}), DEFAULT_RANGE);
    assert.equal(await rangeOf(undefined), DEFAULT_RANGE);
});

test('replay moves spokes recorded elsewhere to the own position, byte for byte otherwise', () => {
    // Recorded off the Dutch coast; replayed for a heavy scene.
    const recorded = { lat: 52.1, lon: 4.3 };
    const caps = { spokesPerRevolution: 4096, maxSpokeLength: 1024, supportedRanges: [1852], legend: { pixels: [] } };
    const spokes = [0, 1].map(a => ({ angle: a, bearing: a + 10, range: 1852, time: 1_766_000_000_000, data: [a + 1, 9], ...recorded }));
    const frame = encodeRadarMessage({ spokes });
    const bytes = Uint8Array.from(Buffer.concat([
        encodeCaptureHeader({ format: 1, radarId: 'r', recordedAt: '2026-12-20T00:00:00Z', capabilities: caps, position: { latitude: 52.1, longitude: 4.3 } }),
        encodeCaptureRecord(0, frame),
    ]));
    const logs = [];
    const h = harness({ capture: bytes, position: { latitude: 43.25, longitude: -7.55 }, log: (m) => logs.push(m) });
    h.radar.start();
    h.advance(0);
    const out = spokesOf(h.frames);
    assert.deepEqual(out.map(s => [s.lat, s.lon]), [[43.25, -7.55], [43.25, -7.55]]);
    // Everything but the position is as recorded.
    assert.deepEqual(out.map(s => ({ ...s, lat: undefined, lon: undefined })),
        spokesOf([frame]).map(s => ({ ...s, lat: undefined, lon: undefined })));
    assert.equal(h.frames[0].length, frame.length);
    // Patched in place in the capture buffer, not copied.
    assert.deepEqual(spokesOf([h.radar.capture.records[0].frame]).map(s => s.lat), [43.25, 43.25]);
    assert.deepEqual(logs, ['replay: capture recorded at 52.1, 4.3; spokes are drawn at the own position']);
    h.advance(10_000);
    assert.equal(logs.length, 1, 'logged once');
});

test('replay without an own position draws at the scene centre', () => {
    const caps = { spokesPerRevolution: 4096, maxSpokeLength: 1024, supportedRanges: [1852], legend: { pixels: [] } };
    const frame = encodeRadarMessage({ spokes: [{ angle: 3, range: 1852, data: [1], lat: 52.1, lon: 4.3 }] });
    const bytes = Uint8Array.from(Buffer.concat([
        encodeCaptureHeader({ format: 1, radarId: 'r', recordedAt: '2026-12-20T00:00:00Z', capabilities: caps }),
        encodeCaptureRecord(0, frame),
    ]));
    const logs = [];
    const h = harness({ capture: bytes, position: null, log: (m) => logs.push(m) });
    h.radar.start();
    h.advance(0);
    const [s] = spokesOf(h.frames);
    assert.deepEqual([s.lat, s.lon], [CENTRE.latitude, CENTRE.longitude]);
    assert.deepEqual(logs, ['replay: capture has no recorded position; spokes are drawn at the own position']);
});

test('an unreadable capture fails the start with the reason', () => {
    assert.throws(() => harness({ capture: new Uint8Array(10) }), /capture:/);
});

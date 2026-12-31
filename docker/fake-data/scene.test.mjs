// node:test suite for the fake-data scene generator (scene.js).
// Pins determinism under FAKE_SEED, the FAKE_AIS_COUNT / FAKE_AIS_RATE_HZ /
// FAKE_TRACK_LOOPS / FAKE_ATONS knobs, the AtoNs and config validation. Run: node --test docker/fake-data

import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
    aisDeltas, ATONS, atonDeltas, buildAisTargets, EXTRAS_HALF_BOX_M, foldIntoBox, isStaticSend, MAX_AIS_COUNT,
    mulberry32, NAMED_REACH_M, ownVesselDelta, parseConfig, STATIC_EVERY_SENDS, staticDeltas, targetStateAt,
} from './scene.js';

const TS = '2026-01-01T00:00:00.000Z';
const NAMED_MMSIS = ['211999001', '211999002', '211999003', '211999004', '211999005'];

// Runs `ticks` own-vessel + AIS ticks and returns the serialized stream,
// mirroring the default cadence of index.js (AIS on the own-vessel tick, its
// sends counted from 0).
function run(env, ticks) {
    const cfg = parseConfig(env);
    const rng = mulberry32(cfg.seed);
    const targets = buildAisTargets(cfg);
    const lines = [];
    for (let tick = 1; tick <= ticks; tick++) {
        lines.push(JSON.stringify(ownVesselDelta(cfg, tick, rng, TS)));
        for (const d of aisDeltas(cfg, targets, (tick * cfg.tickMs) / 1000, TS, tick - 1)) {
            lines.push(JSON.stringify(d));
        }
    }
    return lines;
}

function position(delta) {
    return delta.updates[0].values.find(v => v.path === 'navigation.position').value;
}

test('parseConfig: defaults reproduce the historical scene', () => {
    assert.deepEqual(parseConfig({}), {
        seed: 42, tickMs: 1000, centreLat: 43.2, centreLon: -7.6,
        aisCount: 5, aisRateHz: null, trackLoops: 0, atons: true, listenPort: 10111,
    });
});

test('parseConfig: FAKE_ATONS is 0 or 1', () => {
    assert.equal(parseConfig({ FAKE_ATONS: '0' }).atons, false);
    assert.equal(parseConfig({ FAKE_ATONS: '1' }).atons, true);
    assert.throws(() => parseConfig({ FAKE_ATONS: '2' }), /FAKE_ATONS/);
    assert.throws(() => parseConfig({ FAKE_ATONS: 'yes' }), /FAKE_ATONS/);
});

test('parseConfig: FAKE_LISTEN_PORT is a port, not whatever it starts with', () => {
    assert.equal(parseConfig({ FAKE_LISTEN_PORT: '0' }).listenPort, 0);
    assert.equal(parseConfig({ FAKE_LISTEN_PORT: '65535' }).listenPort, 65535);
    for (const value of ['10111x', '-1', '65536']) {
        assert.throws(() => parseConfig({ FAKE_LISTEN_PORT: value }), /FAKE_LISTEN_PORT/, value);
    }
});

test('atonDeltas: one report per AtoN round the centre, each with its identity, type and virtual flag', () => {
    const cfg = parseConfig({ FAKE_CENTRE_LAT: '50', FAKE_CENTRE_LON: '1' });
    const deltas = atonDeltas(cfg, TS);

    assert.equal(deltas.length, ATONS.length);
    // Every kind the chart draws: four cardinals, a lateral pair, isolated
    // danger, safe water.
    const types = deltas.map(d => d.updates[0].values.find(v => v.path === 'atonType').value);
    assert.deepEqual(types.map(({ id, name }) => [id, name]), [
        [9, 'Cardinal Mark N'], [10, 'Cardinal Mark E'], [11, 'Cardinal Mark S'], [12, 'Cardinal Mark W'],
        [13, 'Port hand Mark'], [14, 'Starboard hand Mark'], [28, 'Isolated danger'], [29, 'Safe Water'],
    ]);
    // Each cardinal on its own side, the others one to a quarter.
    assert.deepEqual(deltas.map(position).map(p => [Math.sign(p.latitude - 50), Math.sign(p.longitude - 1)]),
        [[1, 0], [0, 1], [-1, 0], [0, -1], [1, -1], [1, 1], [-1, 1], [-1, -1]]);
    assert.equal(new Set(ATONS.map(a => a.name).filter(Boolean)).size, 8);
    assert.ok(ATONS.every((a, i) => a.mmsi === String(992111001 + i)));
    for (const [i, d] of deltas.entries()) {
        assert.equal(d.context, `atons.urn:mrn:imo:mmsi:${ATONS[i].mmsi}`);
        assert.equal(d.updates[0].timestamp, TS);
        const [identity] = d.updates[0].values;
        assert.deepEqual(identity, { path: '', value: { name: ATONS[i].name, mmsi: ATONS[i].mmsi } });
        const p = position(d);
        assert.ok(Math.abs(p.latitude - 50) <= 0.0151 && Math.abs(p.longitude - 1) <= 0.0201);
        // Clear of the own vessel's 0.01 degree circle by 0.004 degrees.
        assert.ok(Math.abs(Math.hypot(p.latitude - 50, p.longitude - 1) - 0.01) >= 0.0039);
    }
    const virtual = deltas.map(d => d.updates[0].values.find(v => v.path === 'virtual').value);
    assert.deepEqual(virtual, [false, false, false, false, false, false, true, false]);
    // Fixed marks: the same report every time.
    assert.deepEqual(atonDeltas(cfg, TS), deltas);
    assert.deepEqual(atonDeltas(parseConfig({ FAKE_ATONS: '0' }), TS), []);
});

test('parseConfig: empty strings (compose ${VAR:-}) read as unset', () => {
    const cfg = parseConfig({ FAKE_AIS_COUNT: '', FAKE_AIS_RATE_HZ: ' ', FAKE_TRACK_LOOPS: '' });
    assert.equal(cfg.aisCount, 5);
    assert.equal(cfg.aisRateHz, null);
    assert.equal(cfg.trackLoops, 0);
    assert.equal(parseConfig({ FAKE_TICK_MS: ' 100 ' }).tickMs, 100);
});

test('parseConfig: FAKE_AIS_COUNT boundaries', () => {
    assert.equal(parseConfig({ FAKE_AIS_COUNT: '0' }).aisCount, 0);
    assert.equal(parseConfig({ FAKE_AIS_COUNT: '1' }).aisCount, 1);
    assert.equal(parseConfig({ FAKE_AIS_COUNT: '200' }).aisCount, 200);
    assert.equal(parseConfig({ FAKE_AIS_COUNT: String(MAX_AIS_COUNT) }).aisCount, MAX_AIS_COUNT);
    for (const bad of ['-1', String(MAX_AIS_COUNT + 1), '2.5', 'abc', '1e3']) {
        assert.throws(() => parseConfig({ FAKE_AIS_COUNT: bad }), /FAKE_AIS_COUNT/, bad);
    }
});

test('parseConfig: FAKE_AIS_RATE_HZ, FAKE_TRACK_LOOPS, FAKE_TICK_MS, centre validation', () => {
    assert.equal(parseConfig({ FAKE_AIS_RATE_HZ: '0.5' }).aisRateHz, 0.5);
    assert.equal(parseConfig({ FAKE_AIS_RATE_HZ: '50' }).aisRateHz, 50);
    for (const bad of ['0', '-1', '51', 'fast', 'Infinity']) {
        assert.throws(() => parseConfig({ FAKE_AIS_RATE_HZ: bad }), /FAKE_AIS_RATE_HZ/, bad);
    }
    assert.equal(parseConfig({ FAKE_TRACK_LOOPS: '3' }).trackLoops, 3);
    assert.equal(parseConfig({ FAKE_TRACK_LOOPS: '0' }).trackLoops, 0);
    for (const bad of ['-1', '1.5', 'x']) {
        assert.throws(() => parseConfig({ FAKE_TRACK_LOOPS: bad }), /FAKE_TRACK_LOOPS/, bad);
    }
    assert.throws(() => parseConfig({ FAKE_TICK_MS: '0' }), /FAKE_TICK_MS/);
    assert.throws(() => parseConfig({ FAKE_SEED: 'x' }), /FAKE_SEED/);
    for (const bad of ['85', '-85', '43N']) {
        assert.throws(() => parseConfig({ FAKE_CENTRE_LAT: bad }), /FAKE_CENTRE_LAT/, bad);
    }
    for (const bad of ['181', '-181', '7W']) {
        assert.throws(() => parseConfig({ FAKE_CENTRE_LON: bad }), /FAKE_CENTRE_LON/, bad);
    }
    assert.equal(parseConfig({ FAKE_CENTRE_LON: '-180' }).centreLon, -180);
    assert.equal(parseConfig({ FAKE_CENTRE_LON: '180' }).centreLon, 180);
});

test('determinism: same FAKE_SEED gives a byte-identical stream', () => {
    const env = { FAKE_SEED: '7', FAKE_AIS_COUNT: '200' };
    assert.deepEqual(run(env, 30), run(env, 30));
});

test('determinism: a different FAKE_SEED changes the extras and the jitter', () => {
    const a = buildAisTargets(parseConfig({ FAKE_SEED: '1', FAKE_AIS_COUNT: '20' }));
    const b = buildAisTargets(parseConfig({ FAKE_SEED: '2', FAKE_AIS_COUNT: '20' }));
    assert.notDeepEqual(a.slice(5), b.slice(5));
    assert.notDeepEqual(run({ FAKE_SEED: '1' }, 1)[0], run({ FAKE_SEED: '2' }, 1)[0]);
});

test('the default scene (golden values, seed 42, tick 1)', () => {
    // Screenshots and e2e scenarios depend on them.
    const [own, ...targets] = run({ FAKE_AIS_COUNT: '7' }, 1).map(l => JSON.parse(l));
    const values = d => Object.fromEntries(d.updates[0].values.map(v => [v.path, v.value]));
    assert.equal(own.context, 'vessels.self');
    assert.deepEqual(values(own), {
        'navigation.position': { latitude: 43.200104717841164, longitude: -7.590000548306344 },
        'navigation.speedOverGround': 2.57,
        'navigation.courseOverGroundTrue': 6.27271333166762,
        'navigation.headingTrue': 6.27271333166762,
        'environment.depth.belowTransducer': 8.155974161888564,
        'environment.wind.directionTrue': Math.PI,
        'environment.wind.speedTrue': 7.4793162235990165,
        'environment.wind.angleApparent': 0.6352465793490409,
        'environment.wind.speedApparent': 9.05092021243181,
        'design.draft.current': 1.8,
        'design.draft.maximum': 2,
    });
    assert.deepEqual(targets.map(values).map(v => [
        v[''].name, v['design.aisShipType'].id, v['communication.callsignVhf'],
        v['navigation.position'].latitude.toFixed(5), v['navigation.position'].longitude.toFixed(5),
        v['navigation.speedOverGround'].toFixed(2), v['navigation.courseOverGroundTrue'].toFixed(3),
    ]), [
        ['SALTY BREEZE', 36, 'DEV01', '43.21499', '-7.58998', '2.00', '2.356'],
        ['ATLANTIC STAR', 70, 'DEV02', '43.18994', '-7.58002', '6.50', '3.456'],
        ['MOORED PETE', 30, 'DEV03', '43.20300', '-7.60500', '0.00', '0.000'],
        ['FERRY JANET', 60, 'DEV04', '43.18005', '-7.61190', '10.00', '0.942'],
        ['FISH KING', 30, 'DEV05', '43.22002', '-7.61802', '3.00', '5.655'],
        ['TARGET 006', 30, 'BN006', '43.16501', '-7.55541', '0.91', '1.898'],
        ['TARGET 007', 37, 'BN007', '43.15813', '-7.56391', '2.72', '5.821'],
    ]);
});

test('FAKE_AIS_COUNT: N targets, named first, unique MMSIs and names', () => {
    for (const n of [0, 1, 5, 6, 200, MAX_AIS_COUNT]) {
        const targets = buildAisTargets(parseConfig({ FAKE_AIS_COUNT: String(n) }));
        assert.equal(targets.length, n);
        assert.deepEqual(targets.slice(0, 5).map(t => t.mmsi), NAMED_MMSIS.slice(0, n));
        assert.equal(new Set(targets.map(t => t.mmsi)).size, n);
        assert.equal(new Set(targets.map(t => t.name)).size, n);
    }
});

test('FAKE_AIS_COUNT: the five named vessels do not depend on count or seed', () => {
    const base = buildAisTargets(parseConfig({}));
    const big = buildAisTargets(parseConfig({ FAKE_AIS_COUNT: '200', FAKE_SEED: '99' }));
    assert.deepEqual(big.slice(0, 5), base);
});

test('FAKE_AIS_COUNT: growing N only appends (a prefix of the larger scene)', () => {
    const small = buildAisTargets(parseConfig({ FAKE_AIS_COUNT: '50' }));
    const big = buildAisTargets(parseConfig({ FAKE_AIS_COUNT: '200' }));
    assert.deepEqual(big.slice(0, 50), small);
});

test('extras stay inside the 6 nm box over a 2 h run and course follows travel', () => {
    const cfg = parseConfig({ FAKE_AIS_COUNT: '200', FAKE_SEED: '3' });
    const extras = buildAisTargets(cfg).slice(5);
    const cosLat = Math.cos(cfg.centreLat * Math.PI / 180);
    const tol = 1e-6;
    for (const v of extras) {
        for (let t = 0; t <= 7200; t += 37) {
            const s = targetStateAt(cfg, v, t);
            const northM = (s.latitude - cfg.centreLat) * 111000;
            const eastM = (s.longitude - cfg.centreLon) * 111000 * cosLat;
            assert.ok(Math.abs(northM) <= EXTRAS_HALF_BOX_M + tol, `${v.name} north ${northM}`);
            assert.ok(Math.abs(eastM) <= EXTRAS_HALF_BOX_M + tol, `${v.name} east ${eastM}`);
            assert.ok(s.cog >= 0 && s.cog < 2 * Math.PI);
        }
    }
    const still = extras.find(v => v.sog === 0);
    assert.equal(targetStateAt(cfg, still, 60).cog, still.cog);
    // Course check: a short step moves the target along its reported cog.
    const mover = extras.find(v => v.sog > 1);
    for (let t = 0; t <= 7200; t += 101) {
        const a = targetStateAt(cfg, mover, t);
        const b = targetStateAt(cfg, mover, t + 0.01);
        const dN = (b.latitude - a.latitude) * 111000;
        const dE = (b.longitude - a.longitude) * 111000 * cosLat;
        assert.ok(Math.hypot(dN, dE) < mover.sog * 0.01 * 1.01, `t=${t} faster than its reported speed`);
        if (Math.hypot(dN, dE) < mover.sog * 0.01 * 0.99) continue; // a wall was hit mid-step
        const travel = (Math.atan2(dE, dN) + 2 * Math.PI) % (2 * Math.PI);
        const diff = Math.abs(((travel - a.cog + 3 * Math.PI) % (2 * Math.PI)) - Math.PI);
        assert.ok(diff < 1e-3, `t=${t} travel=${travel} cog=${a.cog}`);
    }
});

test('the named targets turn back at their reach and are still near after days', () => {
    const cfg = parseConfig({});
    const cosLat = Math.cos(cfg.centreLat * Math.PI / 180);
    for (const v of buildAisTargets(cfg)) {
        const start = targetStateAt(cfg, v, 0);
        const fromStart = (t) => {
            const s = targetStateAt(cfg, v, t);
            return Math.hypot((s.latitude - start.latitude) * 111000, (s.longitude - start.longitude) * 111000 * cosLat);
        };
        for (const t of [3600, 86_400, 30 * 86_400]) assert.ok(fromStart(t) <= NAMED_REACH_M + 1e-6, `${v.name} at ${t} s`);
        if (v.sog === 0) continue;
        const turn = NAMED_REACH_M / v.sog;
        assert.ok(Math.abs(fromStart(turn) - NAMED_REACH_M) < 1e-6, v.name);
        assert.equal(targetStateAt(cfg, v, turn - 1).cog, v.cog);
        const back = targetStateAt(cfg, v, turn + 1).cog;
        assert.ok(Math.abs(Math.abs(back - v.cog) - Math.PI) < 1e-9, `${v.name} heads back`);
        assert.ok(fromStart(turn + 1) < NAMED_REACH_M);
    }
});

test('extras: about one in five is stationary, speeds within 0.5..12 kn', () => {
    const extras = buildAisTargets(parseConfig({ FAKE_AIS_COUNT: '999' })).slice(5);
    const still = extras.filter(v => v.sog === 0).length;
    assert.ok(still > 0.1 * extras.length && still < 0.3 * extras.length, `still=${still}`);
    const kn = 1852 / 3600;
    for (const v of extras.filter(x => x.sog > 0)) {
        assert.ok(v.sog >= 0.5 * kn && v.sog <= 12 * kn, `${v.name} sog ${v.sog}`);
    }
});

test('foldIntoBox: walls reflect, period is 4h', () => {
    assert.deepEqual(foldIntoBox(0, 10), { pos: 0, sign: 1 });
    assert.deepEqual(foldIntoBox(10, 10), { pos: 10, sign: -1 });
    assert.deepEqual(foldIntoBox(12, 10), { pos: 8, sign: -1 });
    assert.deepEqual(foldIntoBox(-10, 10), { pos: -10, sign: 1 });
    assert.deepEqual(foldIntoBox(-25, 10), { pos: 5, sign: -1 });
    assert.deepEqual(foldIntoBox(40, 10), { pos: 0, sign: 1 });
});

test('FAKE_AIS_RATE_HZ: position is a function of elapsed time, not of cadence', () => {
    // index.js samples at aisTick / rate; 2 Hz at tick 4 and 1 Hz at tick 2
    // are the same instant and must give the same delta.
    const cfg = parseConfig({ FAKE_AIS_COUNT: '20', FAKE_AIS_RATE_HZ: '2' });
    const targets = buildAisTargets(cfg);
    assert.deepEqual(aisDeltas(cfg, targets, 4 / 2, TS, 3), aisDeltas(cfg, targets, 2 / 1, TS, 3));
});

test('ownVesselDelta: the course is the direction of travel, on every lap', () => {
    const cfg = parseConfig({});
    const cosLat = Math.cos(cfg.centreLat * Math.PI / 180);
    const at = tick => ownVesselDelta(cfg, tick, mulberry32(1), TS);
    for (let tick = 0; tick <= 1300; tick += 25) {
        const cog = at(tick).updates[0].values.find(v => v.path === 'navigation.courseOverGroundTrue').value;
        const [from, to] = [position(at(tick - 0.5)), position(at(tick + 0.5))];
        const travel = Math.atan2((to.longitude - from.longitude) * cosLat, to.latitude - from.latitude);
        const off = Math.abs(((travel - cog + 5 * Math.PI) % (2 * Math.PI)) - Math.PI);
        assert.ok(cog >= 0 && cog < 2 * Math.PI);
        assert.ok(off < 0.2, `tick=${tick} travel=${travel} cog=${cog}`);
    }
});

test('FAKE_TRACK_LOOPS: the boat stops at the lap start after N laps', () => {
    const cfg = parseConfig({ FAKE_TRACK_LOOPS: '2' });
    const rng = mulberry32(cfg.seed);
    const at = tick => ownVesselDelta(cfg, tick, rng, TS);
    const sog = d => d.updates[0].values.find(v => v.path === 'navigation.speedOverGround').value;
    assert.ok(sog(at(1199)) > 0);
    const stopped = at(1200);
    const later = at(5000);
    assert.equal(sog(stopped), 0);
    assert.deepEqual(position(later), position(stopped));
    const start = ownVesselDelta(cfg, 0, mulberry32(cfg.seed), TS);
    assert.ok(Math.abs(position(stopped).latitude - position(start).latitude) < 1e-12);
    assert.ok(Math.abs(position(stopped).longitude - position(start).longitude) < 1e-12);
});

test('FAKE_TRACK_LOOPS: the jitter stream is identical whether or not the boat stopped', () => {
    const tws = d => d.updates[0].values.find(v => v.path === 'environment.wind.speedTrue').value;
    const a = parseConfig({ FAKE_TRACK_LOOPS: '1' });
    const b = parseConfig({});
    const ra = mulberry32(42), rb = mulberry32(42);
    for (let tick = 1; tick <= 700; tick++) {
        assert.equal(tws(ownVesselDelta(a, tick, ra, TS)), tws(ownVesselDelta(b, tick, rb, TS)));
    }
});

test('ownVesselDelta: design draft on the first tick, then once a minute', () => {
    const cfg = parseConfig({});
    const rng = mulberry32(1);
    const hasDraft = d => d.updates[0].values.some(v => v.path === 'design.draft.current');
    assert.equal(hasDraft(ownVesselDelta(cfg, 1, rng, TS)), true);
    assert.equal(hasDraft(ownVesselDelta(cfg, 2, rng, TS)), false);
    assert.equal(hasDraft(ownVesselDelta(cfg, 60, rng, TS)), false);
    assert.equal(hasDraft(ownVesselDelta(cfg, 61, rng, TS)), true);
});

test('isStaticSend: the first send, then every STATIC_EVERY_SENDS', () => {
    assert.equal(STATIC_EVERY_SENDS, 60);
    assert.deepEqual([0, 1, 59, 60, 61, 120].map(isStaticSend), [true, false, false, true, false, true]);
});

test('aisDeltas: static fields on static sends only, the report every send', () => {
    const cfg = parseConfig({ FAKE_AIS_COUNT: '6' });
    const targets = buildAisTargets(cfg);
    const paths = d => d.updates[0].values.map(v => v.path);
    const first = aisDeltas(cfg, targets, 1, TS, 0);
    for (const d of first) {
        assert.deepEqual(paths(d), ['', 'navigation.position', 'navigation.speedOverGround',
            'navigation.courseOverGroundTrue', 'design.aisShipType', 'communication.callsignVhf']);
    }
    assert.deepEqual(first[5].updates[0].values[0].value, { name: 'TARGET 006', mmsi: '211999006' });
    assert.equal(first[5].updates[0].values.at(-1).value, 'BN006');
    assert.deepEqual(first[1].updates[0].values.at(-2).value, { id: 70 });
    for (const d of aisDeltas(cfg, targets, 2, TS, 1)) {
        assert.deepEqual(paths(d), ['navigation.position', 'navigation.speedOverGround', 'navigation.courseOverGroundTrue']);
    }
    assert.equal(paths(aisDeltas(cfg, targets, 61, TS, 60)[0])[0], '');
});

test('staticDeltas: the own draft and who every target is, no positions', () => {
    const [own, ...targets] = staticDeltas(buildAisTargets(parseConfig({ FAKE_AIS_COUNT: '2' })), TS);
    assert.equal(own.context, 'vessels.self');
    assert.deepEqual(own.updates.map(u => [u.timestamp, u.values.map(v => v.path)]), [[TS, ['design.draft.current', 'design.draft.maximum']]]);
    assert.deepEqual(targets.map(d => d.context), NAMED_MMSIS.slice(0, 2).map(mmsi => `vessels.urn:mrn:imo:mmsi:${mmsi}`));
    assert.deepEqual(targets[0].updates[0].values.map(v => v.path), ['', 'design.aisShipType', 'communication.callsignVhf']);
});

test('aisDeltas: the position report is the same on static and plain sends', () => {
    const cfg = parseConfig({ FAKE_AIS_COUNT: '20' });
    const targets = buildAisTargets(cfg);
    const report = ds => ds.map(d => d.updates[0].values.filter(v => v.path.startsWith('navigation.')));
    assert.deepEqual(report(aisDeltas(cfg, targets, 30, TS, 0)), report(aisDeltas(cfg, targets, 30, TS, 7)));
});

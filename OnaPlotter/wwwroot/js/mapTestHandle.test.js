// Tests for mapTestHandle.js (window.__onaMap contract).
// Run with: node --test OnaPlotter/wwwroot/js/mapTestHandle.test.js

import { describe, it, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import {
    CAMERA_LAT, CAMERA_LON, CAMERA_ZOOM, CAMERA_BEARING, CAMERA_LENGTH,
    installTestHandle, removeTestHandle, leafletTestHandle, leafletCamera, wrapLongitude,
    nearLongitude, mapFromScreen, screenFromMap,
} from './mapTestHandle.js';

function fakeLeafletMap(lat, lng, zoom) {
    return { getCenter: () => ({ lat, lng }), getZoom: () => zoom };
}

describe('leafletTestHandle', () => {
    it('writes [lat, lon, zoom, bearing] into the caller\'s buffer', () => {
        const out = new Float64Array(CAMERA_LENGTH);
        leafletTestHandle(fakeLeafletMap(43.2, -7.6, 13.5), () => 90).cameraInto(out);
        assert.deepEqual([...out], [43.2, -7.6, 13.5, 90]);
        assert.deepEqual([CAMERA_LAT, CAMERA_LON, CAMERA_ZOOM, CAMERA_BEARING], [0, 1, 2, 3]);
    });

    it('wraps Leaflet\'s unwrapped longitude into [-180, 180)', () => {
        const out = new Float64Array(CAMERA_LENGTH);
        leafletTestHandle(fakeLeafletMap(43.2, 352.4, 13.5)).cameraInto(out);
        assert.ok(Math.abs(out[CAMERA_LON] - -7.6) < 1e-9, `lon ${out[CAMERA_LON]}`);
        leafletTestHandle(fakeLeafletMap(0, -190, 3)).cameraInto(out);
        assert.ok(Math.abs(out[CAMERA_LON] - 170) < 1e-9);
        leafletTestHandle(fakeLeafletMap(0, 180, 3)).cameraInto(out);
        assert.equal(out[CAMERA_LON], -180);
    });

    it('is north-up without a bearing source', () => {
        const out = new Float64Array(CAMERA_LENGTH).fill(7);
        leafletTestHandle(fakeLeafletMap(1, 2, 3)).cameraInto(out);
        assert.equal(out[CAMERA_BEARING], 0);
    });
});

describe('wrapLongitude', () => {
    it('folds any longitude into [-180, 180)', () => {
        const cases = [[0, 0], [-7.6, -7.6], [190, -170], [-190, 170], [180, -180], [-180, -180],
            [540, -180], [-540, -180], [359.5, -0.5], [720, 0], [-360, 0]];
        for (const [lon, expected] of cases) {
            const w = wrapLongitude(lon);
            assert.ok(Math.abs(w - expected) < 1e-12, `${lon} -> ${w}, expected ${expected}`);
            assert.ok(w >= -180 && w < 180, `${lon} -> ${w} out of range`);
        }
        assert.ok(Object.is(wrapLongitude(-360), 0), 'no negative zero');
    });
});

describe('installTestHandle / removeTestHandle', () => {
    afterEach(() => { delete globalThis.__onaMap; });

    it('installs on window and removes its own handle', () => {
        const h = leafletTestHandle(fakeLeafletMap(0, 0, 1));
        installTestHandle(h);
        assert.equal(globalThis.__onaMap, h);
        removeTestHandle(h);
        assert.equal('__onaMap' in globalThis, false);
    });

    it('a stale map leaving does not remove the next map\'s handle', () => {
        const old = leafletTestHandle(fakeLeafletMap(0, 0, 1));
        const next = leafletTestHandle(fakeLeafletMap(0, 0, 2));
        installTestHandle(old);
        installTestHandle(next);
        removeTestHandle(old);
        assert.equal(globalThis.__onaMap, next);
    });
});

describe('leafletCamera', () => {
    // A Leaflet map recording the private move API calls and the events
    // they would fire, as Leaflet 1.9 fires them.
    function recordingMap() {
        const events = [];
        const moves = [];
        const map = {
            events, moves,
            getMinZoom: () => 1,
            getMaxZoom: () => 18,
            _stop() { events.push('stop'); },
            _moveStart(zoomChanged, noMoveStart) {
                if (zoomChanged) events.push('zoomstart');
                if (!noMoveStart) events.push('movestart');
            },
            _move(centre, zoom, data) {
                moves.push({ centre, lat: centre.lat, lng: centre.lng, zoom, data });
                events.push('zoom', 'move');
            },
            _moveEnd(zoomChanged) {
                if (zoomChanged) events.push('zoomend');
                events.push('moveend');
            },
        };
        return map;
    }

    afterEach(() => { delete globalThis.L; });

    function withLeaflet() {
        globalThis.L = { latLng: (lat, lng) => ({ lat, lng }) };
    }

    it('a run of calls is one gesture: one start, a pinch step per call, no end-of-move until endCamera', () => {
        withLeaflet();
        const map = recordingMap();
        const cam = leafletCamera(map);
        cam.setCamera(43.2, -7.6, 13, 0);
        cam.setCamera(43.2, -7.59, 13.25, 0);
        cam.setCamera(43.2, -7.58, 13.5, 0);
        assert.deepEqual(map.events, ['stop', 'zoomstart', 'movestart', 'zoom', 'move', 'zoom', 'move', 'zoom', 'move']);
        assert.ok(!map.events.includes('moveend') && !map.events.includes('viewreset'), 'no end-of-move per step');
        assert.deepEqual(map.moves.map((m) => m.zoom), [13, 13.25, 13.5], 'zoom never snapped');
        assert.ok(map.moves.every((m) => m.data.pinch === true && m.data.round === false));

        cam.endCamera();
        cam.endCamera();
        assert.deepEqual(map.events.slice(-2), ['zoomend', 'moveend']);
        assert.equal(map.events.filter((e) => e === 'moveend').length, 1, 'endCamera ends one run once');

        cam.setCamera(43.2, -7.6, 13, 0);
        assert.equal(map.events.filter((e) => e === 'movestart').length, 2, 'the next call starts a new gesture');
    });

    it('reuses one centre object and clamps the zoom to the map\'s range', () => {
        withLeaflet();
        const map = recordingMap();
        const cam = leafletCamera(map);
        cam.setCamera(43.2, -7.6, 0.5, 0);
        cam.setCamera(43.3, -7.5, 30, 0);
        assert.equal(map.moves[0].centre, map.moves[1].centre);
        assert.deepEqual([map.moves[1].lat, map.moves[1].lng], [43.3, -7.5]);
        assert.deepEqual(map.moves.map((m) => m.zoom), [1, 18]);
    });

    it('an unchanged centre and zoom only turns (the rotation phase)', () => {
        withLeaflet();
        const map = recordingMap();
        const turns = [];
        const cam = leafletCamera(map, (deg) => turns.push(deg));
        cam.setCamera(43.2, -7.6, 13, 10);
        cam.setCamera(43.2, -7.6, 13, 11);
        cam.setCamera(43.2, -7.6, 13.5, 12);
        assert.equal(map.moves.length, 2);
        assert.deepEqual(turns, [10, 11, 12]);
    });

    it('the handle carries setCamera and endCamera; without a rotator the bearing is ignored', () => {
        withLeaflet();
        const map = recordingMap();
        const handle = leafletTestHandle(map);
        handle.setCamera(43.2, -7.6, 13, 90);
        handle.endCamera();
        assert.equal(map.moves.length, 1);
        assert.equal(map.events.at(-1), 'moveend');
    });
});

describe('nearLongitude / mapFromScreen / screenFromMap', () => {
    it('nearLongitude picks the world copy within half a turn of the centre', () => {
        assert.equal(nearLongitude(-7.6, 352.4), 352.4);
        assert.equal(nearLongitude(170, -170), -190);
        assert.equal(nearLongitude(10, 0), 10);
        assert.equal(nearLongitude(-179, 179), 181);
    });

    it('turn screen offsets into map axes and back by the bearing that points up', () => {
        const out = [0, 0];
        const near = (a, b) => assert.ok(Math.abs(a[0] - b[0]) < 1e-12 && Math.abs(a[1] - b[1]) < 1e-12, `${a} vs ${b}`);
        mapFromScreen(3, 4, 0, out);
        near(out, [3, 4]);
        // East up: screen up is map east, screen right is map south.
        mapFromScreen(0, -1, 90, out);
        near(out, [1, 0]);
        mapFromScreen(1, 0, 90, out);
        near(out, [0, 1]);
        screenFromMap(1, 0, 90, out);
        near(out, [0, -1]);
        for (const deg of [17, 123, 271]) {
            mapFromScreen(5, -2, deg, out);
            screenFromMap(out[0], out[1], deg, out);
            near(out, [5, -2]);
        }
    });
});

describe('leafletTestHandle panBy / setView / screenPointOf', () => {
    // A Leaflet map in a container whose client box sits at (100, 50); a
    // turned chart's container is oversized and its box is the turned
    // rect's, centred where the container's centre lands.
    function viewMap({ size = { x: 400, y: 300 }, box = { left: 100, top: 50, width: 400, height: 300 } } = {}) {
        const calls = [];
        return {
            calls,
            getCenter: () => ({ lat: 43.2, lng: 352.4 }),
            getSize: () => size,
            getContainer: () => ({ isContainer: true, getBoundingClientRect: () => box }),
            // 1 px per 0.01 deg about the centre, enough to place a point.
            latLngToContainerPoint: ([lat, lng]) => {
                calls.push(['project', lat, lng]);
                return { x: size.x / 2 + (lng - 352.4) * 100, y: size.y / 2 - (lat - 43.2) * 100 };
            },
            panBy: (offset, options) => calls.push(['panBy', offset, options]),
            setView: (centre, zoom, options) => calls.push(['setView', centre, zoom, options]),
        };
    }

    it('north-up: panBy pans by the screen offset, settled; setView jumps', () => {
        const map = viewMap();
        const handle = leafletTestHandle(map);
        handle.panBy(30, -20);
        handle.setView(54.1, 10.2, 12);
        assert.deepEqual(map.calls, [
            ['panBy', [30, -20], { animate: false }],
            ['setView', [54.1, 10.2], 12, { animate: false }],
        ]);
    });

    it('north-up: screenPointOf is the container point in client px, on the centre\'s world copy', () => {
        const map = viewMap();
        const p = leafletTestHandle(map).screenPointOf(43.25, -7.5);
        assert.deepEqual(map.calls[0], ['project', 43.25, 352.5]);
        assert.ok(Math.abs(p.x - (100 + 200 + 10)) < 1e-9 && Math.abs(p.y - (50 + 150 - 5)) < 1e-9, JSON.stringify(p));
    });

    it('a turning chart: the angle drawn (computed --map-rot) wins over the target bearing', () => {
        const map = viewMap({ box: { left: 150, top: 0, width: 300, height: 400 } });
        const handle = leafletTestHandle(map, () => 0);
        globalThis.getComputedStyle = (el) => {
            assert.equal(el.isContainer, true);
            return { getPropertyValue: (name) => (name === '--map-rot' ? '90deg' : '') };
        };
        try {
            handle.panBy(0, -10);
            const [, [x, y]] = map.calls[0];
            assert.ok(Math.abs(x - 10) < 1e-9 && Math.abs(y) < 1e-9, `${x} ${y}`);
        } finally {
            delete globalThis.getComputedStyle;
        }
    });

    it('a turned chart: panBy and screenPointOf turn between the screen and the container\'s axes', () => {
        // East up; the 400 x 300 container turned a quarter shows a 300 x 400 box.
        const map = viewMap({ box: { left: 150, top: 0, width: 300, height: 400 } });
        const handle = leafletTestHandle(map, () => 90);
        // Screen up is the container's east (its +x).
        handle.panBy(0, -10);
        const [, [x, y]] = map.calls[0];
        assert.ok(Math.abs(x - 10) < 1e-9 && Math.abs(y) < 1e-9, `${x} ${y}`);
        // 0.1 deg east of the centre: 10 px up the screen from the box centre.
        const p = handle.screenPointOf(43.2, -7.5);
        assert.ok(Math.abs(p.x - 300) < 1e-9 && Math.abs(p.y - 190) < 1e-9, JSON.stringify(p));
    });
});

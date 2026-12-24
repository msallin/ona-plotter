// Tests for courseLineLayer.js diff behaviour.
// Run with: node --test OnaPlotter/wwwroot/js/courseLineLayer.test.js
//
// Pins the contract that setCourseLine only calls the underlying
// Leaflet primitives when the inputs they depend on actually change:
//   * bearing line tracks both endpoints (boat + WP)
//   * marker tracks the WP only
//   * arrival ring tracks WP + radius
// Without these guards, every SK self-delta (~1-10 Hz on a busy
// feed) repaints Leaflet's marker + circle even when the helm is
// idle in port and nothing on the course actually moved.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

// Build a fresh Leaflet stub + module instance per test. Importing
// courseLineLayer.js requires globalThis.L to be defined because the
// module evaluates `L.divIcon(...)` at top level for the marker icon;
// each test sets up its own stub via a cache-busted dynamic import
// so the per-test instance starts clean.
async function freshLayer() {
    const calls = {
        polyline: 0, marker: 0, circle: 0,
        bearingSetLatLngs: 0,
        markerSetLatLng: 0,
        ringSetLatLng: 0, ringSetRadius: 0,
        removeLayer: 0,
    };

    // Each created layer records its opacity (from its options, then
    // from setStyle / setOpacity) so a test reads what the helm sees.
    const created = { bearing: [], marker: [], ring: [] };
    const fakePolyline = (options) => {
        const line = {
            opacity: options.opacity,
            setLatLngs: () => { calls.bearingSetLatLngs++; },
            styleWrites: 0,
            setStyle: (style) => { line.styleWrites++; if ('opacity' in style) line.opacity = style.opacity; },
            addTo: () => line,
        };
        created.bearing.push(line);
        return line;
    };
    const fakeMarker = (options) => {
        const marker = {
            icon: options.icon,
            opacity: options.opacity ?? 1,
            setLatLng: () => { calls.markerSetLatLng++; },
            setOpacity: (value) => { marker.opacity = value; },
            addTo: () => marker,
        };
        created.marker.push(marker);
        return marker;
    };
    const fakeCircle = (options) => {
        const circle = {
            opacity: options.opacity,
            setLatLng: () => { calls.ringSetLatLng++; },
            setRadius: () => { calls.ringSetRadius++; },
            setStyle: (style) => { if ('opacity' in style) circle.opacity = style.opacity; },
            addTo: () => circle,
        };
        created.ring.push(circle);
        return circle;
    };
    const fakeMap = { removeLayer: () => { calls.removeLayer++; } };

    globalThis.L = {
        polyline: (ll, o) => { calls.polyline++; return fakePolyline(o); },
        marker:   (ll, o) => { calls.marker++;   return fakeMarker(o);   },
        circle:   (ll, o) => { calls.circle++;   return fakeCircle(o);   },
        divIcon:  (o) => o,
    };

    // Cache-bust so each test gets a module instance with fresh
    // module-scope state (the diff caches live there).
    const mod = await import(`./courseLineLayer.js?t=${Date.now()}_${Math.random()}`);
    mod.init(fakeMap, { colors: { bearing: '#000' } });
    // The part the helm sees now: the last one created.
    const drawn = (part) => created[part].at(-1);
    return { mod, calls, drawn, fakeMap };
}

describe('destination marker', () => {
    it('is centred on the waypoint', async () => {
        const { mod, drawn } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        const { iconSize, iconAnchor } = drawn('marker').icon;
        assert.deepEqual(iconAnchor, iconSize.map((side) => side / 2));
    });
});

describe('setCourseLine diff guards', () => {
    it('first call creates all three layers', async () => {
        const { mod, calls } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);

        assert.equal(calls.polyline, 1, 'bearing polyline created');
        assert.equal(calls.marker,   1, 'marker created');
        assert.equal(calls.circle,   1, 'arrival ring created');
        // create-path doesn't go through setters; those caches seeded only.
        assert.equal(calls.bearingSetLatLngs, 0);
        assert.equal(calls.markerSetLatLng,   0);
        assert.equal(calls.ringSetLatLng,    0);
        assert.equal(calls.ringSetRadius,    0);
    });

    it('identical second call skips every redraw', async () => {
        // The steady-state idle case: same SK feed pushing position
        // deltas while anchored, no WP change, no radius change.
        const { mod, calls } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);

        assert.equal(calls.bearingSetLatLngs, 0, 'bearing skipped');
        assert.equal(calls.markerSetLatLng,   0, 'marker skipped');
        assert.equal(calls.ringSetLatLng,    0, 'ring position skipped');
        assert.equal(calls.ringSetRadius,    0, 'ring radius skipped');
    });

    it('boat-only movement repaints the bearing line, leaves WP markers alone', async () => {
        // Boat is moving, WP stationary - bearing endpoint changes
        // but the marker + arrival ring should stay put. This is the
        // common underway case; without the guard the ring's
        // metres->pixels reprojection runs per delta for no visible
        // change.
        const { mod, calls } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        mod.setCourseLine(54.01, 11.01, 54.5, 11.5, 100);

        assert.equal(calls.bearingSetLatLngs, 1, 'bearing repainted');
        assert.equal(calls.markerSetLatLng,   0, 'marker skipped');
        assert.equal(calls.ringSetLatLng,    0, 'ring position skipped');
        assert.equal(calls.ringSetRadius,    0, 'ring radius skipped');
    });

    it('leg advance (new WP) repaints bearing + marker + ring', async () => {
        const { mod, calls } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        mod.setCourseLine(54.0, 11.0, 55.0, 12.0, 100);

        assert.equal(calls.bearingSetLatLngs, 1, 'bearing repainted (wp changed)');
        assert.equal(calls.markerSetLatLng,   1, 'marker repainted');
        assert.equal(calls.ringSetLatLng,    1, 'ring repositioned');
        assert.equal(calls.ringSetRadius,    1, 'ring radius re-applied (setLatLng + setRadius are paired)');
    });

    it('arrival-radius change repaints only the ring', async () => {
        // Helm tweaks the arrival radius from the Settings page - the
        // ring needs to redraw but the bearing line + marker are anchored
        // at unchanged coords.
        const { mod, calls } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 200);

        assert.equal(calls.bearingSetLatLngs, 0, 'bearing skipped');
        assert.equal(calls.markerSetLatLng,   0, 'marker skipped');
        assert.equal(calls.ringSetLatLng,    1, 'ring repositioned');
        assert.equal(calls.ringSetRadius,    1, 'ring radius re-applied');
    });

    it('clearCourseLine resets caches so next setCourseLine re-creates layers', async () => {
        // After teardown, a subsequent setCourseLine call must create
        // fresh layers rather than calling setLatLng on a removed
        // (and therefore stale-cached) reference.
        const { mod, calls } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        mod.clearCourseLine();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);

        assert.equal(calls.polyline, 2, 'bearing polyline created twice');
        assert.equal(calls.marker,   2, 'marker created twice');
        assert.equal(calls.circle,   2, 'arrival ring created twice');
        assert.equal(calls.removeLayer, 3, 'all three layers removed on clear');
    });

    it('dispose then init re-creates layers on the next setCourseLine', async () => {
        // Production singleton lifecycle: Map page unmount calls
        // dispose(), a subsequent re-mount calls init() then
        // setCourseLine() if a course is still active. The diff caches
        // MUST be reset by dispose() or the new layers would never be
        // created (the cache would still match the inputs and the
        // create branch's `!layer` check would be true but the
        // identity-compare cache would suppress the updates if dispose
        // had not reset them - here verifying creation itself).
        const { mod, calls } = await freshLayer();
        const fakeMap = { removeLayer: () => { calls.removeLayer++; } };

        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        mod.dispose();
        mod.init(fakeMap, { colors: { bearing: '#000' } });
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);

        assert.equal(calls.polyline, 2, 'bearing polyline created twice');
        assert.equal(calls.marker,   2, 'marker created twice');
        assert.equal(calls.circle,   2, 'arrival ring created twice');
    });

    it('setCourseMarkerSuppressed(false) after suppress + setCourseLine re-creates the marker', async () => {
        // When the active-route layer takes over the WP marker
        // (setCourseMarkerSuppressed(true)), this layer tears down its
        // own marker + nulls the marker cache. A subsequent unsuppress
        // followed by setCourseLine with identical coords MUST create
        // a fresh marker rather than skip on a now-stale
        // identical-coord cache.
        const { mod, calls } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        mod.setCourseMarkerSuppressed(true);
        mod.setCourseMarkerSuppressed(false);
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);

        assert.equal(calls.marker, 2, 'marker created twice');
        assert.equal(calls.markerSetLatLng, 0, 'no setLatLng on re-create');
    });

    it('arrival ring radius=0 teardown then radius>0 re-creates the ring', async () => {
        // Helm disables the APPROACH alarm (radius -> 0), then re-
        // enables it. The teardown branch must reset the ring cache so
        // the re-create path actually fires; otherwise a stale cache
        // could leave the ring missing while the inputs look unchanged
        // to the diff.
        const { mod, calls } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 0);    // teardown
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100);  // re-create

        assert.equal(calls.circle, 2, 'arrival ring created twice');
        assert.equal(calls.removeLayer, 1, 'ring removed during teardown');
    });
});

describe('stopping dim', () => {
    // C# sets FrameCourseLine.stopping every frame while a Stop
    // Navigation is pending; the layer draws what it says.
    const own = { bearing: 0.7, marker: 1, ring: 0.55 };
    const dimmed = { bearing: 0.3, marker: 0.3, ring: 0.3 };
    const opacities = (drawn) => ({
        bearing: drawn('bearing').opacity,
        marker: drawn('marker').opacity,
        ring: drawn('ring').opacity,
    });

    it('dims every part, and restores each to its own opacity', async () => {
        // The server didn't confirm Stop Navigation: the course is
        // still live and must look like it again.
        const { mod, drawn } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, false);
        assert.deepEqual(opacities(drawn), own);

        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        assert.deepEqual(opacities(drawn), dimmed);

        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, false);
        assert.deepEqual(opacities(drawn), own);
    });

    it('a course line first drawn mid-stop comes up dimmed', async () => {
        // The page (or renderer) starts while a stop is pending.
        const { mod, drawn } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        assert.deepEqual(opacities(drawn), dimmed);
    });

    it('dims a part created while stopping', async () => {
        // The arrival radius arrives and the active route hands the
        // marker back while the stop is pending.
        const { mod, drawn } = await freshLayer();
        mod.setCourseMarkerSuppressed(true);
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 0, true);

        mod.setCourseMarkerSuppressed(false);
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        assert.deepEqual(opacities(drawn), dimmed);
    });

    it('restyles only when the dim changes', async () => {
        const { mod, drawn } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        const bearing = drawn('bearing');
        const writes = bearing.styleWrites;

        mod.setCourseLine(54.01, 11.0, 54.5, 11.5, 100, true);
        mod.setCourseLine(54.02, 11.0, 54.5, 11.5, 100, true);
        assert.equal(bearing.styleWrites, writes, 'no opacity write on an unchanged dim');
    });

    it('keeps the dim through a palette change', async () => {
        const { mod, drawn } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        mod.refreshColors();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        assert.deepEqual(opacities(drawn), dimmed);
    });

    it('a replaced course is drawn as C# says, cleared or not', async () => {
        // The server cleared the stopped course and the helm starts a
        // new one: C# no longer reports a pending stop.
        const { mod, drawn } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        mod.clearCourseLine();
        mod.setCourseLine(54.0, 11.0, 55.0, 12.0, 100, false);
        assert.deepEqual(opacities(drawn), own);

        // Replaced without a clear in between: the frame's word wins.
        mod.setCourseLine(54.0, 11.0, 56.0, 13.0, 100, true);
        mod.setCourseLine(54.0, 11.0, 57.0, 14.0, 100, false);
        assert.deepEqual(opacities(drawn), own);
    });

    it('dispose then init draws the next course line from the frame alone', async () => {
        // The renderer restarts mid-stop: the first frame re-applies it.
        const { mod, drawn, fakeMap } = await freshLayer();
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        mod.dispose();
        mod.init(fakeMap, { colors: { bearing: '#000' } });

        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, true);
        assert.deepEqual(opacities(drawn), dimmed);
        mod.setCourseLine(54.0, 11.0, 54.5, 11.5, 100, false);
        assert.deepEqual(opacities(drawn), own);
    });
});

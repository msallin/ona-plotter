// Tests for gl/glCamera.js: the renderer's world-to-clip matrix against
// C#'s oracle MapCamera.WriteWorldToClip (fixtures/cameraParity.json,
// written and pinned by GlInteropParityTests), before narrowing, within
// a tolerance; the narrowing; and the test handle's camera read.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glCamera.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
    worldToClip, cameraToHandle, cameraScreenPoint, snapToDevicePixels, CAM_LENGTH,
} from '../gl/glCamera.js';

const fixture = JSON.parse(readFileSync(new URL('./fixtures/cameraParity.json', import.meta.url), 'utf8'));

test('the matrix matches WriteWorldToClip within 1e-12 relative, before narrowing', () => {
    assert.ok(fixture.cases.length >= 6);
    const out = new Float64Array(16);
    for (const c of fixture.cases) {
        assert.equal(c.camera.length, CAM_LENGTH);
        worldToClip(Float64Array.from(c.camera), c.origin[0], c.origin[1], out);
        for (let i = 0; i < 16; i++) {
            const cs = c.matrix[i];
            assert.ok(Math.abs(out[i] - cs) <= fixture.tolerance * Math.max(1, Math.abs(cs)),
                `element ${i}: js ${out[i]} vs cs ${cs}`);
        }
    }
});

test('narrowing happens only on the store into float32', () => {
    const out64 = new Float64Array(16);
    const out32 = new Float32Array(16);
    for (const c of fixture.cases) {
        const cam = Float64Array.from(c.camera);
        worldToClip(cam, c.origin[0], c.origin[1], out64);
        worldToClip(cam, c.origin[0], c.origin[1], out32);
        for (let i = 0; i < 16; i++) assert.equal(out32[i], Math.fround(out64[i]));
    }
});

test('origin minus centre is taken in float64: a z22 batch keeps sub-pixel translation', () => {
    // Centre and origin 1e-7 world apart at zoom 22 (about 107 px); a
    // float32 absolute coordinate near 0.12 is only good to about 8 px there.
    const scale = 256 * 2 ** 22;
    const cam = Float64Array.of(0.123456789, 0.5, scale, 0, 1, 800, 600);
    const out = new Float32Array(16);
    worldToClip(cam, 0.123456789 + 1e-7, 0.5, out);
    const px = out[12] * 800 / 2;
    assert.ok(Math.abs(px - 1e-7 * scale) < 1e-3, `translation ${px} px`);
});

test('the test handle reads latitude, wrapped longitude, 256-px zoom and bearing', () => {
    const out = new Float64Array(4);
    cameraToHandle(Float64Array.of(0.5, 0.5, 256 * 2 ** 13, 1, 0, 100, 100), out);
    assert.deepEqual(Array.from(out), [0, 0, 13, 90]);

    // In range it is the camera's to the last bit.
    cameraToHandle(Float64Array.of(0.123, 0.5, 256, 0, 1, 100, 100), out);
    assert.equal(out[1], 0.123 * 360 - 180);

    // A centre panned a world east folds back into [-180, 180).
    cameraToHandle(Float64Array.of(1.25, 0.5, 512, -1, 0, 100, 100), out);
    assert.equal(out[1], -90);
    assert.equal(out[2], 1);
    assert.equal(out[3], 270);

    // Exactly a world west is the same meridian, a plain 0; 180 E is 180 W.
    cameraToHandle(Float64Array.of(-0.5, 0.5, 256, 0, 1, 100, 100), out);
    assert.ok(Object.is(out[1], 0));
    cameraToHandle(Float64Array.of(1, 0.5, 256, 0, 1, 100, 100), out);
    assert.equal(out[1], -180);

    // North of the equator; bearing exactly north-up.
    cameraToHandle(Float64Array.of(0.25, 0.25, 256, 0, 1, 100, 100), out);
    assert.ok(Math.abs(out[0] - 66.51326044311186) < 1e-9);
    assert.equal(out[1], -90);
    assert.equal(out[3], 0);

    // A hair west of north rounds to a full turn, which is north.
    cameraToHandle(Float64Array.of(0.5, 0.5, 256, -1e-17, 1, 100, 100), out);
    assert.equal(out[3], 0);
});

test('worldToClip writes every element (a reused array keeps no stale values)', () => {
    const out = new Float64Array(16).fill(7);
    worldToClip(Float64Array.of(0.5, 0.5, 256, 0, 1, 256, 256), 0.5, 0.5, out);
    assert.deepEqual(Array.from(out), [2, 0, 0, 0, 0, -2, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
});

test('an unrotated camera is drawn with the pixel grid on device pixels', () => {
    const out = new Float64Array(CAM_LENGTH);
    const m = new Float64Array(16);
    // Odd width: world 0.5 would fall on 500.5 px.
    for (const [cam, dpr] of [
        [Float64Array.of(0.5, 0.5, 256, 0, 1, 1001, 801), 1],
        [Float64Array.of(0.5281234567, 0.3214567, 256 * 2 ** 13, 0, 1, 1013, 767), 2],
        [Float64Array.of(0.5281234567, 0.3214567, 256 * 2 ** 18, 0, 1, 390, 844), 3],
    ]) {
        snapToDevicePixels(cam, dpr, out);
        // Moved by under half a device pixel.
        assert.ok(Math.abs(out[0] - cam[0]) * cam[2] * dpr <= 0.5 + 1e-9);
        assert.ok(Math.abs(out[1] - cam[1]) * cam[2] * dpr <= 0.5 + 1e-9);
        // A tile corner at this zoom lands on a whole device pixel.
        const z = Math.log2(cam[2] / 256);
        const corner = Math.floor(cam[0] * 2 ** z) / 2 ** z;
        worldToClip(out, corner, 0, m);
        const devicePx = (m[12] + 1) / 2 * cam[5] * dpr;
        assert.ok(Math.abs(devicePx - Math.round(devicePx)) < 1e-6, `corner at ${devicePx} device px`);
        const row = Math.floor(cam[1] * 2 ** z) / 2 ** z;
        worldToClip(out, 0, row, m);
        const deviceY = (1 - m[13]) / 2 * cam[6] * dpr;
        assert.ok(Math.abs(deviceY - Math.round(deviceY)) < 1e-6, `corner at ${deviceY} device px down`);
        assert.deepEqual(Array.from(out.subarray(2)), Array.from(cam.subarray(2)));
    }
});

test('a rotated camera is drawn as exported', () => {
    const cam = Float64Array.of(0.5000001, 0.5, 256 * 2 ** 10, 0.5, Math.sqrt(3) / 2, 1001, 801);
    const out = new Float64Array(CAM_LENGTH);
    snapToDevicePixels(cam, 1, out);
    assert.deepEqual(Array.from(out), Array.from(cam));
});

test('cameraScreenPoint is MapCamera.WorldToScreen of Projection.ToWorld, on the copy nearest the centre', () => {
    const out = new Float64Array(2);
    const northUp = Float64Array.from([0.5, 0.5, 256, 0, 1, 256, 256]);
    cameraScreenPoint(northUp, 0, 90, out);
    assert.deepEqual([...out], [192, 128]);
    cameraScreenPoint(northUp, 0, 0, out);
    assert.deepEqual([...out], [128, 128]);
    // East up (bearing 90): east is up the screen.
    const eastUp = Float64Array.from([0.5, 0.5, 256, 1, 0, 256, 256]);
    cameraScreenPoint(eastUp, 0, 90, out);
    assert.ok(Math.abs(out[0] - 128) < 1e-9 && Math.abs(out[1] - 64) < 1e-9, `${out}`);
    // and north is to the left.
    cameraScreenPoint(eastUp, 66.51326044311186, 0, out);
    assert.ok(Math.abs(out[0] - 64) < 1e-9 && Math.abs(out[1] - 128) < 1e-9, `${out}`);
    // A centre near the antimeridian draws 179 W just east of it.
    const dateLine = Float64Array.from([0.999, 0.5, 256 * 1024, 0, 1, 800, 600]);
    cameraScreenPoint(dateLine, 0, -179, out);
    const expected = 400 + ((-179 + 180) / 360 + 1 - 0.999) * 256 * 1024;
    assert.ok(Math.abs(out[0] - expected) < 1e-6, `${out[0]} vs ${expected}`);
    // Latitudes clamp to the Mercator edge, as Projection.ToWorld does.
    cameraScreenPoint(northUp, 90, 0, out);
    assert.ok(Math.abs(out[1] - 0) < 1e-9, `${out[1]}`);
});

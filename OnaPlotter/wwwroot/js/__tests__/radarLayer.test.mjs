// Tests for the radarLayer helpers exported via _internal. The paint
// loop is covered by radarLayer.paint.test.js; these pin the policy
// helpers.

import { test } from 'node:test';
import assert from 'node:assert/strict';

// radarLayer.js defines a CanvasGeoLayer via L.Layer.extend at module
// top-level; stub L before importing so the module loads under node.
// The stub never gets called from these tests (they only exercise
// _internal helpers), it just has to exist.
globalThis.L = { Layer: { extend: () => function () {} } };

const { _internal } = await import('../radarLayer.js');

const { shouldSuppressLowReturn, parseHexRgba, parseLegendColor } = _internal;

// shouldSuppressLowReturn(pixelType, index, mediumReturn, filterEnabled)
// mirrors RadarSpokeMath.ShouldSuppressLowReturn in C#.

test('shouldSuppressLowReturn: filter off shows every return', () => {
    // Default: weak returns are often exactly small craft and buoys.
    for (let i = 0; i < 16; i++) assert.equal(shouldSuppressLowReturn('normal', i, 5, false), false);
});

test('shouldSuppressLowReturn: filter on hides normal bytes 1..mediumReturn-1', () => {
    assert.equal(shouldSuppressLowReturn('normal', 0, 5, true), false, 'byte 0 is no echo already');
    assert.equal(shouldSuppressLowReturn('normal', 1, 5, true), true);
    assert.equal(shouldSuppressLowReturn('normal', 4, 5, true), true);
    assert.equal(shouldSuppressLowReturn('normal', 5, 5, true), false, 'mediumReturn itself shows');
    assert.equal(shouldSuppressLowReturn('normal', 255, 5, true), false);
});

test('shouldSuppressLowReturn: colour plays no part', () => {
    // A strong normal return drawn blue (mayara's ramp) stays visible.
    assert.equal(shouldSuppressLowReturn('normal', 30, 21, true), false);
});

test('shouldSuppressLowReturn: doppler / history / target border always show', () => {
    for (const type of ['dopplerApproaching', 'dopplerReceding', 'history', 'targetBorder', undefined]) {
        assert.equal(shouldSuppressLowReturn(type, 2, 5, true), false, String(type));
    }
});

test('shouldSuppressLowReturn: no usable mediumReturn hides nothing', () => {
    // The C# DTO sends 0 when the legend has no mediumReturn.
    assert.equal(shouldSuppressLowReturn('normal', 1, 0, true), false);
    assert.equal(shouldSuppressLowReturn('normal', 1, 1, true), false);
    assert.equal(shouldSuppressLowReturn('normal', 1, undefined, true), false);
    assert.equal(shouldSuppressLowReturn('normal', 1, 2, true), true, 'smallest band: byte 1');
});

test('parseLegendColor: hex string round-trips', () => {
    assert.deepEqual(parseLegendColor('#ff0000ff'), [255, 0, 0, 255]);
    assert.deepEqual(parseLegendColor('#00000000'), [0, 0, 0, 0]);
});

test('parseLegendColor: object form clamps to byte range', () => {
    assert.deepEqual(parseLegendColor({ r: 1, g: 2, b: 3, a: 4 }), [1, 2, 3, 4]);
    // Missing alpha defaults to opaque per spec.
    assert.deepEqual(parseLegendColor({ r: 5, g: 6, b: 7 }), [5, 6, 7, 255]);
});

test('parseLegendColor: null / unknown shape returns transparent', () => {
    // Shape mismatches must not throw; legend desync would otherwise
    // brick the entire overlay setup for one bad pixel.
    assert.deepEqual(parseLegendColor(null), [0, 0, 0, 0]);
    assert.deepEqual(parseLegendColor(undefined), [0, 0, 0, 0]);
    assert.deepEqual(parseLegendColor(42), [0, 0, 0, 0]);
});

test('parseHexRgba: short / malformed hex returns transparent', () => {
    assert.deepEqual(parseHexRgba(''), [0, 0, 0, 0]);
    assert.deepEqual(parseHexRgba('not a colour'), [0, 0, 0, 0]);
    assert.deepEqual(parseHexRgba('#abc'), [0, 0, 0, 0]);  // 3-digit not supported
});

const { wrapSpoke, headingToSpokeOffset } = _internal;

test('wrapSpoke: in-range index unchanged', () => {
    assert.equal(wrapSpoke(0, 2048), 0);
    assert.equal(wrapSpoke(1024, 2048), 1024);
    assert.equal(wrapSpoke(2047, 2048), 2047);
});

test('wrapSpoke: above-range index wraps', () => {
    // Wire schema is uint32 so this is mostly defensive against
    // angle + heading overflow than incoming values; pin it anyway.
    assert.equal(wrapSpoke(2048, 2048), 0);
    assert.equal(wrapSpoke(4096, 2048), 0);
    assert.equal(wrapSpoke(2050, 2048), 2);
});

test('wrapSpoke: negative index wraps to positive', () => {
    // The reason the helper exists: JS `%` preserves the sign of the
    // dividend, so `-1 % 2048` is -1, which would index out of bounds.
    assert.equal(wrapSpoke(-1, 2048), 2047);
    assert.equal(wrapSpoke(-2049, 2048), 2047);
});

test('headingToSpokeOffset: north-up returns 0', () => {
    assert.equal(headingToSpokeOffset(0, 2048), 0);
});

test('headingToSpokeOffset: full revolution wraps to spokes count', () => {
    // 2*pi rad maps to a full revolution; before wrapSpoke applies,
    // the offset itself can be the full count.
    assert.equal(headingToSpokeOffset(2 * Math.PI, 2048), 2048);
});

test('headingToSpokeOffset: quarter turn east is +N/4', () => {
    // 90deg starboard rotates the bow-relative angle by spokes/4 to
    // align onto north-up. Pin so a future sign-flip / 2pi swap
    // would visibly fail.
    assert.equal(headingToSpokeOffset(Math.PI / 2, 2048), 512);
});

// --- computeSpokeIndex policy --------------------------------------------
//
// Pins the order: opt-in wire bearing, then angle + own true heading,
// then the wire bearing, else -1 (do not paint). The radar's own
// heading input behind the wire bearing can be magnetic, so with a
// true heading of our own the default path composes angle + heading;
// the opt-in path stays available for installs whose provider
// verifiably emits true-north.

const { computeSpokeIndex } = _internal;

test('computeSpokeIndex default: ignores wire bearing, uses angle + heading', () => {
    // Boat pointing east (90deg) -> heading offset = spokes/4 = 512.
    // A bow-relative angle 0 should index 512 (east on the north-up
    // canvas) even though the wire claims bearing 0 (north). Default
    // useWireBearing=false rejects the wire's claim.
    const spoke = { angle: 0, bearing: 0 };
    assert.equal(computeSpokeIndex(spoke, Math.PI / 2, 2048, false), 512);
});

test('computeSpokeIndex default: bearing absent on the wire still uses angle + heading', () => {
    // Wire shape where bearing was never populated (undefined). Path
    // must still compose - this is the SK-spec-compliant "angle only"
    // shape and was already supported.
    const spoke = { angle: 100 };
    assert.equal(computeSpokeIndex(spoke, 0, 2048, false), 100);
});

test('computeSpokeIndex default: Mayara-style bearing=angle gets correct rotation', () => {
    // Reproduces the live wire diagnostic from openplotter.local: every
    // spoke carries bearing approximately equal to angle (radar HS is
    // ~0). At the boat's true heading 192deg a wire angle of 0 must
    // paint at the boat's heading offset (1092 on a 2048-spoke radar,
    // i.e. round(192/360 * 2048) = round(1092.27)) so the spoke lands
    // roughly true-south on the canvas. A bearing-wins branch would
    // put it at 0 (paint due north) and show the overlay rotated
    // backwards on every heading.
    const spoke = { angle: 0, bearing: 0 };
    const heading192 = 192 * Math.PI / 180;
    assert.equal(computeSpokeIndex(spoke, heading192, 2048, false), 1092);
});

test('computeSpokeIndex opt-in: useWireBearing=true reads bearing directly', () => {
    // Helm has flipped the opt-in (provider verifiably emits
    // true-north). Wire bearing 512 means due east; the painter
    // indexes there regardless of the boat's heading.
    const spoke = { angle: 0, bearing: 512 };
    assert.equal(computeSpokeIndex(spoke, Math.PI, 2048, true), 512);
});

test('computeSpokeIndex opt-in: bearing absent on the wire falls back to angle + heading', () => {
    // Even with useWireBearing on, a spoke that omits the bearing field
    // must still paint correctly via the angle path. The provider can
    // emit bearing inconsistently (e.g. only on every Nth spoke) and
    // the overlay can't refuse to paint between them.
    const spoke = { angle: 0 };
    assert.equal(computeSpokeIndex(spoke, Math.PI / 2, 2048, true), 512);
});

test('computeSpokeIndex: negative compound index wraps to positive', () => {
    // Defensive: a spoke with angle=10 and a slight-negative heading
    // (e.g. a provider that sends headings as signed degrees and an
    // ill-timed wrap) would otherwise hit a negative LUT index.
    const spoke = { angle: 10 };
    assert.equal(computeSpokeIndex(spoke, -Math.PI / 2, 2048, false), 1546);
});

test('computeSpokeIndex: helm trim rotates default path by N spokes', () => {
    // Helm-side bearing trim (Settings → Bearing trim) feeds into the
    // alignment parameter and shifts the picture by that many spokes.
    // The radar's own bearingAlignment is NOT plumbed here - it's
    // applied by the radar firmware to the wire `angle`. 5° trim on
    // a 2048-spoke radar = round(5/360 * 2048) = 28 spokes.
    const spoke = { angle: 0 };
    assert.equal(computeSpokeIndex(spoke, 0, 2048, false, 28), 28);
});

test('computeSpokeIndex: helm trim also applied on opt-in path', () => {
    // Same trim applies on both paths so flipping useWireBearing
    // doesn't suddenly drop the helm's visual fine-tune.
    const spoke = { angle: 0, bearing: 100 };
    assert.equal(computeSpokeIndex(spoke, 0, 2048, true, 28), 128);
});

test('computeSpokeIndex: alignment default 0 = no extra rotation', () => {
    // Backwards-compat: callers that don't pass the alignment param
    // get the unrotated picture. Pins so a future refactor that
    // changes the default can't silently drift the picture on every
    // helm.
    const spoke = { angle: 100 };
    assert.equal(computeSpokeIndex(spoke, 0, 2048, false), 100);
});

test('computeSpokeIndex: wire bearing trusted without double-counting alignment', () => {
    // The client must not re-apply the radar's /controls
    // bearingAlignment. On a HALO 31 with the radar's
    // own bearingAlignment set to -10° in firmware, the wire bearing
    // arrived as (heading_true + angle) - already bow-relative-
    // corrected because the radar's azimuth encoder applied the offset.
    // computeSpokeIndex must paint at exactly that wire bearing when
    // useWireBearing=true and no helm trim is configured.
    const spoke = { angle: 0, bearing: 512 };
    assert.equal(computeSpokeIndex(spoke, 0, 2048, true, 0), 512);
    // And the default path: wire angle is already corrected by
    // firmware, so spoke index = angle + heading (heading=0 here).
    assert.equal(computeSpokeIndex({ angle: 512 }, 0, 2048, false, 0), 512);
});


test('computeSpokeIndex: no heading falls back to the wire bearing', () => {
    // The server had a true heading the plotter lacks.
    assert.equal(computeSpokeIndex({ angle: 0, bearing: 300 }, null, 2048, false), 300);
    assert.equal(computeSpokeIndex({ angle: 0, bearing: 300 }, null, 2048, false, 28), 328, 'trim applies');
    assert.equal(computeSpokeIndex({ angle: 0, bearing: 0 }, null, 2048, false), 0, 'bearing 0 is a bearing');
});

test('computeSpokeIndex: no heading and no bearing returns -1', () => {
    // Never magnetic, COG or 0: the spoke is not painted.
    assert.equal(computeSpokeIndex({ angle: 100 }, null, 2048, false), -1);
    assert.equal(computeSpokeIndex({ angle: 100 }, undefined, 2048, true), -1);
    assert.equal(computeSpokeIndex({ angle: 100, bearing: null }, null, 2048, false, 28), -1);
});

test('computeSpokeIndex: heading 0 is a heading', () => {
    // Due north must not read as "no heading".
    assert.equal(computeSpokeIndex({ angle: 100, bearing: 7 }, 0, 2048, false), 100);
});

test('computeSpokeIndex opt-in: no bearing and no heading returns -1', () => {
    assert.equal(computeSpokeIndex({ angle: 5 }, null, 2048, true), -1);
});

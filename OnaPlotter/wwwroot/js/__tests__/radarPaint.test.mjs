// Tests for the pure radarPaint.js helpers (palette parsing, clutter
// filter, cell priority, spoke index policy). The paint loop is covered
// by radarLayer.paint.test.js; these pin the policy helpers. The module
// is engine-free, so no Leaflet stub is needed.

import { test } from 'node:test';
import assert from 'node:assert/strict';

import {
    shouldSuppressLowReturn, parseHexRgba, parseLegendColor, wrapSpoke, headingToSpokeOffset,
    computeSpokeIndex, paintsWireBearing, spokeInRange, pixelPriority, DEFAULT_LEGEND_PIXELS,
    RadarPainter,
} from '../radarPaint.js';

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

// --- spoke acceptance ----------------------------------------------------

test('paintsWireBearing: the bearing is painted when trusted or without own heading', () => {
    assert.equal(paintsWireBearing({ angle: 1, bearing: 2 }, true, 0), true, 'trusted');
    assert.equal(paintsWireBearing({ angle: 1, bearing: 2 }, false, null), true, 'no heading');
    assert.equal(paintsWireBearing({ angle: 1, bearing: 2 }, false, 0), false, 'heading 0 is a heading');
    assert.equal(paintsWireBearing({ angle: 1 }, true, null), false, 'no bearing on the wire');
    assert.equal(paintsWireBearing({ angle: 1, bearing: null }, true, null), false);
    assert.equal(paintsWireBearing({ angle: 1, bearing: 0 }, true, 1), true, 'bearing 0 is a bearing');
});

test('spokeInRange: angle 0..n-1 inclusive', () => {
    assert.equal(spokeInRange({ angle: 0 }, 2048, false), true);
    assert.equal(spokeInRange({ angle: 2047 }, 2048, false), true);
    assert.equal(spokeInRange({ angle: 2048 }, 2048, false), false);
    assert.equal(spokeInRange({ angle: -1 }, 2048, false), false);
    assert.equal(spokeInRange({ angle: NaN }, 2048, false), false);
    assert.equal(spokeInRange({ angle: undefined }, 2048, false), false);
});

test('spokeInRange: a painted bearing must be in range too; an unused one never matters', () => {
    // A radar whose spoke count differs from its capabilities sends
    // bearings past the end; wrapping them would paint off-bearing.
    assert.equal(spokeInRange({ angle: 5, bearing: 4095 }, 2048, true), false);
    assert.equal(spokeInRange({ angle: 5, bearing: -1 }, 2048, true), false);
    assert.equal(spokeInRange({ angle: 5, bearing: 2047 }, 2048, true), true);
    assert.equal(spokeInRange({ angle: 5, bearing: 4095 }, 2048, false), true, 'bearing not painted');
    assert.equal(spokeInRange({ angle: 4095, bearing: 5 }, 2048, true), false, 'the angle still counts');
});

test('pixelPriority and the fallback legend agree on the semantic slots', () => {
    // A radar without a legend paints the fallback palette; its target
    // border must still beat every normal return.
    assert.equal(DEFAULT_LEGEND_PIXELS.length, 256);
    assert.equal(DEFAULT_LEGEND_PIXELS[0], '#00000000', 'byte 0 is no echo');
    assert.ok(pixelPriority('targetBorder', 16) > pixelPriority('normal', 15));
});

// --- RadarPainter --------------------------------------------------------
//
// The pixel oracle lives in radarLayer.paint.test.js (spokes through the
// whole overlay). These pin the painter's own contract: canvas sizing,
// the heading refusal, reset and the coalesced upload.

/** Minimal canvas recording putImageData / clearRect calls. */
function stubDocument() {
    const calls = [];
    globalThis.document = {
        createElement: () => ({
            getContext: () => ({
                createImageData: (w, h) => ({ data: new Uint8ClampedArray(w * h * 4), width: w, height: h }),
                clearRect: (...a) => calls.push(['clearRect', ...a]),
                putImageData: (_img, ...a) => calls.push(['putImageData', ...a]),
            }),
        }),
    };
    return calls;
}

/** requestAnimationFrame that queues; run() fires the queued frames. */
function stubFrames() {
    const queue = [];
    globalThis.requestAnimationFrame = (fn) => { queue.push(fn); return queue.length; };
    return { queue, run: () => { while (queue.length) queue.shift()(); } };
}

const painterCfg = (extra = {}) => ({
    spokesPerRevolution: 64, maxSpokeLength: 16, clutterFilter: false, ...extra,
});
const fullSpoke = (angle) => ({ angle, data: new Uint8Array(16).fill(10) });

test('RadarPainter: canvas side is maxSpokeLength / 2, even, at least 2', () => {
    stubDocument();
    for (const [len, side] of [[16, 8], [18, 8], [1024, 512], [3, 2], [1, 2], [0, 2]]) {
        const p = new RadarPainter(painterCfg({ maxSpokeLength: len }));
        assert.equal(p.canvasSize, side, `maxSpokeLength ${len}`);
        assert.equal(p.canvas.width, side);
        assert.equal(p.canvasRadius, side / 2);
    }
});

test('RadarPainter: a spoke without heading or bearing paints nothing and drops the fill anchor', () => {
    stubDocument();
    const p = new RadarPainter(painterCfg({ hasSparseSpokes: true }));
    assert.equal(p.paintSpoke(fullSpoke(3), 0, false, 0), true);
    assert.equal(p.lastDisplayIndex, 3);
    assert.equal(p.paintSpoke(fullSpoke(4), null, false, 0), false);
    assert.equal(p.lastDisplayIndex, -1);
    assert.equal(p.lastWireAngle, 4, 'the revolution counter still follows the wire angle');
    assert.equal(p.paintSpoke({ angle: 4, bearing: 10, data: new Uint8Array(16) }, null, false, 0), true,
        'the wire bearing places it');
});

test('RadarPainter: uploads coalesce into one putImageData per frame, dirty rect only', () => {
    const calls = stubDocument();
    const frames = stubFrames();
    const p = new RadarPainter(painterCfg());
    p.paintSpoke(fullSpoke(16), 0, false, 0);   // east ray, row 4
    p.scheduleUpload();
    p.paintSpoke(fullSpoke(48), 0, false, 0);   // west ray, row 4
    p.scheduleUpload();
    assert.equal(frames.queue.length, 1, 'one frame for both');
    frames.run();
    assert.deepEqual(calls, [['putImageData', 0, 0, 0, 4, 8, 1]]);
    p.scheduleUpload();
    assert.equal(frames.queue.length, 0, 'nothing new painted: nothing scheduled');
});

test('RadarPainter: reset blanks pixels and stamps and cancels the pending dirty rect', () => {
    const calls = stubDocument();
    const frames = stubFrames();
    const p = new RadarPainter(painterCfg());
    p.paintSpoke(fullSpoke(60), 0, false, 0);
    p.paintSpoke(fullSpoke(2), 0, false, 0);    // wraps: sweep 2
    assert.equal(p.sweep, 2);
    p.scheduleUpload();
    p.reset();
    assert.equal(p.imageData32.some(v => v !== 0), false);
    assert.equal(p.stamp.some(v => v !== 0), false);
    assert.deepEqual([p.sweep, p.lastWireAngle, p.lastDisplayIndex], [1, -1, -1]);
    frames.run();
    assert.deepEqual(calls, [['clearRect', 0, 0, 8, 8]], 'the frame uploads nothing');
});

test('RadarPainter: a disposed painter ignores its pending upload', () => {
    const calls = stubDocument();
    const frames = stubFrames();
    const p = new RadarPainter(painterCfg());
    p.paintSpoke(fullSpoke(16), 0, false, 0);
    p.scheduleUpload();
    p.dispose();
    frames.run();
    assert.deepEqual(calls, []);
    assert.equal(p.canvas, null);
});

test('RadarPainter: the clutter filter hides weak bytes from the palette and the reduction', () => {
    stubDocument();
    const legend = {
        mediumReturn: 3,
        pixels: [
            { type: 'normal', color: '#00000000' },
            { type: 'normal', color: '#0000ffff' },
            { type: 'normal', color: '#0000c0ff' },
            { type: 'normal', color: '#00ff00ff' },
        ],
    };
    const p = new RadarPainter(painterCfg({ legend }));
    assert.notEqual(p.byteToRgba32[1], 0);
    p.setClutterFilter(true);
    assert.deepEqual([p.byteToRgba32[1], p.bytePriority[1], p.byteToRgba32[2]], [0, 0, 0]);
    assert.notEqual(p.byteToRgba32[3], 0, 'mediumReturn itself shows');
    p.setClutterFilter(false);
    assert.notEqual(p.byteToRgba32[1], 0);
});

// --- The write rule, pinned on both sides --------------------------------
// The same cases as OnaPlotter.Tests RadarPolarImageTests (C#), so the two
// painters cannot drift on the boundaries the capture oracle may not hit.

/** Records each wedge the painter paints: [first, count]. */
function spyWedges(p) {
    const wedges = [];
    const paint = p._paintWedge.bind(p);
    p._paintWedge = (first, count, ...rest) => { wedges.push([first, count]); paint(first, count, ...rest); };
    return wedges;
}

/** The painted word at canvas pixel (x, y). */
const wordAt = (p, x, y) => p.imageData32[y * p.canvasSize + x];

for (const [age, kept] of [[32, true], [33, false]]) {
    test(`write rule: a no-echo spoke ${age} spokes after an echo on its row ${kept ? 'keeps' : 'clears'} it`, () => {
        // 64 spokes, radius 4: one ray per spoke, the east rim pixel (7, 4)
        // is spoke 16's alone. A later spoke lands on the same row under a
        // heading offset of 64 - age; the stamp rule is seq - stamp <= 32.
        stubDocument();
        const p = new RadarPainter(painterCfg());
        p.paintSpoke(fullSpoke(16), 0, false, 0);
        assert.notEqual(wordAt(p, 7, 4), 0);
        const heading = (64 - age) * 2 * Math.PI / 64;
        p.paintSpoke({ angle: 16 + age, data: new Uint8Array(16) }, heading, false, 0);
        assert.equal(wordAt(p, 7, 4) !== 0, kept);
    });
}

test('write rule: a priority tie goes to the earlier byte, for history and for doppler', () => {
    // 32 cells onto radius 8: four cells per pixel. Bytes 1/2 are history,
    // 3/4 doppler (approaching / receding), each pair one priority but two
    // colours; the first of a tied pair paints.
    stubDocument();
    const legend = {
        pixels: [
            { type: 'normal', color: '#00000000' },
            { type: 'history', color: '#101010ff' },
            { type: 'history', color: '#202020ff' },
            { type: 'dopplerApproaching', color: '#ffff00ff' },
            { type: 'dopplerReceding', color: '#00ffffff' },
        ],
    };
    const p = new RadarPainter(painterCfg({ maxSpokeLength: 32, legend }));
    const data = new Uint8Array(32);
    data.set([2, 1], 4);     // pixel 1: history 2 before history 1
    data.set([4, 3], 8);     // pixel 2: receding before approaching
    p.paintSpoke({ angle: 16, data }, 0, false, 0);
    assert.equal(wordAt(p, 9, 8), p.byteToRgba32[2]);
    assert.equal(wordAt(p, 10, 8), p.byteToRgba32[4]);
});

test('RadarPainter: an echo in the last cell is painted at any spoke length', () => {
    stubDocument();
    const lost = [];
    for (let len = 4; len <= 1024; len++) {
        const p = new RadarPainter(painterCfg({ maxSpokeLength: len }));
        const data = new Uint8Array(len);
        data[len - 1] = 10;
        p.paintSpoke({ angle: 16, data }, 0, false, 0);
        if (!p.imageData32.some(word => word !== 0)) lost.push(len);
    }
    assert.deepEqual(lost, []);
});

test('write rule: the sparse fill bridges a gap under n/32 and never one of exactly n/32', () => {
    stubDocument();
    const p = new RadarPainter(painterCfg({ spokesPerRevolution: 1024, maxSpokeLength: 512, hasSparseSpokes: true }));
    const wedges = spyWedges(p);
    const spoke = (angle) => ({ angle, data: new Uint8Array(512).fill(10) });
    p.paintSpoke(spoke(0), 0, false, 0);
    p.paintSpoke(spoke(32), 0, false, 0);     // gap 32 = 1024 / 32: no fill
    p.paintSpoke(spoke(33), 0, false, 0);     // gap 1: no fill needed
    p.paintSpoke(spoke(64), 0, false, 0);     // gap 31: rows 34..64
    assert.deepEqual(wedges, [[0, 1], [32, 1], [33, 1], [34, 31]]);
});

test('write rule: a zero-alpha byte paints nothing and never wins a cell', () => {
    // Byte 1 has a colour but zero alpha; byte 2 is a weak echo.
    stubDocument();
    const legend = {
        pixels: [
            { type: 'normal', color: '#00000000' },
            { type: 'normal', color: '#ff000000' },
            { type: 'normal', color: '#0000ffff' },
        ],
    };
    const p = new RadarPainter(painterCfg({ maxSpokeLength: 32, legend }));
    assert.deepEqual([p.byteToRgba32[1], p.bytePriority[1]], [0, 0]);
    const data = new Uint8Array(32);
    data.set([1, 1, 1, 1], 4);    // pixel 1: only zero-alpha bytes
    data.set([1, 2], 8);          // pixel 2: zero alpha first, then the echo
    p.paintSpoke({ angle: 16, data }, 0, false, 0);
    assert.equal(wordAt(p, 9, 8), 0);
    assert.equal(wordAt(p, 10, 8), p.byteToRgba32[2]);
});

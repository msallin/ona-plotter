// Tests for gl/glDraw.js with a fake WebGL2 context: batches drawn in C#'s
// order with their own matrices, one instanced draw per tile-pool page run
// (the layer in the record), per-frame uniforms on every program,
// coverage groups placed in
// descending depth slices sized by the depth buffer, the depth clear between
// slices honouring the depth mask, and per-layer opacity: a one-pixel
// compositor replays the recorded draws with the depth test and premultiplied
// blending, so the chart stack's ramp (1.0 -> 0.725 -> 0.45) comes out exact
// even where an ancestor tile lies under its children.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glDraw.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createFakeGl, memoryView, byteView } from './fakeWebGl2.mjs';
import {
    createPrograms, BATCH_QUADS, BATCH_LINES, BATCH_TRIANGLES, QUAD_FLOATS, LINE_FLOATS, TRI_FLOATS,
    BATCH_RADAR, RADAR_FLOATS, BATCH_INDEXED_TRIANGLES,
} from '../gl/glPrograms.js';
import { createBatchStore } from '../gl/glBuffers.js';
import { createTilePool } from '../gl/glTilePool.js';
import { createDrawer, groupDepthHi, groupsPerClear, MIN_DEPTH_BITS, FIRST_CASED_SLOT, CASING_WIDTH_PX } from '../gl/glDraw.js';
import { createSlotMatrices } from '../gl/glColorMatrix.js';
import { createTextureStore, FORMAT_RGBA8, FORMAT_R8 } from '../gl/glTextures.js';

const CAM = Float64Array.of(0.5, 0.5, 256 * 2 ** 10, 0, 1, 1024, 768);

// Quad records [texture, tint alpha] (the rest is geometry the test does
// not need).
function quads(entries) {
    const f = new Float32Array(entries.length * QUAD_FLOATS);
    const i = new Int32Array(f.buffer);
    entries.forEach(([tex, alpha], k) => {
        i[k * QUAD_FLOATS] = tex;
        i[k * QUAD_FLOATS + 15] = (255 | (255 << 8) | (255 << 16) | (Math.round(alpha * 255) << 24)) | 0;
    });
    return byteView(f);
}

const lines = (n = 1) => byteView(new Float32Array(n * LINE_FLOATS));

function rig({ depthBits = 24, maxLayers = 256, casing = new Float32Array(4) } = {}) {
    const gl = createFakeGl({ depthBits, maxLayers });
    const programs = createPrograms(gl);
    const pool = createTilePool(gl, maxLayers);
    for (const id of [11, 12, 13]) pool.add(id, { width: 256, height: 256 });
    const store = createBatchStore(gl, programs, pool);
    const textures = createTextureStore(gl, 4096);
    const drawer = createDrawer(gl, depthBits, pool, createSlotMatrices(), textures, new Float32Array(3), casing);
    const [atlas, glyphs, names] = [1, 2, 3].map(() => gl.createTexture());
    const draw = (cam = CAM) => drawer.draw(store, programs, cam, atlas, glyphs, names);
    const depth = (d) => d.uniforms.get('u_batch')[0];
    const depthHi = (d) => d.uniforms.get('u_batch')[1];
    return { gl, programs, store, pool, textures, drawer, draw, atlas, glyphs, names, depth, depthHi };
}

test('batches draw in the order C# sent, each with its own origin in the matrix', () => {
    const r = rig();
    r.store.upload(1, BATCH_LINES, 0, 1, 0.5, 0.5, lines());
    r.store.upload(2, BATCH_TRIANGLES, 0, 2, 0.5 + 1 / 1024, 0.5, byteView(new Float32Array(3 * TRI_FLOATS)));
    r.store.upload(3, BATCH_QUADS, 0, -1, 0.5, 0.5, quads([[-1, 1]]));
    r.store.setOrder(memoryView(Int32Array.of(2, 3, 1)));

    r.draw();

    const d = r.gl.draws;
    assert.deepEqual(d.map((x) => x.program), [r.programs.tri.program.id, r.programs.quad.program.id, r.programs.line.program.id]);
    // 1/1024 world at 256 * 2^10 px per world is 256 px: 0.5 in clip x.
    assert.ok(Math.abs(d[0].uniforms.get('u_matrix')[12] - 0.5) < 1e-6);
    assert.equal(d[2].uniforms.get('u_matrix')[12], 0);
    assert.deepEqual([0, 2, 9].map((unit) => d[1].textures2d[unit]), [r.atlas, r.glyphs, r.names]);
    // Premultiplied colour over what is there, on the whole canvas.
    for (const x of d) {
        assert.deepEqual(x.blend, [r.gl.ONE, r.gl.ONE_MINUS_SRC_ALPHA]);
        assert.deepEqual(x.viewport, [0, 0, 1024, 768]);
    }
    assert.equal(d[2].instances, 1);
    assert.equal(d[0].count, 3);
});

// Bytes 255, 128, 0, 255: a colour as its records pack it.
const COLOR = (255 | (128 << 8) | (0 << 16) | (255 << 24)) | 0;
const COLOR_READ = [1, 128 / 255, 0, 1];

test('each program reads its record\'s fields: per instance for quads, lines and the radar, per vertex for triangles', () => {
    const r = rig();
    // Two records whose floats count up, the colour in the last slot.
    const records = (floats, colorAt, n = 2) => {
        const f = Float32Array.from({ length: n * floats }, (_, k) => k);
        const i = new Int32Array(f.buffer);
        for (let k = 0; k < n; k++) i[k * floats + colorAt] = COLOR;
        return f;
    };
    const quad = records(QUAD_FLOATS, 15);
    new Int32Array(quad.buffer).set([-1], 0);
    new Int32Array(quad.buffer).set([-1], QUAD_FLOATS);
    r.store.upload(1, BATCH_QUADS, 0, -1, 0, 0, byteView(quad));
    r.store.upload(2, BATCH_LINES, 0, -1, 0, 0, byteView(records(LINE_FLOATS, 8)));
    r.store.upload(3, BATCH_TRIANGLES, 0, -1, 0, 0, byteView(records(TRI_FLOATS, 2, 3)));
    r.textures.create(1, 256, 1, FORMAT_RGBA8);
    r.store.upload(4, BATCH_RADAR, 0, -1, 0, 0, radarRecord(1, 1, [1]));
    r.store.setOrder(memoryView(Int32Array.of(1, 2, 3, 4)));

    r.draw();

    const [q, l, t, p] = r.gl.draws;
    const all = (draw, names, vertex, instance) => names.map((name) => draw.read(name, vertex, instance));
    const corners = (draw) => [0, 1, 2, 3].map((vertex) => draw.read('a_corner', vertex, 1));
    assert.deepEqual(all(q, ['a_layer', 'a_geo', 'a_px', 'a_rot', 'a_uv', 'a_color'], 3, 1),
        [[-1], [17, 18, 19, 20], [21, 22, 23, 24], [25, 26], [27, 28, 29, 30], COLOR_READ]);
    assert.deepEqual(corners(q), [[0, 0], [1, 0], [0, 1], [1, 1]]);
    assert.deepEqual(all(l, ['a_seg', 'a_len', 'a_style', 'a_color'], 3, 1),
        [[9, 10, 11, 12], [13], [14, 15, 16], COLOR_READ]);
    // Along the line, and either side of it.
    assert.deepEqual(corners(l), [[0, -1], [0, 1], [1, -1], [1, 1]]);
    assert.deepEqual(all(t, ['a_pos', 'a_color'], 2, 0), [[6, 7], COLOR_READ]);
    assert.deepEqual(p.read('a_rect'), [-1, -1, 1, 1]);
    assert.deepEqual(corners(p), corners(q));
});

test('indexed triangles keep their own indices, also when others come after them', () => {
    const r = rig();
    const fill = (indices) => {
        const block = new Float32Array(2 + 3 * TRI_FLOATS + 2);
        new Int32Array(block.buffer).set([3, 3]);
        new Uint16Array(block.buffer).set(indices, 2 * (2 + 3 * TRI_FLOATS));
        return byteView(block);
    };
    const orders = [[0, 1, 2], [2, 1, 0], [1, 0, 2]];
    r.store.upload(1, BATCH_INDEXED_TRIANGLES, 0, 1, 0, 0, fill(orders[0]));
    r.store.upload(2, BATCH_INDEXED_TRIANGLES, 0, 1, 0, 0, fill(orders[1]));
    r.store.setOrder(memoryView(Int32Array.of(1, 2)));
    r.draw();
    r.store.upload(3, BATCH_INDEXED_TRIANGLES, 0, 1, 0, 0, fill(orders[2]));
    r.store.setOrder(memoryView(Int32Array.of(1, 2, 3)));
    r.gl.draws.length = 0;

    r.draw();

    assert.deepEqual(r.gl.draws.map((d) => d.indices), orders);
});

test('a shorter order and a batch that shrank draw nothing of before', () => {
    const r = rig({ maxLayers: 1 });
    r.store.upload(1, BATCH_QUADS, 0, 4, 0, 0, quads([[11, 1], [12, 1]]));
    r.store.upload(2, BATCH_LINES, 0, 5, 0, 0, lines());
    r.store.setOrder(memoryView(Int32Array.of(1, 2)));
    r.draw();
    assert.equal(r.gl.draws.length, 3);

    r.gl.draws.length = 0;
    r.store.upload(1, BATCH_QUADS, 0, 4, 0, 0, quads([[13, 1]]));
    r.store.setOrder(memoryView(Int32Array.of(1)));
    r.draw();
    assert.deepEqual(r.gl.draws.map((d) => d.page), [r.pool.page(3)]);
});

test('indexed triangles draw through their indices with the triangle program, the parts of a fill in one slice', () => {
    const r = rig();
    // Two vertices more than the triangle uses.
    const block = new Float32Array(2 + 5 * TRI_FLOATS + 2);
    new Int32Array(block.buffer).set([5, 3]);
    new Uint16Array(block.buffer).set([4, 0, 2], 2 * (2 + 5 * TRI_FLOATS));
    r.store.upload(1, BATCH_INDEXED_TRIANGLES, 0, 1, 0.5, 0.5, byteView(block));
    r.store.upload(2, BATCH_INDEXED_TRIANGLES, 0, 1, 0.5, 0.5, byteView(block));
    r.store.setOrder(memoryView(Int32Array.of(1, 2)));

    assert.equal(r.draw(), 1);

    const d = r.gl.draws;
    assert.deepEqual(d.map((x) => [x.type, x.mode, x.count]), Array(2).fill(['elements', r.gl.TRIANGLES, 3]));
    assert.deepEqual(d[0].indices, [4, 0, 2]);
    assert.equal(d[0].program, r.programs.tri.program.id);
    assert.ok(d[0].depthTest);
    // Equally deep: with LESS the part drawn first stays.
    assert.equal(r.depth(d[0]), r.depth(d[1]));
});

test('a moved batch draws the same records from its new origin', () => {
    const r = rig();
    r.store.upload(1, BATCH_LINES, 0, 1, 0.5, 0.5, lines(3));
    r.store.setOrder(memoryView(Int32Array.of(1)));
    r.store.move(1, 0.5 + 1 / 1024, 0.5);
    r.store.move(9, 0, 0); // one the store lacks

    r.draw();

    assert.equal(r.gl.draws.length, 1);
    assert.equal(r.gl.draws[0].instances, 3);
    assert.ok(Math.abs(r.gl.draws[0].uniforms.get('u_matrix')[12] - 0.5) < 1e-6);
});

test('per-frame uniforms (device size, ratio, camera) reach every program, every frame', () => {
    const r = rig();
    r.store.upload(1, BATCH_LINES, 0, 1, 0, 0, lines());
    r.store.upload(2, BATCH_QUADS, 0, -1, 0, 0, quads([[-1, 1]]));
    r.store.setOrder(memoryView(Int32Array.of(1, 2)));

    r.draw();
    const half = Float64Array.from(CAM);
    half[5] = 512;
    r.draw(half);

    const [line1, quad1, line2, quad2] = r.gl.draws;
    for (const d of [line1, quad1]) assert.deepEqual(Array.from(d.uniforms.get('u_frame')).slice(0, 3), [1024, 768, 1]);
    // The ratio is the drawing buffer over the CSS width: 1024 / 512.
    for (const d of [line2, quad2]) assert.equal(d.uniforms.get('u_frame')[2], 2);
    assert.deepEqual(Array.from(quad1.uniforms.get('u_cam')).slice(0, 2), [0, 1]);
});

test('a tile batch on one pool page is one instanced draw, each record carrying its layer', () => {
    const r = rig();
    r.store.upload(1, BATCH_QUADS, 0, 4, 0, 0, quads([[11, 1], [12, 1], [12, 1], [13, 1]]));
    r.store.setOrder(memoryView(Int32Array.of(1)));

    r.draw();

    assert.equal(r.gl.draws.length, 1);
    assert.equal(r.gl.draws[0].instances, 4);
    assert.equal(r.gl.draws[0].page, r.pool.page(1));
    const bytes = r.gl.state.buffers.get(r.store.get(1).buffer.id);
    const floats = new Float32Array(bytes.buffer, bytes.byteOffset, bytes.byteLength / 4);
    const layers = [0, 1, 2, 3].map((k) => floats[k * QUAD_FLOATS]);
    assert.deepEqual(layers, [11, 12, 12, 13].map((id) => r.pool.slot(id) % 65536));
});

test('tiles on two pages draw one call per page run; a tile the pool lacks is skipped', () => {
    // Two layers a page: 11 and 12 on page 1, 13 on page 2.
    const r = rig({ maxLayers: 2 });
    r.store.upload(1, BATCH_QUADS, 0, 4, 0, 0, quads([[11, 1], [12, 1], [99, 1], [13, 1]]));
    r.store.setOrder(memoryView(Int32Array.of(1)));

    r.draw();

    assert.deepEqual(r.gl.draws.map((x) => [x.page.id, x.instances]), [[r.pool.page(1).id, 2], [r.pool.page(2).id, 1]]);
    // Each run's attributes start at its first record.
    assert.deepEqual(r.gl.draws.map(runBase), [0, 3 * QUAD_FLOATS * 4]);
});

test('a tile let go while its batch is still in the order is skipped, the others are drawn', () => {
    // One layer a page: each tile's page goes with it.
    const r = rig({ maxLayers: 1 });
    r.store.upload(1, BATCH_QUADS, 0, 4, 0, 0, quads([[11, 1], [12, 1]]));
    r.store.setOrder(memoryView(Int32Array.of(1)));
    const kept = r.pool.page(2);
    r.pool.free(11);

    r.draw();

    assert.deepEqual(r.gl.draws.map((d) => d.page), [kept]);
});

test('coverage groups take descending depth slices; batches of one group share one', () => {
    const r = rig();
    r.store.upload(1, BATCH_LINES, 0, 0, 0, 0, lines());
    r.store.upload(2, BATCH_LINES, 0, 0, 0, 0, lines());
    r.store.upload(3, BATCH_QUADS, 0, -1, 0, 0, quads([[-1, 1]]));
    r.store.upload(4, BATCH_LINES, 0, 2, 0, 0, lines());
    r.store.setOrder(memoryView(Int32Array.of(1, 2, 3, 4)));

    const groups = r.draw();

    const d = r.gl.draws;
    const perClear = groupsPerClear(24);
    assert.equal(groups, 2);
    assert.equal(r.depthHi(d[0]), groupDepthHi(0, perClear));
    assert.equal(r.depthHi(d[1]), groupDepthHi(0, perClear));
    assert.equal(r.depthHi(d[3]), groupDepthHi(1, perClear));
    assert.deepEqual([0, 1, 2].map((n) => groupDepthHi(n, 256)), [1, 255 / 256, 254 / 256]);
    // Even a full cover of the first group lies behind the next one's top.
    const [clip, top, slice] = d[0].uniforms.get('u_batch');
    assert.ok(Math.abs(slice - 1 / perClear) < 1e-9);
    assert.ok((clip + 1) / 2 < top && (clip + 1) / 2 > r.depthHi(d[3]), `${clip}`);
    assert.deepEqual(d.map((x) => x.depthTest), [true, true, false, true]);
    assert.equal(d[2].depthMask, false);
    // Clear colour and depth once at the start of the frame.
    assert.equal(r.gl.calls.filter((c) => c[0] === 'clear').length, 1);

    // The next frame starts afresh, though this one ended with a group.
    r.store.setOrder(memoryView(Int32Array.of(3)));
    r.draw();
    assert.equal(r.gl.draws.at(-1).depthTest, false);
});

test('the depth bits size the slices: 256 levels a group, 16 to 1024 groups per clear', () => {
    assert.equal(groupsPerClear(24), 1024);
    assert.equal(groupsPerClear(32), 1024);
    assert.equal(groupsPerClear(16), 256);
    assert.equal(groupsPerClear(12), 16);
    assert.equal(MIN_DEPTH_BITS, 16);
});

function manyGroups(r, n, spritesBetween) {
    const order = [];
    let handle = 1;
    for (let k = 0; k < n; k++) {
        r.store.upload(handle, BATCH_LINES, 0, k + 1, 0, 0, lines());
        order.push(handle++);
        if (spritesBetween) {
            r.store.upload(handle, BATCH_QUADS, 0, -1, 0, 0, quads([[-1, 1]]));
            order.push(handle++);
        }
    }
    r.store.setOrder(memoryView(Int32Array.from(order)));
}

test('more groups than a depth range holds clear the depth buffer and start over', () => {
    const r = rig({ depthBits: 16 });
    const perClear = groupsPerClear(16);
    manyGroups(r, perClear + 2, false);

    r.draw();

    assert.equal(r.gl.state.depthClears, 2);
    assert.equal(r.depthHi(r.gl.draws[perClear]), groupDepthHi(0, perClear));
});

test('the overflow clear really clears depth when sprites (depth mask off) sit between the groups', () => {
    const r = rig();
    const perClear = groupsPerClear(24);
    manyGroups(r, perClear + 2, true);

    r.draw();

    // The frame's clear and the overflow clear both reach the depth buffer.
    assert.equal(r.gl.state.depthClears, 2);
    assert.ok(r.gl.calls.filter((c) => c[0] === 'clear').every((c) => c[2] === true));
});

// --- per-layer opacity ---------------------------------------------------------

// The byte offset of the record a quad draw starts at: its colour
// attribute (record offset 60, the last) points 60 bytes in.
function runBase(draw) {
    return Math.max(...draw.pointers.values()) - 60;
}

// Replays the recorded quad draws on one pixel that every quad covers:
// depth test LESS at each draw's depth, premultiplied blending of a white
// texel tinted by the record's alpha.
function composite(r) {
    let depth = 1;
    let alpha = 0;
    for (const d of r.gl.draws) {
        const batch = [...r.store.order.subarray(0, r.store.orderLength)].map((h) => r.store.get(h)).find((b) => b.vao.id === d.vao);
        const buffer = r.gl.state.buffers.get(batch.buffer.id);
        const ints = new Int32Array(buffer.buffer, buffer.byteOffset, buffer.byteLength / 4);
        const first = runBase(d) / (QUAD_FLOATS * 4);
        for (let k = first; k < first + d.instances; k++) {
            const a = ((ints[k * QUAD_FLOATS + 15] >>> 24) & 0xff) / 255;
            const z = (r.depth(d) + 1) / 2;
            if (d.depthTest && !(z < depth)) continue;
            if (d.depthTest && d.depthMask) depth = z;
            alpha = a + alpha * (1 - a);
        }
    }
    return alpha;
}

test('a layer drawn as children over their ancestor composites at exactly its opacity', () => {
    const r = rig();
    // C# writes the finest tiles first; the ancestor comes last.
    r.store.upload(1, BATCH_QUADS, 0, 1, 0, 0, quads([[12, 0.45], [13, 0.45], [11, 0.45]]));
    r.store.setOrder(memoryView(Int32Array.of(1)));

    r.draw();

    assert.ok(Math.abs(composite(r) - Math.round(0.45 * 255) / 255) < 1e-9);
});

test('the chartStack ramp over three stacked layers matches per-layer compositing', () => {
    const r = rig();
    const ramp = [1.0, 0.725, 0.45];
    ramp.forEach((a, k) => r.store.upload(k + 1, BATCH_QUADS, 0, k + 1, 0, 0, quads([[12, a], [11, a]])));
    r.store.setOrder(memoryView(Int32Array.of(1, 2, 3)));

    r.draw();

    // Each layer covers the pixel once, the next one over it.
    let expected = 0;
    for (const a of ramp) {
        const q = Math.round(a * 255) / 255;
        expected = q + expected * (1 - q);
    }
    assert.ok(Math.abs(composite(r) - expected) < 1e-9);
    // Without single coverage the ancestors would blend twice per layer.
    let doubled = 0;
    for (const a of ramp) for (let t = 0; t < 2; t++) { const q = Math.round(a * 255) / 255; doubled = q + doubled * (1 - q); }
    assert.ok(expected < doubled || ramp[0] === 1);
});

test('sprites blend over each other without the depth test', () => {
    const r = rig();
    r.store.upload(1, BATCH_QUADS, 0, -1, 0, 0, quads([[-1, 0.5], [-1, 0.5]]));
    r.store.setOrder(memoryView(Int32Array.of(1)));

    r.draw();

    assert.equal(r.gl.draws.length, 1);
    assert.equal(r.gl.draws[0].depthTest, false);
    assert.ok(Math.abs(composite(r) - (1 - (1 - 128 / 255) ** 2)) < 1e-9);
});

test('empty and missing batches in the order are skipped', () => {
    const r = rig();
    r.store.upload(1, BATCH_LINES, 0, 1, 0, 0, byteView(new Float32Array(0)));
    r.store.setOrder(memoryView(Int32Array.of(1, 42)));

    r.draw();

    assert.equal(r.gl.draws.length, 0);
});

test('the fake catches an instanced draw past the end of its buffer', () => {
    const r = rig();
    r.store.upload(1, BATCH_LINES, 0, 1, 0, 0, lines(2));
    r.store.setOrder(memoryView(Int32Array.of(1)));
    // Claim more records than the buffer holds.
    r.store.get(1).count = 3;

    assert.throws(() => r.draw(), /reads \d+ bytes of a 72-byte buffer/);
});

// A radar record: table `lut`, origins `origins`, parts `parts`, 512 spokes of 64 cells.
function radarRecord(lut, origins, parts, opacity = 0.75) {
    const f = new Float32Array(RADAR_FLOATS);
    const i = new Int32Array(f.buffer);
    f.set([-1, -1, 1, 1], 0);
    i[4] = lut;
    parts.forEach((p, k) => { i[5 + k] = p; });
    f[9] = 512; f[10] = 64; f[11] = 256; f[12] = 3; f[13] = opacity; i[14] = origins; f[15] = 70; f[16] = 1.5;
    return byteView(f);
}

test('a radar picture binds its table on unit 3, its origins on 4 and its parts on 5 up, sets its sampling, then leaves unit 1 active', () => {
    const r = rig();
    r.textures.create(1, 256, 1, FORMAT_RGBA8);
    r.textures.create(2, 64, 256, FORMAT_R8);
    r.textures.create(3, 64, 256, FORMAT_R8);
    r.textures.create(6, 64, 8, FORMAT_RGBA8);
    r.store.upload(4, BATCH_RADAR, 3, -1, 0, 0, radarRecord(1, 6, [2, 3]));
    r.store.setOrder(memoryView(Int32Array.of(4)));

    r.draw();

    assert.equal(r.gl.draws.length, 1);
    const [d] = r.gl.draws;
    assert.equal(d.instances, 1);
    assert.equal(d.program, r.programs.radar.program.id);
    assert.equal(d.textures2d[3], r.textures.get(1).texture);
    assert.equal(d.textures2d[4], r.textures.get(6).texture);
    assert.equal(d.textures2d[5], r.textures.get(2).texture);
    assert.equal(d.textures2d[6], r.textures.get(3).texture);
    assert.deepEqual([...d.uniforms.get('u_radar')], [512, 64, 256, 3]);
    assert.equal(d.uniforms.get('u_radarOpacity'), 0.75);
    assert.equal(d.uniforms.get('u_radarExtent'), 70);
    assert.equal(d.uniforms.get('u_radarCentreY'), 1.5);
    assert.equal(d.depthTest, false, 'one picture: no coverage group');
    assert.equal(r.gl.state.unit, 1);
});

test('a radar picture in four parts binds six textures and leaves the map\'s names alone', () => {
    const r = rig();
    for (let id = 1; id <= 6; id++) r.textures.create(id, 64, 8, FORMAT_RGBA8);
    r.store.upload(4, BATCH_RADAR, 3, -1, 0, 0, radarRecord(1, 2, [3, 4, 5, 6]));
    r.store.setOrder(memoryView(Int32Array.of(4)));

    r.draw();

    const [d] = r.gl.draws;
    assert.deepEqual(d.textures2d.slice(3, 10), [...[1, 2, 3, 4, 5, 6].map((id) => r.textures.get(id).texture), r.names]);
});

test('a radar picture with any texture missing (a restore before the layer made it again) is not drawn at all', () => {
    const r = rig();
    r.textures.create(1, 256, 1, FORMAT_RGBA8);
    r.textures.create(2, 64, 256, FORMAT_R8);
    r.textures.create(6, 64, 8, FORMAT_RGBA8);
    r.store.upload(4, BATCH_RADAR, 3, -1, 0, 0, radarRecord(1, 6, [2, 3]));
    r.store.upload(5, BATCH_RADAR, 3, -1, 0, 0, radarRecord(9, 6, [2]));
    r.store.upload(7, BATCH_RADAR, 3, -1, 0, 0, radarRecord(1, 0, [2]));
    r.store.setOrder(memoryView(Int32Array.of(4, 5, 7)));

    r.draw();
    assert.equal(r.gl.draws.length, 0, 'part 3, table 9 and the third one\'s origins are not held');

    r.textures.create(3, 64, 256, FORMAT_R8);
    r.draw();
    assert.equal(r.gl.draws.length, 1, 'made: drawn without a re-upload');
    assert.equal(r.gl.state.unit, 1);
});

test('a line over the chart draws again as its casing, where the theme has one; a line of the chart does not', () => {
    const casing = Float32Array.of(0, 0, 0.25, 0.5);
    const r = rig({ casing });
    r.store.upload(1, BATCH_LINES, FIRST_CASED_SLOT - 1, 1, 0.5, 0.5, lines());
    r.store.upload(2, BATCH_LINES, FIRST_CASED_SLOT, 2, 0.5, 0.5, lines());
    r.store.setOrder(memoryView(Int32Array.of(1, 2)));

    r.draw();

    const passes = () => r.gl.draws.map((d) => Array.from(d.uniforms.get('u_rim')));
    assert.deepEqual(passes(), [[0, 0], [CASING_WIDTH_PX, 0], [CASING_WIDTH_PX, 1]]);
    assert.deepEqual(Array.from(r.gl.draws[2].uniforms.get('u_casing')), [0, 0, 0.25, 0.5]);
    assert.equal(r.gl.draws[2].uniforms.get('u_batch')[1], r.gl.draws[1].uniforms.get('u_batch')[1], 'one depth slice');

    casing[3] = 0;
    r.gl.draws.length = 0;
    r.draw();
    assert.deepEqual(passes(), [[0, 0], [0, 0]]);
});

test('in a cased group only its lines get a rim: a fill or an empty batch among them does not', () => {
    const r = rig({ casing: Float32Array.of(0, 0, 0.25, 0.5) });
    r.store.upload(1, BATCH_LINES, FIRST_CASED_SLOT, 1, 0.5, 0.5, lines(2));
    r.store.upload(2, BATCH_LINES, FIRST_CASED_SLOT, 1, 0.5, 0.5, lines(0));
    r.store.upload(3, BATCH_TRIANGLES, FIRST_CASED_SLOT, 1, 0.5, 0.5, byteView(new Float32Array(3 * TRI_FLOATS)));
    r.store.setOrder(memoryView(Int32Array.of(1, 2, 3)));

    r.draw();

    const { line, tri } = r.programs;
    assert.deepEqual(r.gl.draws.map((d) => d.program), [line, tri, line].map((p) => p.program.id));
    assert.deepEqual(r.gl.draws[2].uniforms.get('u_rim'), [CASING_WIDTH_PX, 1]);
});

test('the rims of a coverage group draw after all its lines, and before the next group\'s', () => {
    const r = rig({ casing: Float32Array.of(0, 0, 0.25, 0.5) });
    // Two parts of one path, then another path.
    r.store.upload(1, BATCH_LINES, FIRST_CASED_SLOT, 1, 0.5, 0.5, lines(2));
    r.store.upload(2, BATCH_LINES, FIRST_CASED_SLOT, 1, 0.5, 0.5, lines(3));
    r.store.upload(3, BATCH_LINES, FIRST_CASED_SLOT, 2, 0.5, 0.5, lines(4));
    r.store.upload(4, BATCH_LINES, 0, -1, 0.5, 0.5, lines(5));
    r.store.upload(5, BATCH_LINES, 0, -1, 0.5, 0.5, lines(6));
    r.store.setOrder(memoryView(Int32Array.of(1, 2, 3, 4, 5)));

    r.draw();

    const d = r.gl.draws;
    assert.deepEqual(d.map((x) => [x.instances, x.uniforms.get('u_rim')[1]]),
        [[2, 0], [3, 0], [2, 1], [3, 1], [4, 0], [4, 1], [5, 0], [6, 0]]);
    assert.equal(r.depthHi(d[3]), r.depthHi(d[0]), 'the group\'s own slice');
    assert.equal(r.depthHi(d[5]), r.depthHi(d[4]));
});

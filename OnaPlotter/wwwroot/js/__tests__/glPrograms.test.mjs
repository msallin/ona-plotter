// Tests for gl/glPrograms.js, gl/glBuffers.js and gl/glTilePool.js with a
// fake WebGL2 context: program setup (four programs, their instance
// attributes at the record offsets, the samplers on their units, uniforms
// only where declared), shader failures, batch uploads through one reused
// staging array, page runs with the tile's layer written into the record,
// VAOs per kind, the draw order and context loss; the tile pool's pages
// (size classes, fixed layers, a page freed when it empties) and its
// premultiplied uploads.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glPrograms.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createFakeGl, memoryView, byteView } from './fakeWebGl2.mjs';
import {
    createPrograms, programFor, BATCH_QUADS, BATCH_LINES, BATCH_TRIANGLES, QUAD_FLOATS, LINE_FLOATS, TRI_FLOATS,
    UNIT_ATLAS, UNIT_TILES, UNIT_GLYPHS, UNIT_TEXTURES, UNIT_MAP_NAMES, ATLAS_TEXTURE, GLYPH_TEXTURE, MAP_NAME_TEXTURE,
    BATCH_RADAR, RADAR_FLOATS, RADAR_MAX_PARTS, BATCH_INDEXED_TRIANGLES,
} from '../gl/glPrograms.js';
import { createBatchStore, splitRuns, readRadar, RUN_ATLAS, RUN_MISSING, STAGING_KEEP, STAGING_REVIEW } from '../gl/glBuffers.js';
import { createTilePool, SLOT_PAGE } from '../gl/glTilePool.js';
import { SLOT_COUNT } from '../gl/glColorMatrix.js';

function quadFloats(textures) {
    const f = new Float32Array(textures.length * QUAD_FLOATS);
    const i = new Int32Array(f.buffer);
    textures.forEach((t, k) => { i[k * QUAD_FLOATS] = t; });
    return f;
}

// A batch of indexed triangles: vertices [x, y, colour], then the indices.
function indexed(vertices, indices) {
    const f = new Float32Array(2 + vertices.length * TRI_FLOATS + Math.ceil(indices.length / 2));
    new Int32Array(f.buffer).set([vertices.length, indices.length]);
    vertices.forEach((v, k) => f.set(v, 2 + k * TRI_FLOATS));
    new Uint16Array(f.buffer).set(indices, 2 * (2 + vertices.length * TRI_FLOATS));
    return byteView(f);
}

const quads = (textures) => byteView(quadFloats(textures));
const bitmap = (w = 256, h = 256) => ({ width: w, height: h });

function store(gl = createFakeGl(), pool = createTilePool(gl, 256)) {
    return { gl, pool, store: createBatchStore(gl, createPrograms(gl), pool) };
}

test('four programs link, each with its instance attributes at the record offsets', () => {
    const gl = createFakeGl();
    const programs = createPrograms(gl);

    assert.equal(gl.calls.filter((c) => c[0] === 'linkProgram').length, 4);
    assert.equal(programs.radar.stride, RADAR_FLOATS * 4);
    assert.deepEqual(programs.radar.instance.map((a) => a.offset), [0]);
    assert.ok(programs.radar.corner >= 0);
    assert.equal(programFor(programs, BATCH_RADAR), programs.radar);
    assert.equal(programs.quad.stride, QUAD_FLOATS * 4);
    assert.equal(programs.line.stride, LINE_FLOATS * 4);
    assert.equal(programs.tri.stride, TRI_FLOATS * 4);
    assert.deepEqual(programs.quad.instance.map((a) => a.offset), [0, 4, 20, 36, 44, 60]);
    assert.deepEqual(programs.line.instance.map((a) => a.offset), [0, 16, 20, 32]);
    assert.ok(programs.quad.instance.every((a) => a.location >= 0));
    assert.ok(programs.line.corner >= 0);
    assert.equal(programs.tri.corner, -1);
    assert.equal(programFor(programs, BATCH_LINES), programs.line);
    assert.throws(() => programFor(programs, 7), /unknown batch kind/);
});

test('the quad program samples the sprite atlas on unit 0, the tile pages on 1, the label atlas on 2 and the map\'s names on 9', () => {
    const gl = createFakeGl();
    const programs = createPrograms(gl);
    const quad = gl.state.programs.get(programs.quad.program.id);

    assert.equal(quad.uniforms.get('u_atlas'), UNIT_ATLAS);
    assert.equal(quad.uniforms.get('u_tiles'), UNIT_TILES);
    assert.equal(quad.uniforms.get('u_glyphs'), UNIT_GLYPHS);
    assert.equal(quad.uniforms.get('u_names'), UNIT_MAP_NAMES);
    // Uniforms a program does not declare have no location.
    assert.equal(programs.tri.uniforms.u_frame, null);
    assert.equal(programs.line.uniforms.u_atlas, null);
    assert.notEqual(programs.line.uniforms.u_batch, null);
});

test('a shader that does not compile throws with its log, and nothing of the four programs is left', () => {
    const gl = createFakeGl({ failCompile: true });
    assert.throws(() => createPrograms(gl), /did not compile: syntax error/);
    assert.equal(gl.calls.filter((c) => c[0] === 'deleteProgram').length, 4);
    assert.equal(gl.calls.filter((c) => c[0] === 'deleteShader').length, 8);
});

test('programs that link are kept, their shaders let go', () => {
    const gl = createFakeGl();
    createPrograms(gl);
    assert.equal(gl.calls.filter((c) => c[0] === 'deleteProgram').length, 0);
    assert.equal(gl.calls.filter((c) => c[0] === 'deleteShader').length, 8);
});

test('a program that does not link throws with its log', () => {
    const gl = createFakeGl();
    gl.getProgramParameter = () => false;
    gl.getProgramInfoLog = () => 'varyings differ';
    assert.throws(() => createPrograms(gl), /did not link: varyings differ/);
});

test('every program is on its way to the driver before the first answer is waited for', () => {
    const gl = createFakeGl();
    for (const name of ['getProgramParameter', 'getUniformLocation', 'getAttribLocation']) {
        const ask = gl[name];
        gl[name] = (...a) => {
            assert.equal(gl.calls.filter((c) => c[0] === 'linkProgram').length, 4);
            return ask(...a);
        };
    }
    createPrograms(gl);
});

test('a lost context does not throw while compiling (the restore redoes it)', () => {
    const gl = createFakeGl({ failCompile: true });
    gl.state.lost = true;
    assert.doesNotThrow(() => createPrograms(gl));
});

test('page runs: the layer replaces the tile id; runs split where the page changes', () => {
    // Two layers a page: 7 and 9 on page 1 (layers 0, 1), 8 on page 2.
    const gl = createFakeGl();
    const pool = createTilePool(gl, 2);
    pool.add(7, bitmap());
    pool.add(9, bitmap());
    pool.add(8, bitmap());
    const f = quadFloats([7, 7, 9, 8, 42, -1, -1]);
    const batch = { runs: new Int32Array(0), runCount: 0 };

    splitRuns(batch, new Int32Array(f.buffer), f, 7, pool);

    assert.equal(batch.runCount, 4);
    assert.deepEqual(Array.from(batch.runs.subarray(0, 12)), [0, 3, 1, 3, 1, 2, 4, 1, RUN_MISSING, 5, 2, RUN_ATLAS]);
    const layers = [0, 1, 2, 3, 5].map((k) => f[k * QUAD_FLOATS]);
    assert.deepEqual(layers, [pool.slot(7) % SLOT_PAGE, pool.slot(7) % SLOT_PAGE, pool.slot(9) % SLOT_PAGE, pool.slot(8) % SLOT_PAGE, -1]);
    assert.equal(splitRuns(batch, new Int32Array(0), new Float32Array(0), 0, pool), undefined);
    assert.equal(batch.runCount, 0);
});

test('a batch may change page at every record', () => {
    const gl = createFakeGl();
    const pool = createTilePool(gl, 1);
    pool.add(1, bitmap());
    pool.add(2, bitmap());
    const f = quadFloats(Array.from({ length: 50 }, (_, k) => 1 + (k % 2)));
    const batch = { runs: new Int32Array(0), runCount: 0 };

    splitRuns(batch, new Int32Array(f.buffer), f, 50, pool);

    assert.equal(batch.runCount, 50);
    const runs = Array.from({ length: 50 }, (_, k) => [...batch.runs.subarray(k * 3, k * 3 + 3)]);
    assert.deepEqual(runs, runs.map((_, k) => [k, 1, 1 + (k % 2)]));
});

test('a batch of a slot the scene has not is refused', () => {
    const { store: s } = store();
    for (const slot of [-1, SLOT_COUNT, 1.5]) {
        assert.throws(() => s.upload(1, BATCH_QUADS, slot, -1, 0, 0, quads([-1])), /no scene slot/, String(slot));
    }
    s.upload(1, BATCH_QUADS, SLOT_COUNT - 1, -1, 0, 0, quads([-1]));
    assert.equal(s.size, 1);
});

test('sprites and labels share one atlas run and keep their texture ids for the shader', () => {
    const { pool } = store();
    const f = quadFloats([ATLAS_TEXTURE, GLYPH_TEXTURE, MAP_NAME_TEXTURE, ATLAS_TEXTURE]);
    const batch = { runs: new Int32Array(0), runCount: 0 };

    splitRuns(batch, new Int32Array(f.buffer), f, 4, pool);

    assert.equal(batch.runCount, 1);
    assert.deepEqual(Array.from(batch.runs.subarray(0, 3)), [0, 4, RUN_ATLAS]);
    assert.deepEqual([0, 1, 2, 3].map((k) => f[k * QUAD_FLOATS]), [-1, -2, -3, -1]);
});

test('the staging array lets go of a large batch\'s room once the uploads stay far smaller', () => {
    const { gl, store: s } = store();
    const staged = () => gl.calls.filter((c) => c[0] === 'bufferData').at(-1)[3].length;
    const small = quads([-1]);

    s.upload(1, BATCH_QUADS, 0, -1, 0, 0, byteView(new Float32Array(2 * STAGING_KEEP / 4)));
    const large = staged();
    for (let i = 0; i < 2 * STAGING_REVIEW; i++) s.upload(2, BATCH_QUADS, 0, -1, 0, 0, small);

    assert.ok(large >= 2 * STAGING_KEEP);
    assert.ok(staged() < STAGING_KEEP);
    assert.equal(s.get(2).count, 1);
});

test('uploads copy through one reused staging array and pass an explicit length', () => {
    const { gl, pool, store: s } = store();
    pool.add(4, bitmap());
    pool.add(5, bitmap());

    s.upload(1, BATCH_QUADS, 0, 3, 0.5, 0.25, quads([4, 4, 5]));
    const first = gl.calls.filter((c) => c[0] === 'bufferData').at(-1);
    s.upload(2, BATCH_QUADS, 0, -1, 0, 0, quads([-1]));
    const second = gl.calls.filter((c) => c[0] === 'bufferData').at(-1);

    assert.equal(first[2], 3 * QUAD_FLOATS * 4);
    assert.equal(second[2], QUAD_FLOATS * 4);
    // The second, smaller upload reuses the staging array of the first.
    assert.equal(second[3], first[3]);
    const b1 = s.get(1);
    assert.equal(b1.count, 3);
    // 4 and 5 share a page: one run.
    assert.equal(b1.runCount, 1);
    assert.equal(b1.group, 3);
    assert.equal(b1.ox, 0.5);
    assert.equal(s.get(2).runCount, 1);
});

test('a Span<byte> of records is copied as bytes: a view of another type is refused', () => {
    const { store: s } = store();
    assert.throws(() => s.upload(1, BATCH_LINES, 0, 1, 0, 0, memoryView(new Float32Array(LINE_FLOATS))), /expected Float32Array, got Uint8Array/);
});

test('a batch keeps its VAO while its kind stays and rebuilds it when the kind changes', () => {
    const { gl, store: s } = store();

    s.upload(1, BATCH_LINES, 0, 1, 0, 0, byteView(new Float32Array(2 * LINE_FLOATS)));
    const vao = s.get(1).vao;
    s.upload(1, BATCH_LINES, 0, 1, 0, 0, byteView(new Float32Array(3 * LINE_FLOATS)));
    assert.equal(s.get(1).vao, vao);
    assert.equal(s.get(1).count, 3);

    s.upload(1, BATCH_TRIANGLES, 0, 1, 0, 0, byteView(new Float32Array(6 * TRI_FLOATS)));
    assert.notEqual(s.get(1).vao, vao);
    assert.equal(s.get(1).count, 6);
    assert.ok(gl.calls.some((c) => c[0] === 'deleteVertexArray' && c[1] === vao.id));
});

test('indexed triangles get a buffer for the vertices and one for the indices, both replaced and both freed', () => {
    const { gl, store: s } = store();
    const square = [[0, 0, 7], [1, 0, 7], [1, 1, 7], [0, 1, 7]];
    s.upload(1, BATCH_INDEXED_TRIANGLES, 0, 1, 0, 0, indexed(square, [0, 1, 2, 0, 2, 3]));
    const b = s.get(1);
    const held = (buffer, Type) => Array.from(new Type(gl.state.buffers.get(buffer.id).buffer));
    assert.deepEqual(held(b.buffer, Float32Array), square.flat());
    assert.deepEqual(held(b.indices, Uint16Array), [0, 1, 2, 0, 2, 3]);
    assert.equal(b.count, 6);
    assert.equal(gl.state.indexBuffers.get(b.vao.id), b.indices);

    // An odd count is padded in the block and not in the buffer.
    const { vao, buffer, indices } = b;
    s.upload(1, BATCH_INDEXED_TRIANGLES, 0, 1, 0, 0, indexed(square.slice(1), [2, 1, 0]));
    assert.deepEqual(held(buffer, Float32Array), square.slice(1).flat());
    assert.deepEqual(held(indices, Uint16Array), [2, 1, 0]);
    assert.equal(b.vao, vao);

    s.remove(1);
    assert.deepEqual(gl.calls.filter((c) => c[0] === 'deleteBuffer').map((c) => c[1]), [buffer.id, indices.id]);
});

test('pointAt moves a quad batch to a run only when it is not there yet', () => {
    const { gl, store: s } = store();
    s.upload(1, BATCH_QUADS, 0, 1, 0, 0, quads([-1, -1]));
    const b = s.get(1);
    const before = gl.calls.filter((c) => c[0] === 'vertexAttribPointer').length;

    s.pointAt(b, 0);
    assert.equal(gl.calls.filter((c) => c[0] === 'vertexAttribPointer').length, before);
    s.pointAt(b, 1);
    const pointers = gl.calls.filter((c) => c[0] === 'vertexAttribPointer').slice(before);
    assert.equal(pointers.length, 6);
    assert.equal(pointers[0][6], QUAD_FLOATS * 4);
});

test('the draw order, removal and context loss', () => {
    const { gl, store: s } = store();
    s.upload(5, BATCH_LINES, 0, 1, 0, 0, byteView(new Float32Array(LINE_FLOATS)));
    s.upload(6, BATCH_LINES, 0, 2, 0, 0, byteView(new Float32Array(LINE_FLOATS)));

    s.setOrder(memoryView(Int32Array.of(6, 5)));
    assert.deepEqual(Array.from(s.order.subarray(0, s.orderLength)), [6, 5]);

    s.remove(5);
    s.remove(5);
    assert.equal(s.size, 1);
    assert.equal(gl.calls.filter((c) => c[0] === 'deleteBuffer').length, 1);

    // Lost: forget without deleting (the objects are gone with the context).
    const deletes = gl.calls.length;
    s.forgetAll();
    assert.equal(s.size, 0);
    assert.equal(s.orderLength, 0);
    assert.equal(gl.calls.length, deletes);
});

// --- tile pool -----------------------------------------------------------------

test('the pool keeps a page per size class, about 16 MB of layers, capped by the GPU', () => {
    const gl = createFakeGl();
    const pool = createTilePool(gl, 256);
    pool.add(1, bitmap(256, 256));
    pool.add(2, bitmap(512, 512));

    const storage = gl.calls.filter((c) => c[0] === 'texStorage3D');
    // 16 MB / 256 KB = 64 layers of 256 px; 16 of 512 px.
    assert.deepEqual(storage.map((c) => c.slice(2)), [[256, 256, 64], [512, 512, 16]]);
    assert.equal(pool.allocatedBytes, 2 * 16 * 1024 * 1024);
    assert.notEqual(Math.floor(pool.slot(1) / SLOT_PAGE), Math.floor(pool.slot(2) / SLOT_PAGE));
    createTilePool(gl, 8).add(3, bitmap());
    assert.deepEqual(gl.calls.filter((c) => c[0] === 'texStorage3D').at(-1).slice(2), [256, 256, 8]);
});

test('uploads are premultiplied, then the flag goes back', () => {
    const gl = createFakeGl();
    const pool = createTilePool(gl, 4);
    const image = bitmap();

    assert.equal(pool.add(1, image).layers, 4);

    const upload = gl.calls.find((c) => c[0] === 'texSubImage3D');
    assert.equal(upload[3], image);
    assert.equal(upload[4], true, 'UNPACK_PREMULTIPLY_ALPHA on during the upload');
    assert.equal(gl.state.premultiply, false);
    // Smooth between texels, one level only, and no wrap at the edges.
    const page = gl.state.units[UNIT_TILES].get(gl.TEXTURE_2D_ARRAY);
    assert.deepEqual(page.params, {
        [gl.TEXTURE_MIN_FILTER]: gl.LINEAR, [gl.TEXTURE_MAG_FILTER]: gl.LINEAR,
        [gl.TEXTURE_WRAP_S]: gl.CLAMP_TO_EDGE, [gl.TEXTURE_WRAP_T]: gl.CLAMP_TO_EDGE,
    });
});

test('each tile has a layer of its own, of a page of its own size', () => {
    const gl = createFakeGl();
    const pool = createTilePool(gl, 3);
    const sizes = [[256, 512], [512, 256], [256, 512], [256, 512], [256, 512], [256, 512]];
    sizes.forEach(([w, h], id) => pool.add(id, bitmap(w, h)));
    pool.free(0);
    pool.add(9, bitmap(256, 512));

    const uploads = gl.calls.filter((c) => c[0] === 'texSubImage3D');
    const at = uploads.map(([, texture, layer]) => `${texture}/${layer}`);
    assert.equal(new Set(at.slice(0, 6)).size, 6);
    assert.equal(at[6], at[0], 'the layer that came free');
    const pages = gl.calls.filter((c) => c[0] === 'texStorage3D').map((c) => c.slice(2));
    assert.deepEqual(pages, [[256, 512, 3], [512, 256, 3], [256, 512, 3]]);
});

test('a freed layer is reused, a page that empties is deleted, a layer never moves', () => {
    const gl = createFakeGl();
    const pool = createTilePool(gl, 2);
    pool.add(1, bitmap());
    pool.add(2, bitmap());
    pool.add(3, bitmap());
    const slot2 = pool.slot(2);

    pool.free(1);
    pool.add(4, bitmap());
    assert.equal(pool.slot(2), slot2);
    assert.equal(Math.floor(pool.slot(4) / SLOT_PAGE), Math.floor(slot2 / SLOT_PAGE));

    const page2 = pool.page(Math.floor(pool.slot(3) / SLOT_PAGE));
    pool.free(3);
    assert.ok(gl.calls.some((c) => c[0] === 'deleteTexture' && c[1] === page2.id));
    assert.equal(pool.slot(3), -1);
    pool.free(3);
    assert.equal(pool.resident, 2);
});

test('a new tile goes to the fullest page with room, so the others can empty', () => {
    const pool = createTilePool(createFakeGl(), 3);
    for (let id = 1; id <= 6; id++) pool.add(id, bitmap());
    pool.free(1);
    pool.free(2);
    pool.free(4);
    assert.equal(pool.add(7, bitmap()).id, Math.floor(pool.slot(5) / SLOT_PAGE));
});

test('a tile loaded again replaces its layer instead of leaking the old one', () => {
    const gl = createFakeGl();
    const pool = createTilePool(gl, 2);
    pool.add(2, bitmap());
    pool.add(1, bitmap());
    pool.add(1, bitmap());

    // Both fit on the one two-layer page: the first layer of 1 came back.
    assert.equal(gl.calls.filter((c) => c[0] === 'texStorage3D').length, 1);
    assert.equal(pool.resident, 2);
    assert.equal(pool.allocatedBytes, 2 * 256 * 256 * 4);
});

test('an upload that throws gives its layer back, and a page left empty goes', () => {
    const gl = createFakeGl();
    const pool = createTilePool(gl, 2);
    const upload = gl.texSubImage3D;
    gl.texSubImage3D = () => { throw new Error('out of memory'); };

    assert.throws(() => pool.add(1, bitmap()), /out of memory/);

    assert.equal(pool.slot(1), -1);
    assert.equal(pool.allocatedBytes, 0);
    assert.ok(gl.calls.some((c) => c[0] === 'deleteTexture'));
    assert.equal(gl.state.premultiply, false);
    gl.texSubImage3D = upload;
    pool.add(1, bitmap());
    // Beside another tile the page stays.
    gl.texSubImage3D = () => { throw new Error('out of memory'); };
    assert.throws(() => pool.add(2, bitmap()), /out of memory/);
    gl.texSubImage3D = upload;
    pool.add(2, bitmap());
    assert.equal(gl.calls.filter((c) => c[0] === 'texStorage3D').length, 2);
    assert.equal(pool.allocatedBytes, 2 * 256 * 256 * 4);
});

test('a lost context: the pool refuses uploads and forgets its pages without deleting them', () => {
    const gl = createFakeGl();
    const pool = createTilePool(gl, 4);
    pool.add(1, bitmap());
    gl.state.lost = true;

    assert.equal(pool.add(2, bitmap()), null);
    const deletes = gl.calls.filter((c) => c[0] === 'deleteTexture').length;
    pool.reset();
    assert.equal(pool.slot(1), -1);
    assert.equal(pool.allocatedBytes, 0);
    assert.equal(gl.calls.filter((c) => c[0] === 'deleteTexture').length, deletes);

    // Restored: the next tile gets a new page.
    gl.state.lost = false;
    assert.equal(pool.add(1, bitmap()).layers, 4);
    assert.equal(gl.calls.filter((c) => c[0] === 'texStorage3D').length, 2);

    pool.destroy();
    assert.equal(pool.resident, 0);
    assert.equal(pool.allocatedBytes, 0);
    assert.equal(gl.calls.filter((c) => c[0] === 'deleteTexture').length, deletes + 1);
});

test('the radar program reads its colour table on unit 3, its spoke origins on 4 and its cell parts on 5 to 8, through the slot colour chain', () => {
    const gl = createFakeGl();
    const programs = createPrograms(gl);
    const radar = gl.state.programs.get(programs.radar.program.id);

    assert.equal(radar.uniforms.get('u_lut'), UNIT_TEXTURES);
    assert.equal(radar.uniforms.get('u_origins'), UNIT_TEXTURES + 1);
    for (let k = 0; k < RADAR_MAX_PARTS; k++) assert.equal(radar.uniforms.get(`u_part${k}`), UNIT_TEXTURES + 2 + k);
    // Every program carries the slot chain (night mode reaches the sweep).
    assert.notEqual(programs.radar.uniforms.u_colorMatrix, null);
    assert.notEqual(programs.radar.uniforms.u_batch, null);
    assert.notEqual(programs.radar.uniforms.u_radar, null);
    assert.notEqual(programs.radar.uniforms.u_radarOpacity, null);
    assert.notEqual(programs.radar.uniforms.u_radarExtent, null);
    assert.notEqual(programs.radar.uniforms.u_radarCentreY, null);
});

test('a radar record is read into the batch: textures by int bits, the sampling as floats; one picture per batch', () => {
    const f = new Float32Array(RADAR_FLOATS * 2);
    const i = new Int32Array(f.buffer);
    i[4] = 9; i[5] = 7; i[6] = 8; i[7] = 0; i[8] = 0;
    f[9] = 8192; f[10] = 256; f[11] = 4096; f[12] = -7; f[13] = 0.75; i[14] = 5; f[15] = 300; f[16] = -2.5;
    const batch = {};

    readRadar(batch, i, f, 1);

    assert.deepEqual([...batch.radar.textures], [9, 5, 7, 8, 0, 0]);
    assert.deepEqual([...batch.radar.params], [8192, 256, 4096, -7]);
    assert.equal(batch.radar.opacity, 0.75);
    assert.equal(batch.radar.extent, 300);
    assert.equal(batch.radar.centreY, -2.5);
    const kept = batch.radar;
    readRadar(batch, i, f, 1);
    assert.equal(batch.radar, kept, 'the next upload reuses the arrays');
    assert.throws(() => readRadar(batch, i, f, 2), /one picture/);
    assert.throws(() => readRadar(batch, i, f, 0), /one picture/);
});

test('the radar shader takes the Mercator stretch out, wraps its spoke in integers, its % operands never negative, and guards the centre', async () => {
    // RadarPolarSampler (C#) mirrors these lines; a change here must follow there.
    const source = (await import('node:fs')).readFileSync(new URL('../gl/glPrograms.js', import.meta.url), 'utf8');
    assert.ok(source.includes('vec2 v = v_uv * (2.0 * u_radarExtent) - u_radarExtent - vec2(0.0, u_radarCentreY);'));
    assert.ok(source.includes('vec2 p = v + u_radarCentreY / (cells * cells) * vec2(2.0 * v.x * v.y, v.y * v.y - v.x * v.x);'));
    assert.ok(source.includes('float turns = q.x == 0.0 && q.y == 0.0 ? 0.0 : atan(q.x, -q.y) / 6.283185307179586;'));
    assert.ok(source.includes('int spoke = int(floor(turns * n + 0.5));'));
    assert.ok(source.includes('return (spoke - int(round(u_radar.w)) + 2 * spokes) % spokes;'));
    assert.ok(source.includes('ivec2 at = ivec2(min(int(dist), int(cells) - 1), row - part * rows);'));
    assert.ok(source.includes('if (dist >= cells) discard;'));
    assert.ok(source.includes('return (t.xz + t.yw * 256.0 - 32768.0) / 16.0;'));
    assert.ok(source.includes('float dist = length(p - origin);'));
    assert.ok(source.includes('for (int i = 0; i < 6; i++) {'));
    assert.ok(source.includes('row = rowAt(p - origin);'));
    assert.ok(source.includes('if (moved > 1.0) discard;'));
});

// Tests for gl/glColorMatrix.js and its one path through the drawer and
// the programs: the uniforms, stage count and stamp it is given reach the
// shader, a slot with no stage is off, a program gets a chain only when it
// holds another stamp, every fragment shader applies it behind u_batch.w, a
// batch draws with its own slot's chain and nothing else's. The chains
// themselves are C#'s (SlotColorChainsTests).
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glColorMatrix.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createFakeGl, memoryView, byteView } from './fakeWebGl2.mjs';
import { createSlotMatrices, SLOT_COUNT, UNIFORM_LENGTH, MAX_STAGES, COLOR_MATRIX_GLSL } from '../gl/glColorMatrix.js';
import {
    createPrograms, BATCH_QUADS, BATCH_LINES, BATCH_TRIANGLES, QUAD_FLOATS, LINE_FLOATS, TRI_FLOATS,
} from '../gl/glPrograms.js';
import { createBatchStore } from '../gl/glBuffers.js';
import { createTilePool } from '../gl/glTilePool.js';
import { createDrawer } from '../gl/glDraw.js';
import { createTextureStore } from '../gl/glTextures.js';

const BASE_CHARTS = 0;
const RADAR_SWEEP = 6;
const TRACKS = 8;
const ICONS = 11;

// Uniforms as C# lays them out (mat4s, then offsets), every float distinct.
const SOME = Float32Array.from({ length: UNIFORM_LENGTH }, (_, i) => (i + 1) / 128);
const HALF = Float32Array.from(SOME, (v) => v / 2);
const OFF = new Float32Array(UNIFORM_LENGTH);
const CAM = Float64Array.of(0.5, 0.5, 256 * 2 ** 10, 0, 1, 1024, 768);

function fakeProgram(gl) {
    const program = gl.createProgram();
    const shaderObject = gl.createShader(gl.FRAGMENT_SHADER);
    gl.shaderSource(shaderObject, COLOR_MATRIX_GLSL);
    gl.attachShader(program, shaderObject);
    gl.useProgram(program);
    return {
        program,
        uniforms: {
            u_colorMatrix: gl.getUniformLocation(program, 'u_colorMatrix'),
            u_colorOffset: gl.getUniformLocation(program, 'u_colorOffset'),
            u_colorStages: gl.getUniformLocation(program, 'u_colorStages'),
        },
        matrixStamp: 0,
    };
}

const set = (matrices, slot, uniforms, stages, stamp) => matrices.set(slot, memoryView(uniforms), stages, stamp);

test('the uniforms and stage count reach the program as given; a slot with no stage is off', () => {
    const gl = createFakeGl();
    const matrices = createSlotMatrices();
    const program = fakeProgram(gl);
    for (let s = 0; s < SLOT_COUNT; s++) assert.equal(matrices.isOn(s), false, 'every slot starts off');

    set(matrices, RADAR_SWEEP, SOME, 2, 7);
    matrices.bind(gl, program, RADAR_SWEEP);

    assert.equal(matrices.isOn(RADAR_SWEEP), true);
    assert.equal(matrices.isOn(TRACKS), false);
    const uniforms = program.program.uniforms;
    assert.deepEqual(Array.from(uniforms.get('u_colorMatrix')), Array.from(SOME.subarray(0, 16 * MAX_STAGES)));
    assert.deepEqual(Array.from(uniforms.get('u_colorOffset')), Array.from(SOME.subarray(16 * MAX_STAGES)));
    assert.equal(uniforms.get('u_colorStages'), 2);
    set(matrices, RADAR_SWEEP, OFF, 0, 0);
    assert.equal(matrices.isOn(RADAR_SWEEP), false);
});

test('a program gets a chain only when it holds another stamp', () => {
    const gl = createFakeGl();
    const matrices = createSlotMatrices();
    const program = fakeProgram(gl);
    let uploads = 0;
    const upload = gl.uniformMatrix4fv;
    gl.uniformMatrix4fv = (...a) => { uploads++; upload(...a); };
    // One stamp on the charts and the radar.
    set(matrices, BASE_CHARTS, SOME, 1, 1);
    set(matrices, RADAR_SWEEP, SOME, 1, 1);

    matrices.bind(gl, program, BASE_CHARTS);
    matrices.bind(gl, program, RADAR_SWEEP);
    matrices.bind(gl, program, BASE_CHARTS);
    assert.equal(uploads, 1, 'one stamp, one upload');

    set(matrices, RADAR_SWEEP, HALF, 1, 2);
    matrices.bind(gl, program, RADAR_SWEEP);
    matrices.bind(gl, program, BASE_CHARTS);
    assert.equal(uploads, 3, 'there and back');
    assert.equal(program.program.uniforms.get('u_colorMatrix')[0], SOME[0]);
});

test('every fragment shader declares the matrix and applies it behind u_batch.w', () => {
    const gl = createFakeGl();
    const programs = createPrograms(gl);
    for (const p of [programs.quad, programs.line, programs.tri]) {
        const fs = gl.state.programs.get(p.program.id).shaders.find((s) => s.type === gl.FRAGMENT_SHADER).source;
        assert.ok(fs.includes(COLOR_MATRIX_GLSL), 'the shared GLSL');
        assert.match(fs, /if \(u_batch\.w > 0\.5\) o_color = applySlotColor\(o_color\);\n\}$/, 'the last statement');
        assert.notEqual(p.uniforms.u_colorMatrix, null);
        assert.notEqual(p.uniforms.u_colorOffset, null);
        assert.notEqual(p.uniforms.u_colorStages, null);
        assert.equal(p.matrixStamp, 0, 'holds no matrix');
    }
});

function drawRig() {
    const gl = createFakeGl();
    const programs = createPrograms(gl);
    const pool = createTilePool(gl, 16);
    pool.add(11, { width: 256, height: 256 });
    const store = createBatchStore(gl, programs, pool);
    const matrices = createSlotMatrices();
    const drawer = createDrawer(gl, 24, pool, matrices, createTextureStore(gl, 4096), new Float32Array(3), new Float32Array(4));
    const tile = new Float32Array(QUAD_FLOATS);
    new Int32Array(tile.buffer)[0] = 11;
    store.upload(1, BATCH_QUADS, BASE_CHARTS, 1, 0, 0, byteView(tile));
    store.upload(2, BATCH_LINES, TRACKS, 2, 0, 0, byteView(new Float32Array(LINE_FLOATS)));
    store.upload(3, BATCH_TRIANGLES, RADAR_SWEEP, 3, 0, 0, byteView(new Float32Array(3 * TRI_FLOATS)));
    const sprite = new Float32Array(QUAD_FLOATS);
    new Int32Array(sprite.buffer)[0] = -1;
    store.upload(4, BATCH_QUADS, ICONS, -1, 0, 0, byteView(sprite));
    store.setOrder(memoryView(Int32Array.of(1, 3, 2, 4)));
    return { gl, programs, store, matrices, draw: () => drawer.draw(store, programs, CAM, null, null, null) };
}

test('a batch draws with its own slot\'s matrix; batches of slots without one skip it', () => {
    const r = drawRig();
    set(r.matrices, BASE_CHARTS, SOME, 1, 1);
    set(r.matrices, RADAR_SWEEP, Float32Array.from(SOME, (v) => -v), 1, 2);

    r.draw();

    const [chart, radar, track, icon] = r.gl.draws;
    assert.equal(chart.uniforms.get('u_batch')[3], 1);
    assert.equal(radar.uniforms.get('u_batch')[3], 1);
    assert.equal(track.uniforms.get('u_batch')[3], 0, 'the track slot has none');
    assert.equal(icon.uniforms.get('u_batch')[3], 0, 'icons keep their C# palette');
    assert.equal(chart.uniforms.get('u_colorMatrix')[4], SOME[4]);
    assert.equal(radar.uniforms.get('u_colorMatrix')[4], -SOME[4]);
    assert.equal(radar.uniforms.get('u_colorOffset')[0], -SOME[16 * MAX_STAGES]);
});

test('a steady frame uploads no matrix again, with one chain on several slots of a program; a change reaches the next frame', () => {
    const r = drawRig();
    let uploads = 0;
    const upload = r.gl.uniformMatrix4fv;
    r.gl.uniformMatrix4fv = (loc, t, m) => { if (loc?.name === 'u_colorMatrix') uploads++; upload(loc, t, m); };
    // The quad program draws the charts and the icons, the tri program the radar.
    for (const slot of [BASE_CHARTS, RADAR_SWEEP, ICONS]) set(r.matrices, slot, SOME, 1, 1);
    r.draw();
    assert.equal(uploads, 2, 'once per program');

    r.draw();
    assert.equal(uploads, 2, 'the programs still hold it');

    for (const slot of [BASE_CHARTS, RADAR_SWEEP, ICONS]) set(r.matrices, slot, OFF, 0, 0);
    r.draw();
    assert.equal(uploads, 2, 'off: nothing to upload');
    assert.equal(r.gl.draws.at(-4).uniforms.get('u_batch')[3], 0);
});

